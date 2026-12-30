using System.Buffers;
using System.Net;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.RegularExpressions;
using Microsoft.Win32.SafeHandles;

namespace MCDM;

/// `ETag` / `LastModified`: the server's validators for the file, kept so a later resume can ask for the same file.
public sealed record ProbeResult(long TotalBytes, bool SupportsRanges, string? SuggestedFileName, string? ContentType, Uri? FinalUrl,
    string? ETag = null, string? LastModified = null);

/// Downloads one file with N parallel HTTP Range requests into a single part file.
/// Shared state (segment progress, the retry queue) is guarded by `gate`; file writes are positional.
public sealed class SegmentedDownloader
{
    public sealed class Configuration
    {
        public required Uri Url { get; init; }
        public Dictionary<string, string> Headers { get; init; } = new(StringComparer.OrdinalIgnoreCase);
        public required string PartPath { get; init; }
        public int SegmentCount { get; init; } = 8;
        public long MinSegmentSize { get; init; } = 512 * 1024;
        public List<SegmentInfo> ResumeSegments { get; init; } = [];
        public long ResumeTotal { get; init; } = -1;
        /// Validators from the run the parts on disk came from (ProbeResult.ETag / LastModified).
        public string? ResumeETag { get; init; }
        public string? ResumeLastModified { get; init; }
        /// How long a connection's speed is measured before it may be judged slow and replaced.
        public TimeSpan SlowWindow { get; init; } = TimeSpan.FromSeconds(6);
    }

    /// All three are raised on thread-pool threads.
    public Action<ProbeResult>? OnProbe;
    public Action<long, SegmentInfo[]>? OnProgress;
    /// null = success. Not raised after Stop().
    public Action<Exception?>? OnFinish;
    /// The server accepted fewer parallel connections than asked for (1: no parallel requests at all). Raised once, at
    /// the end of a download that succeeded with that many, so a passing overload or a link that was refused for its
    /// own reasons does not mark the whole site.
    public Action<int>? OnConnectionLimit;
    /// The file on the server is not the one the parts on disk came from: the download starts over.
    public Action? OnRestart;
    /// How much of the download is on the disk itself, no longer only in the system's write cache: raised (on a
    /// thread-pool thread) each time the part file has been flushed, with the state from just before the flush.
    /// (0, none) when the part file is thrown away and begun again. A list that is to survive a power failure keeps
    /// this, not the live count from OnProgress: what the cache held is zeros in the file afterwards.
    public Action<long, SegmentInfo[]>? OnFlushed;
    /// The run has ended and its part file could not be flushed (the disk went away under the download): of what
    /// OnProgress last counted, only what OnFlushed reported before is certain to be on the disk.
    public Action? OnFlushFailed;

    /// How often the part file is flushed while a download with several connections runs.
    public static TimeSpan FlushInterval { get; set; } = TimeSpan.FromSeconds(5);

    public static TimeSpan IdleTimeout { get; set; } = TimeSpan.FromSeconds(30);
    internal static double BackoffScale { get; set; } = 1;      // tests shorten the waits
    private const int MaxAttempts = 12;
    private const int ProbeRetries = 2;
    private const int MaxRedirects = 10;

    private readonly Configuration config;
    private readonly HttpClient http;
    private readonly CancellationTokenSource stopCts = new();
    private readonly object gate = new();
    private volatile Uri requestUrl;    // read by every connection as it starts
    private SegmentInfo[] segments = [];
    private SafeFileHandle? file;
    private bool single;
    private long singleReceived;
    private volatile bool stopped;
    private volatile bool discarded;    // stopped to be deleted: nothing more is flushed
    /// Held while the part file is flushed and its state reported, and while it is thrown away: a report of the old
    /// file's state never arrives after the one that says it is gone.
    private readonly object flushGate = new();
    private bool lastFlushDone;         // guarded by flushGate
    private long lastReport;
    private string? etag;               // validators of the file being fetched
    private string? lastModified;
    private long expectedTotal = -1;
    private bool resuming;              // the parts on disk come from an earlier run
    private int? acceptedConnections;
    private bool limited;               // a 423/429/503 came while other connections were receiving data
    private int transferring, peakTransferring;     // connections receiving data now / at most at once
    private int restarts;
    private const int MaxRestarts = 2;
    /// Set while requests go straight to the address the probe was redirected to (`requestUrl`): the address they
    /// started from. A redirect often ends at a signed link that runs out while the download is still going; the
    /// download then goes back to this address, once for every probe (RunMultiAsync.AskAgain). Guarded by `gate`
    /// while connections run.
    private Uri? resolvedFrom;
    /// A connection this many times slower than the others is dropped and its part fetched again on a new one.
    private const double SlowFactor = 8;
    private const int MaxReplacementsPerPart = 2;

    public SegmentedDownloader(Configuration configuration)
    {
        config = configuration;
        requestUrl = configuration.Url;
        http = new HttpClient(new SocketsHttpHandler
        {
            AllowAutoRedirect = false,              // redirects are followed by hand so credentials can be dropped
            UseCookies = false,
            AutomaticDecompression = DecompressionMethods.None,
            MaxConnectionsPerServer = 32,
            ConnectTimeout = TimeSpan.FromSeconds(30),
            PooledConnectionIdleTimeout = TimeSpan.FromSeconds(20),
            RequestHeaderEncodingSelector = (_, _) => Encoding.UTF8,
            ResponseHeaderEncodingSelector = (_, _) => Encoding.Latin1,
        }) { Timeout = Timeout.InfiniteTimeSpan };
    }

    // ---- Control ----

    public void Start() => Task.Run(RunAsync);

    /// Pause or cancel. The last segment state is reported through `OnProgress`.
    /// `discard`: the part file is about to be deleted (cancel, remove), so it is not flushed to the disk any more;
    /// a flush would hold it open and keep a download restarted right away from creating it again.
    public void Stop(bool discard = false)
    {
        if (discard) discarded = true;
        stopped = true;
        try { stopCts.Cancel(); } catch { }
        // Let go of the part file now, not when the last connection has unwound: on NTFS a file deleted while a
        // handle is open stays "delete pending", and a download restarted right away could not create it again.
        // Writes after this end as cancellations (see Write).
        CloseFile();
    }

    private async Task RunAsync()
    {
        Exception? error = null;
        var flushing = CancellationTokenSource.CreateLinkedTokenSource(stopCts.Token);
        _ = FlushLoopAsync(flushing.Token);
        try
        {
            var ct = stopCts.Token;
            var canResume = config.ResumeTotal > 0 && config.ResumeSegments.Count > 0 && PartFileMatches(config.PartPath, config.ResumeTotal);
            if (canResume)
            {
                // Before the first request, which may fail (a Google Drive link is asked about first): whatever
                // happens, the state reported at the end is the one the resume started from, not "nothing yet",
                // which would wipe the item's parts.
                lock (gate) segments = [.. config.ResumeSegments];
                etag = config.ResumeETag;
                lastModified = config.ResumeLastModified;
                expectedTotal = config.ResumeTotal;
                resuming = true;
            }
            await ResolveDriveAsync(ct).ConfigureAwait(false);
            if (canResume)
            {
                OpenFile(create: false, preallocate: null);
                await RunMultiAsync(ct).ConfigureAwait(false);
            }
            else
            {
                await RunFreshAsync(ct).ConfigureAwait(false);
            }
        }
        catch (Exception e)
        {
            error = e;
        }
        finally
        {
            try { flushing.Cancel(); } catch { }
            http.Dispose();
        }

        var (received, snapshot) = Snapshot();
        try
        {
            OnProgress?.Invoke(received, snapshot);
            // Before anyone hears how it ended: a finished file is on the disk before it gets its name, and a paused
            // or failed one before the list says how much of it there is.
            FlushPart(last: true);
        }
        finally
        {
            CloseFile();
        }
        // Extra connections refused while others were served, and never as many at work as asked for: that is what
        // the server accepts. 503s while nothing was coming in (an overloaded server) say nothing about a limit.
        if (limited && peakTransferring > 0 && peakTransferring < Math.Max(1, config.SegmentCount))
            acceptedConnections = Math.Min(acceptedConnections ?? int.MaxValue, peakTransferring);
        if (error == null && !stopped && acceptedConnections is { } accepted) OnConnectionLimit?.Invoke(accepted);
        if (!stopped) OnFinish?.Invoke(error);
    }

    /// Probe, then as many connections as the file and the server allow.
    private async Task RunFreshAsync(CancellationToken ct)
    {
        resuming = false;
        // Starting over within a run: asked at the address the download was started with, as a new run would, not at
        // the one an earlier probe was sent on to (which may be why the file looked changed, or have run out).
        if (resolvedFrom is { } first)
        {
            requestUrl = first;
            resolvedFrom = null;
        }
        ProbeResult? probe = null;
        try
        {
            // "Too many connections" for the first request: those of a download that has just ended may still count.
            for (int attempt = 1; probe == null; attempt++)
            {
                try { probe = await ProbeAsync(ct).ConfigureAwait(false); }
                catch (HttpStatusError e) when (IsTooMany(e.Status) && attempt <= ProbeRetries)
                {
                    await Task.Delay(TimeSpan.FromSeconds(1.5 * attempt * BackoffScale), ct).ConfigureAwait(false);
                }
            }
        }
        // Some servers (signed / one-shot links, anti download-manager checks) refuse a Range request
        // but serve the plain GET a browser would send: try that once before giving up.
        // 423 as well: elsewhere it may mean something other than a limit.
        catch (HttpStatusError e) when (!IsThrottle(e.Status) || e.Status == 423) { }
        if (probe == null)
        {
            await RunSingleAsync(ct, reportProbe: true).ConfigureAwait(false);
            return;
        }
        OnProbe?.Invoke(probe);
        etag = probe.ETag;
        lastModified = probe.LastModified;
        expectedTotal = probe.TotalBytes;
        var count = probe.SupportsRanges
            ? (int)Math.Max(1, Math.Min(config.SegmentCount, probe.TotalBytes / config.MinSegmentSize))
            : 1;
        // One connection goes the same way as several: one part, asked for with Range. A broken connection is then
        // tried again from where it stopped, and a paused download goes on from there (asking for the same file:
        // If-Range), instead of starting over each time. A server that refuses or ignores that Range request gets
        // the plain one after all (the fallback in RunMultiAsync).
        if (probe.SupportsRanges && probe.TotalBytes > 0)
        {
            segments = MakeSegments(probe.TotalBytes, count);
            OpenFile(create: true, preallocate: probe.TotalBytes);
            await RunMultiAsync(ct).ConfigureAwait(false);
        }
        else
        {
            // A probe that could not tell the size leaves that to the stream's own answer.
            await RunSingleAsync(ct, reportProbe: probe.TotalBytes <= 0).ConfigureAwait(false);
        }
    }

    // ---- Helpers ----

    private (long, SegmentInfo[]) Snapshot()
    {
        lock (gate)
        {
            long received = single ? singleReceived : 0;
            if (!single) foreach (var s in segments) received += s.Received;
            return (received, (SegmentInfo[])segments.Clone());
        }
    }

    private void ReportProgress()
    {
        var now = Environment.TickCount64;
        var last = Interlocked.Read(ref lastReport);
        if (now - last < 200 || Interlocked.CompareExchange(ref lastReport, now, last) != last) return;
        var (received, snapshot) = Snapshot();
        OnProgress?.Invoke(received, snapshot);
    }

    private static readonly HashSet<string> credentialHeaders = new(StringComparer.OrdinalIgnoreCase) { "Cookie", "Authorization", "Proxy-Authorization" };

    /// Headers that sign the user in (they are never sent to another host, and a finished download forgets them).
    internal static bool IsCredentialHeader(string name) => credentialHeaders.Contains(name);

    /// Credentials (Cookie/Authorization) are only sent to the host the download was requested for,
    /// never to a host reached through a redirect. Google Drive's hosts count as one: a share link is fetched from its
    /// file server (ResolveDriveAsync), where the browser sends the same Google cookies.
    private bool SameOrigin(Uri url) =>
        string.Equals(url.Host, config.Url.Host, StringComparison.OrdinalIgnoreCase)
        && string.Equals(url.Scheme, config.Url.Scheme, StringComparison.OrdinalIgnoreCase)
        && url.Port == config.Url.Port
        || Sites.IsDriveHost(url) && Sites.IsDriveHost(config.Url) && url.IsDefaultPort && config.Url.IsDefaultPort;

    private HttpRequestMessage MakeRequest(Uri url, string? range, string? ifRange, HttpMethod method)
    {
        var r = new HttpRequestMessage(method, url);
        var allowCredentials = SameOrigin(url);
        foreach (var (k, v) in config.Headers)
        {
            if (!allowCredentials && credentialHeaders.Contains(k)) continue;
            if (k.Equals("Accept-Encoding", StringComparison.OrdinalIgnoreCase) || k.Equals("Range", StringComparison.OrdinalIgnoreCase)) continue;
            r.Headers.TryAddWithoutValidation(k, v);
        }
        r.Headers.TryAddWithoutValidation("Accept-Encoding", "identity");
        r.Headers.TryAddWithoutValidation("Cache-Control", "no-cache");
        if (range != null) r.Headers.TryAddWithoutValidation("Range", range);
        if (range != null && ifRange != null) r.Headers.TryAddWithoutValidation("If-Range", ifRange);
        return r;
    }

    /// Sends a GET (or HEAD) and follows redirects. Returns as soon as the response headers are in.
    /// `ifRange`: the Range is honoured only while the file is still this one; otherwise the server sends all of it (200).
    /// `from`: the address to start at, for a caller that has to know which one it was; otherwise the one in use now.
    private async Task<(HttpResponseMessage, Uri)> SendAsync(string? range, CancellationToken ct, string? ifRange = null, bool head = false, Uri? from = null)
    {
        var url = from ?? requestUrl;
        for (int hop = 0; hop <= MaxRedirects; hop++)
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(IdleTimeout);
            HttpResponseMessage resp;
            try
            {
                resp = await http.SendAsync(MakeRequest(url, range, ifRange, head ? HttpMethod.Head : HttpMethod.Get), HttpCompletionOption.ResponseHeadersRead, timeout.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested)
            {
                throw new TimeoutException(Loc.T("The server did not respond in time"));
            }
            var status = (int)resp.StatusCode;
            if (status is 301 or 302 or 303 or 307 or 308 && resp.Headers.Location is { } location)
            {
                resp.Dispose();
                var next = location.IsAbsoluteUri ? location : new Uri(url, location);
                if (next.Scheme != Uri.UriSchemeHttp && next.Scheme != Uri.UriSchemeHttps)
                    throw new DownloadFailure(Loc.T("Invalid server response"));
                url = next;
                continue;
            }
            return (resp, url);
        }
        throw new DownloadFailure(Loc.T("Too many redirects"));
    }

    private static string? Header(HttpResponseMessage resp, string name)
    {
        if (resp.Headers.TryGetValues(name, out var v) || resp.Content.Headers.TryGetValues(name, out v))
            return v.FirstOrDefault();
        return null;
    }

    /// Size, the server's name for the file, whether ranges work: shown before a download is confirmed; nothing is
    /// written anywhere. HEAD first, which fetches no content (a link that may be downloaded only once stays
    /// unspent); the Range probe only when HEAD gives no size. A refusal throws the probe's HttpStatusError.
    public static async Task<ProbeResult> ProbeOnceAsync(Uri url, Dictionary<string, string> headers, CancellationToken ct)
    {
        var dl = new SegmentedDownloader(new Configuration { Url = url, Headers = headers, PartPath = "" });
        try
        {
            await dl.ResolveDriveAsync(ct).ConfigureAwait(false);
            try
            {
                if (await dl.HeadAsync(ct).ConfigureAwait(false) is { TotalBytes: > 0 } head) return head;
            }
            catch (Exception) when (!ct.IsCancellationRequested) { }     // HEAD is often refused (signed GET links)
            return await dl.ProbeAsync(ct).ConfigureAwait(false);
        }
        finally { dl.http.Dispose(); }
    }

    private async Task<ProbeResult> HeadAsync(CancellationToken ct)
    {
        var (resp, finalUrl) = await SendAsync(null, ct, head: true).ConfigureAwait(false);
        using (resp)
        {
            var status = (int)resp.StatusCode;
            if (status is < 200 or > 299) throw new HttpStatusError(status);
            var total = resp.Content.Headers.ContentLength is > 0 and var n ? n : -1;
            var accept = Header(resp, "Accept-Ranges")?.ToLowerInvariant() ?? "";
            return new ProbeResult(total, total > 0 && accept.Contains("bytes"), FileNameFromContentDisposition(Header(resp, "Content-Disposition")),
                Header(resp, "Content-Type")?.Split(';')[0].Trim(), finalUrl, Header(resp, "ETag"), Header(resp, "Last-Modified"));
        }
    }

    private async Task<ProbeResult> ProbeAsync(CancellationToken ct)
    {
        var (resp, finalUrl) = await SendAsync("bytes=0-0", ct).ConfigureAwait(false);
        using (resp)
        {
            var status = (int)resp.StatusCode;
            if (status is < 200 or > 299) throw new HttpStatusError(status);

            long total = -1;
            bool ranges = false;
            var contentRange = Header(resp, "Content-Range");
            if (status == 206 && contentRange != null && contentRange.LastIndexOf('/') is var slash and >= 0
                && long.TryParse(contentRange[(slash + 1)..].Trim(), out var t) && t > 0)
            {
                total = t;
                ranges = true;
            }
            else if (status != 206)
            {
                if (resp.Content.Headers.ContentLength is { } n) total = n;
                var accept = Header(resp, "Accept-Ranges")?.ToLowerInvariant() ?? "";
                ranges = total > 0 && accept.Contains("bytes");
            }
            // else: a part without the file's size ("bytes 0-0/*"). Its Content-Length is that of the one byte asked
            // for, not of the file: the size is unknown, and the file is fetched as one plain stream.

            // Later requests go straight to where the redirects led; the address they started from is kept for when
            // that one stops serving (see resolvedFrom).
            if (finalUrl != requestUrl) resolvedFrom = requestUrl;
            requestUrl = finalUrl;

            var name = FileNameFromContentDisposition(Header(resp, "Content-Disposition"));
            var ctype = Header(resp, "Content-Type")?.Split(';')[0].Trim();
            return new ProbeResult(total, ranges, name, ctype, finalUrl, Header(resp, "ETag"), Header(resp, "Last-Modified"));
        }
    }

    /// Google Drive: a share link opens a page, and a big file a "can't scan this file for viruses" page, instead of
    /// the file. The request goes to the file server, and through that page's "Download anyway" when it comes. Each
    /// run asks again, since the page's answer does not keep.
    private async Task ResolveDriveAsync(CancellationToken ct)
    {
        if (Sites.DriveDownloadUrl(requestUrl) is not { } direct) return;
        requestUrl = direct;
        var (resp, finalUrl) = await SendAsync("bytes=0-0", ct).ConfigureAwait(false);
        using (resp)
        {
            // The file itself (a part of it, or one sent as an attachment) may be a web page too: only a whole-page
            // answer is Drive's own page.
            if ((int)resp.StatusCode != 200 || !IsWebPage(resp)
                || Header(resp, "Content-Disposition")?.Contains("attachment", StringComparison.OrdinalIgnoreCase) == true) return;
            var html = await ReadTextAsync(resp, 512 * 1024, ct).ConfigureAwait(false);
            requestUrl = Sites.DriveConfirmUrl(html, finalUrl)
                ?? throw new DownloadFailure(Loc.T("Google Drive did not give the file: it may be private, deleted, or over its download limit for today"));
        }
    }

    private static async Task<string> ReadTextAsync(HttpResponseMessage resp, int limit, CancellationToken ct)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(IdleTimeout);
        await using var stream = await resp.Content.ReadAsStreamAsync(timeout.Token).ConfigureAwait(false);
        var buffer = new byte[limit];
        int total = 0, n;
        try
        {
            while (total < limit && (n = await stream.ReadAsync(buffer.AsMemory(total), timeout.Token).ConfigureAwait(false)) > 0) total += n;
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            throw new DownloadFailure(Loc.T("Google Drive did not answer in time"));
        }
        return Encoding.UTF8.GetString(buffer, 0, total);
    }

    public static SegmentInfo[] MakeSegments(long total, int count)
    {
        var size = total / count;
        var list = new SegmentInfo[count];
        for (int i = 0; i < count; i++)
        {
            var start = i * size;
            var end = i == count - 1 ? total - 1 : start + size - 1;
            list[i] = new SegmentInfo(start, end);
        }
        return list;
    }

    // ---- Part file ----

    private void OpenFile(bool create, long? preallocate)
    {
        try
        {
            var dir = Path.GetDirectoryName(config.PartPath);
            if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
            if (create && File.Exists(config.PartPath)) File.Delete(config.PartPath);
            // Delete sharing lets a cancelled download remove its part file while a connection is still unwinding.
            var handle = File.OpenHandle(config.PartPath, FileMode.OpenOrCreate, FileAccess.Write, FileShare.ReadWrite | FileShare.Delete);
            if (preallocate is > 0)
            {
                // NTFS zero-fills everything before the first write at a high offset; a sparse file avoids that stall.
                TryMarkSparse(handle);
                RandomAccess.SetLength(handle, preallocate.Value);
            }
            lock (gate) file = handle;
        }
        catch (Exception e) when (e is not DownloadFailure)
        {
            throw new DownloadFailure(Loc.T("Could not create file: {0}", config.PartPath) + " — " + e.Message, local: true);
        }
    }

    private void CloseFile()
    {
        SafeFileHandle? h;
        lock (gate) { h = file; file = null; }
        try { h?.Dispose(); } catch { }
    }

    /// Whether the part file is there and as long as the file it is a part of. It is given that length when it is
    /// created, so any other length means it is not the file the segment table describes (cut short by a power
    /// failure or a disk check, or replaced): resuming would leave holes in the finished file.
    public static bool PartFileMatches(string path, long total)
    {
        try
        {
            var info = new FileInfo(path);
            return info.Exists && info.Length == total;
        }
        catch { return false; }
    }

    /// Forces a file out of the system's write cache onto the disk by its path, for when no handle is open any more
    /// (after Stop, or when the app closes): the cache belongs to the file, not to the handle that wrote.
    /// False when that did not work (see Flush).
    public static bool TryFlushToDisk(string path)
    {
        try
        {
            using var h = File.OpenHandle(path, FileMode.Open, FileAccess.Write, FileShare.ReadWrite | FileShare.Delete);
            return Flush(h);
        }
        catch { return false; }
    }

    /// True when what was written to the file is on the disk, and also where the file system has no such operation
    /// (some network and virtual drives): there the app can do no better than it did before, and a download must not
    /// lose its place over it. False when the flush failed: the disk is gone or failing, and what was written last
    /// may never have reached it.
    private static bool Flush(SafeFileHandle handle)
    {
        try
        {
            RandomAccess.FlushToDisk(handle);
            return true;
        }
        // ERROR_INVALID_FUNCTION, ERROR_NOT_SUPPORTED, ERROR_INVALID_PARAMETER, ERROR_CALL_NOT_IMPLEMENTED
        catch (IOException e) when (OperatingSystem.IsWindows() && (e.HResult & 0xFFFF) is 1 or 50 or 87 or 120) { return true; }
        catch { return false; }
    }

    /// A single stream cannot be resumed, so only its end is flushed.
    private async Task FlushLoopAsync(CancellationToken ct)
    {
        try
        {
            while (true)
            {
                await Task.Delay(FlushInterval, ct).ConfigureAwait(false);
                bool one;
                lock (gate) one = single;
                if (!one) FlushPart();
            }
        }
        catch (OperationCanceledException) { }
    }

    /// Flushes the part file and reports the state from just before (OnFlushed). A byte is counted only after it has
    /// been written (CopyAsync), so everything in that state is on the disk once the flush returns. A flush that
    /// did not work reports nothing, and the last report stands; when it was the last one of the run, OnFlushFailed
    /// says so.
    private void FlushPart(bool last = false)
    {
        lock (flushGate)
        {
            if (lastFlushDone || discarded) return;
            lastFlushDone = last;
            var (received, snapshot) = Snapshot();
            SafeFileHandle? h;
            bool one;
            lock (gate) { h = file; one = single; }
            var onDisk = h != null && Flush(h);
            // By its path only once the run is over and Stop() has closed the handle. Never while it runs: the part
            // file may be about to be deleted and created again, and a second handle would be in the way of that.
            // Nor for a single stream: it cannot be resumed, and its restart creates the file again straight away.
            var resumable = last && !one && config.PartPath.Length > 0;
            if (!onDisk && resumable) onDisk = TryFlushToDisk(config.PartPath);
            if (discarded) return;
            if (onDisk) OnFlushed?.Invoke(received, snapshot);
            else if (resumable) OnFlushFailed?.Invoke();
        }
    }

    private void Write(byte[] buffer, int count, long offset)
    {
        var h = file ?? throw new OperationCanceledException();
        try
        {
            RandomAccess.Write(h, buffer.AsSpan(0, count), offset);
        }
        catch (ObjectDisposedException)
        {
            throw new OperationCanceledException();
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            throw new DiskWriteException(e.Message, e);
        }
    }

    private sealed class DiskWriteException(string message, Exception inner) : Exception(message, inner);

    private static void TryMarkSparse(SafeFileHandle handle)
    {
        if (!OperatingSystem.IsWindows()) return;
        try
        {
            const uint FSCTL_SET_SPARSE = 0x000900C4;
            DeviceIoControl(handle, FSCTL_SET_SPARSE, IntPtr.Zero, 0, IntPtr.Zero, 0, out _, IntPtr.Zero);
        }
        catch { }
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool DeviceIoControl(SafeFileHandle hDevice, uint dwIoControlCode, IntPtr lpInBuffer, uint nInBufferSize,
        IntPtr lpOutBuffer, uint nOutBufferSize, out uint lpBytesReturned, IntPtr lpOverlapped);

    /// Reads a response body into the part file. `next` yields the file offset and how many bytes are still wanted.
    private async Task CopyAsync(HttpResponseMessage resp, Func<(long offset, long remaining)> next, Action<int> advance, CancellationToken ct)
    {
        await using var stream = await resp.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
        var buffer = ArrayPool<byte>.Shared.Rent(128 * 1024);
        try
        {
            using var idle = CancellationTokenSource.CreateLinkedTokenSource(ct);
            while (true)
            {
                var (offset, remaining) = next();
                if (remaining <= 0) return;
                idle.CancelAfter(IdleTimeout);
                int n;
                try
                {
                    n = await stream.ReadAsync(buffer.AsMemory(0, (int)Math.Min(RateLimiter.ChunkSize(buffer.Length), remaining)), idle.Token).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (!ct.IsCancellationRequested)
                {
                    throw new TimeoutException(Loc.T("The server did not respond in time"));
                }
                if (n == 0) return;
                Write(buffer, n, offset);
                advance(n);
                ReportProgress();
                if (RateLimiter.Limited)
                {
                    // Speed limit: the idle timer must not run while this connection waits for its turn.
                    idle.CancelAfter(Timeout.InfiniteTimeSpan);
                    await RateLimiter.WaitAsync(n, ct).ConfigureAwait(false);
                }
            }
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }
    }

    // ---- Multi-connection mode ----

    /// The validator a resumed request carries in If-Range: a strong ETag, else Last-Modified. Only for parts from an
    /// earlier run; within one run the size check below is enough, and some load-balanced servers give every node its
    /// own ETag.
    private string? IfRangeValue() =>
        !resuming ? null
        : etag is { Length: > 0 } e && !e.StartsWith("W/", StringComparison.Ordinal) ? e
        : lastModified is { Length: > 0 } m ? m : null;

    /// A part answer whose total size differs from the file's: the server now has another file.
    private bool SizeChanged(HttpResponseMessage resp) =>
        expectedTotal > 0 && Header(resp, "Content-Range") is { } range && range.LastIndexOf('/') is var slash and >= 0
        && long.TryParse(range[(slash + 1)..].Trim(), out var total) && total != expectedTotal;

    /// Whether a part answer begins where it was asked to. An answer without Content-Range says nothing either way.
    internal static bool StartsAt(HttpResponseMessage resp, long from)
    {
        if (Header(resp, "Content-Range") is not { } range) return true;
        var m = System.Text.RegularExpressions.Regex.Match(range, @"^\s*bytes\s+(\d+)-");
        return !m.Success || (long.TryParse(m.Groups[1].Value, out var start) && start == from);
    }

    private async Task RunMultiAsync(CancellationToken stop)
    {
        using var multi = CancellationTokenSource.CreateLinkedTokenSource(stop);
        var ct = multi.Token;
        var pending = new LinkedList<int>();        // segment indexes waiting to be started
        for (int i = 0; i < segments.Length; i++) if (!segments[i].IsDone) pending.AddLast(i);
        var running = new HashSet<int>();
        var retries = new List<int>(new int[segments.Length]);
        var limit = Math.Max(1, config.SegmentCount);
        var activeLimit = limit;                    // open-connection cap; drops on 429/503
        var active = 0;
        var throttledUntil = DateTime.MinValue;
        Exception? fatal = null;
        var fallback = false;
        var changed = false;
        var wake = new SemaphoreSlim(0);
        var tasks = new List<Task>();
        // Slow connections: every connection receiving data is sampled; one far slower than the others is dropped and
        // its part goes back to the front of the queue for a new connection (often another route or server node).
        var live = new List<Run>();
        var finishedSpeeds = new List<(long Tick, double Speed)>();    // whole parts' speeds, for when no other is measured
        var replacements = new Dictionary<int, int>();
        var totalReplacements = 0;
        var window = (long)config.SlowWindow.TotalMilliseconds;
        var lastCheck = Environment.TickCount64;

        void Fatal(Exception e) { fatal ??= e; multi.Cancel(); }

        // Server-side limiting (423/429/503): lower the connection count and put the segment back in front.
        void Throttle(int i, int status)
        {
            // "Too many connections": the others that are open are what the server accepts.
            if (IsTooMany(status) && transferring > 0) limited = true;
            activeLimit = Math.Max(1, Math.Min(activeLimit, active - 1) - 1);
            var attempt = ++retries[i];
            if (attempt > MaxAttempts) { Fatal(new HttpStatusError(status)); return; }
            throttledUntil = DateTime.UtcNow.AddSeconds(Math.Min(15, 1.5 * attempt) * BackoffScale);
            if (!pending.Contains(i)) pending.AddFirst(i);
        }

        void Retry(int i, Exception? error)
        {
            var attempt = ++retries[i];
            if (attempt > MaxAttempts)
            {
                Fatal(error is null or OperationCanceledException ? new DownloadFailure(Loc.T("Segment {0} could not be completed", i + 1)) : error);
                return;
            }
            var until = DateTime.UtcNow.AddSeconds(Math.Min(10, attempt) * BackoffScale);
            if (until > throttledUntil) throttledUntil = until;
            if (!pending.Contains(i)) pending.AddLast(i);
        }

        // Dynamic segmentation: a free connection takes over the second half of the largest part still being
        // fetched, so every connection stays busy to the end instead of one slow part holding up the file.
        // The connection that had it stops at the new end (CopyAsync asks how much is still wanted before every read).
        int? Split()
        {
            var best = -1;
            long bestLeft = 0;
            foreach (var j in running)
            {
                var left = segments[j].Length - segments[j].Received;
                if (left > bestLeft) { best = j; bestLeft = left; }
            }
            if (best < 0 || bestLeft < 2 * Math.Max(1, config.MinSegmentSize)) return null;
            var old = segments[best];
            var mid = old.Start + old.Received + bestLeft / 2;
            segments[best].End = mid - 1;
            segments = [.. segments, new SegmentInfo(mid, old.End)];
            retries.Add(0);
            return segments.Length - 1;
        }

        // A refusal (or a web page) where a part was expected, with data already on disk. When the requests were
        // going straight to the address the probe had been redirected to, that address has most likely run out (a
        // signed link): the download goes back to the address it was started with, which sends each new connection
        // on to a fresh one, and the part is asked for again. `asked`: the address this part's request started at.
        // False when there is no other address to ask: the refusal stands. Not endless: there is one way back for
        // every probe, and a run probes at most 1 + MaxRestarts times.
        bool AskAgain(int i, Uri asked)
        {
            if (ReferenceEquals(asked, requestUrl))
            {
                if (resolvedFrom is not { } first) return false;
                requestUrl = first;
                resolvedFrom = null;
            }
            // else: sent before another connection took the download back; it goes to the address in use now.
            if (!pending.Contains(i)) pending.AddFirst(i);
            return true;
        }

        void Launch(int index)
        {
            active++;
            running.Add(index);
            var run = new Run(index, CancellationTokenSource.CreateLinkedTokenSource(ct));
            live.Add(run);
            tasks.Add(Task.Run(() => Segment(run)));
        }

        // The connection to drop, if one is far slower than the others measured now (or, near the end, than the parts
        // that have just finished) and its part would not be done within the next window anyway. One at a time.
        Run? Slowest(long tick)
        {
            var measured = new List<(Run Run, double Speed)>();
            foreach (var run in live)
            {
                if (run.Samples is not { } q) continue;
                q.Enqueue((tick, segments[run.Part].Received));
                while (q.Count > 1 && tick - q.ElementAt(1).Tick >= window) q.Dequeue();
                var (t0, r0) = q.Peek();
                if (tick - t0 >= window) measured.Add((run, (segments[run.Part].Received - r0) * 1000.0 / (tick - t0)));
            }
            finishedSpeeds.RemoveAll(f => tick - f.Tick > 5 * window);
            if (totalReplacements >= Math.Max(4, limit)) return null;
            foreach (var (run, speed) in measured.OrderBy(m => m.Speed))
            {
                var others = measured.Where(m => m.Run != run).Select(m => m.Speed).ToList();
                if (others.Count == 0) others = [.. finishedSpeeds.Select(f => f.Speed)];
                if (others.Count == 0 || speed * SlowFactor >= Median(others)) continue;
                var left = segments[run.Part].Length - segments[run.Part].Received;
                if (left <= speed * window / 1000 || replacements.GetValueOrDefault(run.Part) >= MaxReplacementsPerPart) continue;
                replacements[run.Part] = replacements.GetValueOrDefault(run.Part) + 1;
                totalReplacements++;
                run.Samples = null;
                return run;
            }
            return null;
        }

        async Task Segment(Run run)
        {
            var i = run.Part;
            var token = run.Cancel.Token;
            var requeue = false;
            try
            {
                string range;
                long from;
                lock (gate) { from = segments[i].Start + segments[i].Received; range = $"bytes={from}-{segments[i].End}"; }
                var validator = IfRangeValue();
                var asked = requestUrl;
                var (resp, _) = await SendAsync(range, token, validator, from: asked).ConfigureAwait(false);
                using (resp)
                {
                    var status = (int)resp.StatusCode;
                    if (status == 206 && SizeChanged(resp))
                    {
                        lock (gate) { changed = true; multi.Cancel(); }
                    }
                    else if (status == 206 && !StartsAt(resp, from))
                    {
                        // A part that begins somewhere else than asked (a broken proxy or cache) would be written to the
                        // wrong place in the file: not taken, asked for again.
                        lock (gate) Retry(i, null);
                    }
                    else if (status == 206)
                    {
                        lock (gate)
                        {
                            peakTransferring = Math.Max(peakTransferring, ++transferring);
                            run.StartTick = Environment.TickCount64;
                            run.StartReceived = segments[i].Received;
                            run.Samples = new Queue<(long, long)>([(run.StartTick, run.StartReceived)]);
                        }
                        try
                        {
                            await CopyAsync(resp,
                                () => { lock (gate) return (segments[i].Start + segments[i].Received, segments[i].Length - segments[i].Received); },
                                // A read already under way when the part was split may run past its new end: those bytes
                                // are the same file, written where they belong, and are not counted twice.
                                n => { lock (gate) segments[i].Received = Math.Min(segments[i].Length, segments[i].Received + n); },
                                token).ConfigureAwait(false);
                        }
                        finally
                        {
                            lock (gate)
                            {
                                transferring--;
                                run.Samples = null;
                                // Attempts are counted afresh only once data has come in. An answer that promises the
                                // part and then sends nothing is one more failed attempt: counted from zero each time
                                // it would be tried for ever (a single connection has no other part to get on with).
                                if (segments[i].Received > run.StartReceived) retries[i] = 0;
                            }
                        }
                        lock (gate)
                        {
                            if (segments[i].IsDone)
                            {
                                activeLimit = Math.Min(limit, activeLimit + 1);
                                var took = Environment.TickCount64 - run.StartTick;
                                if (took >= window / 2) finishedSpeeds.Add((Environment.TickCount64, (segments[i].Received - run.StartReceived) * 1000.0 / took));
                            }
                            else Retry(i, null);
                        }
                    }
                    else if (status == 200 && IsWebPage(resp))
                    {
                        lock (gate)
                        {
                            // A web page where file parts were expected: an expired link or a login/quota page. Once data
                            // is on disk, starting over would replace it with that page: stop, so it can be resumed later.
                            if (resuming || segments.Any(s => s.Received > 0))
                            {
                                if (!AskAgain(i, asked)) Fatal(new DownloadFailure(Loc.T("The server sent a web page instead of the file (the link may have expired). Try again later, or download it again from the browser.")));
                            }
                            else { fallback = true; multi.Cancel(); }
                        }
                    }
                    else if (status == 200)
                    {
                        lock (gate)
                        {
                            // With If-Range a whole-file answer means the file is no longer the one the parts on disk
                            // came from. Without it the server ignored Range: start over as a single stream.
                            if (validator != null) changed = true;
                            else fallback = true;
                            multi.Cancel();
                        }
                    }
                    else if (IsThrottle(status))
                    {
                        lock (gate) Throttle(i, status);
                    }
                    else
                    {
                        lock (gate)
                        {
                            // 401/403/410… before anything arrived: the server answered the probe but refuses parallel
                            // connections — continue on one, the way a browser downloads. Once data is on disk (or when
                            // resuming) starting over could throw it away for a login page: stop with the status instead,
                            // so the download can be resumed later with fresh cookies. Before that, a download that was
                            // redirected goes back to its first address once (AskAgain): the link may only have run out.
                            if (resuming || segments.Any(s => s.Received > 0))
                            {
                                if (!AskAgain(i, asked)) Fatal(Refused(status));
                            }
                            // (A file asked for in one part was not refused for being asked in parallel: no limit to remember.)
                            else { fallback = true; if (segments.Length > 1) acceptedConnections = 1; multi.Cancel(); }
                        }
                    }
                }
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
            catch (OperationCanceledException) when (token.IsCancellationRequested) { requeue = true; }    // dropped as slow
            catch (DiskWriteException e)
            {
                lock (gate) Fatal(new DownloadFailure(e.Message, local: true));
            }
            catch (Exception e)
            {
                lock (gate) { if (!ct.IsCancellationRequested) Retry(i, e); }
            }
            finally
            {
                lock (gate)
                {
                    active--;
                    running.Remove(i);
                    live.Remove(run);
                    if (requeue && !segments[i].IsDone && !pending.Contains(i)) pending.AddFirst(i);
                }
                run.Cancel.Dispose();
                wake.Release();
            }
        }

        while (true)
        {
            var wait = Timeout.InfiniteTimeSpan;
            Run? slow = null;
            lock (gate)
            {
                if (fatal != null || fallback || changed || ct.IsCancellationRequested) break;
                var now = DateTime.UtcNow;
                if (now >= throttledUntil)
                {
                    while (active < activeLimit && pending.First is { } node)
                    {
                        pending.RemoveFirst();
                        if (!segments[node.Value].IsDone) Launch(node.Value);
                    }
                    while (active < activeLimit && pending.Count == 0 && Split() is { } part) Launch(part);
                }
                else
                {
                    wait = throttledUntil - now + TimeSpan.FromMilliseconds(50);
                }
                if (active == 0 && pending.Count == 0) break;
                // A speed limit shares the bandwidth out unevenly between connections: no connection is slow then. Nor
                // is one dropped while the server asks to slow down (429/503): no new connection could take its place.
                if (window > 0 && live.Count > 0 && !RateLimiter.Limited && now >= throttledUntil && !limited)
                {
                    var tick = Environment.TickCount64;
                    if (tick - lastCheck >= window / 6) { lastCheck = tick; slow = Slowest(tick); }
                    var next = TimeSpan.FromMilliseconds(Math.Max(10, lastCheck + window / 6 - tick));
                    if (wait == Timeout.InfiniteTimeSpan || next < wait) wait = next;
                }
            }
            // Outside the lock: cancelling may run the connection's own clean-up on this thread.
            try { slow?.Cancel.Cancel(); } catch (ObjectDisposedException) { }
            try { await wake.WaitAsync(wait, ct).ConfigureAwait(false); }
            catch (OperationCanceledException) { break; }
        }

        try { await Task.WhenAll(tasks).ConfigureAwait(false); } catch { }
        stop.ThrowIfCancellationRequested();
        if (fatal != null) throw fatal;
        if (changed)
        {
            if (++restarts > MaxRestarts)
            {
                // A file asked for in one part that comes back with another size every time is made on request (a
                // generated page or report): it cannot be resumed, so it is fetched the plain way, as it was before
                // one connection went through Range.
                if (segments.Length == 1)
                {
                    OnProgress?.Invoke(0, []);
                    await RunSingleAsync(stop, reportProbe: true).ConfigureAwait(false);
                    return;
                }
                throw new DownloadFailure(Loc.T("The file on the server keeps changing"));
            }
            lock (flushGate)
            {
                CloseFile();
                lock (gate) segments = [];
                OnFlushed?.Invoke(0, []);
            }
            // The item drops the old parts now: were the app to stop before the new ones are reported, a later
            // resume would trust them, against a fresh part file and the new file's validators.
            OnProgress?.Invoke(0, []);
            OnRestart?.Invoke();
            await RunFreshAsync(stop).ConfigureAwait(false);
            return;
        }
        if (fallback)
        {
            // The part file and the segment state stay as they are until the single stream is actually served.
            // It reports what it finds (no ranges, its own length), so the item does not keep the probe's answer.
            await RunSingleAsync(stop, reportProbe: true).ConfigureAwait(false);
            return;
        }
        lock (gate)
        {
            if (segments.Any(s => !s.IsDone)) throw new DownloadFailure(Loc.T("Segment {0} could not be completed", Array.FindIndex(segments, s => !s.IsDone) + 1));
        }
    }

    /// One connection fetching one part: its own cancellation (to drop it when slow) and, while data comes in, samples
    /// of its progress (tick, bytes received). Guarded by `gate`.
    private sealed class Run(int part, CancellationTokenSource cancel)
    {
        public int Part { get; } = part;
        public CancellationTokenSource Cancel { get; } = cancel;
        public Queue<(long Tick, long Received)>? Samples;
        public long StartTick, StartReceived;
    }

    private static double Median(List<double> values)
    {
        values.Sort();
        var mid = values.Count / 2;
        return values.Count % 2 == 1 ? values[mid] : (values[mid - 1] + values[mid]) / 2;
    }

    private static bool IsWebPage(HttpResponseMessage resp) =>
        resp.Content.Headers.ContentType?.MediaType is { } type
        && (type.Equals("text/html", StringComparison.OrdinalIgnoreCase) || type.Equals("application/xhtml+xml", StringComparison.OrdinalIgnoreCase));

    /// A refusal once part of the file is here, and with no other address left to ask. 403 and 410 are what a link
    /// that has run out answers with: the message says so, and what to do, instead of the bare number. The status is
    /// kept, so the download can still be handed to the browser, which reopens the page it came from.
    internal static HttpStatusError Refused(int status) => status is 403 or 410
        ? new HttpStatusError(status, Loc.T("The link of this download has expired, or the server no longer allows it (HTTP {0}). Start the download again from the page it came from.", status))
        : new HttpStatusError(status);

    /// Statuses that mean "slow down / try again later" rather than "no".
    internal static bool IsThrottle(int status) => IsTooMany(status) || status is 408 or 425 or 500 or 502 or 504;

    /// How file servers say "too many connections". 423 (Locked): myabandonware.com serves 5 connections per visitor
    /// and redirects every further one to a page that answers with it (Victus, 30 Dec 2026).
    internal static bool IsTooMany(int status) => status is 423 or 429 or 503;

    // ---- Single stream (no Range support) ----

    /// `reportProbe`: the Range probe was refused, so this plain GET also reports what a probe would have.
    private async Task RunSingleAsync(CancellationToken ct, bool reportProbe = false)
    {
        var (resp, finalUrl) = await SendAsync(null, ct).ConfigureAwait(false);
        using (resp)
        {
            var status = (int)resp.StatusCode;
            if (status is < 200 or > 299) throw new HttpStatusError(status);
            // From here on the download starts over as one stream into a fresh part file.
            lock (flushGate)
            {
                CloseFile();
                lock (gate) { segments = []; single = true; singleReceived = 0; }
                OnFlushed?.Invoke(0, []);
            }
            OpenFile(create: true, preallocate: null);
            // The real GET may differ from the probe (dynamic responses); trust its Content-Length.
            var total = resp.Content.Headers.ContentLength is > 0 and var n ? n : -1;
            if (reportProbe)
            {
                requestUrl = finalUrl;
                OnProbe?.Invoke(new ProbeResult(total, false, FileNameFromContentDisposition(Header(resp, "Content-Disposition")),
                    Header(resp, "Content-Type")?.Split(';')[0].Trim(), finalUrl));
            }
            try
            {
                await CopyAsync(resp,
                    () => { lock (gate) return (singleReceived, total > 0 ? total - singleReceived : long.MaxValue); },
                    n => { lock (gate) singleReceived += n; },
                    ct).ConfigureAwait(false);
            }
            catch (DiskWriteException e)
            {
                throw new DownloadFailure(e.Message, local: true);
            }
            long got;
            lock (gate) got = singleReceived;
            if (total > 0 && got < total) throw new DownloadFailure(Loc.T("Connection closed early ({0}/{1} bytes)", got, total));
        }
    }

    // ---- Content-Disposition ----

    public static string? FileNameFromContentDisposition(string? header)
    {
        if (string.IsNullOrEmpty(header)) return null;
        // RFC 5987: filename*=UTF-8''file%20name.zip
        var m = Regex.Match(header, @"filename\*\s*=\s*[^']*'[^']*'([^;]+)", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
        if (m.Success)
        {
            try
            {
                var decoded = Uri.UnescapeDataString(m.Groups[1].Value.Trim()).Trim('"');
                if (decoded.Length > 0) return decoded;
            }
            catch { }
        }
        m = Regex.Match(header, "filename\\s*=\\s*\"([^\"]*)\"", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
        if (m.Success) return m.Groups[1].Value.Length > 0 ? RepairUtf8(m.Groups[1].Value) : null;
        m = Regex.Match(header, @"filename\s*=\s*([^;]+)", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
        if (m.Success)
        {
            var v = m.Groups[1].Value.Trim();
            return v.Length > 0 ? RepairUtf8(v) : null;
        }
        return null;
    }

    /// Headers are decoded as Latin-1, but many servers put raw UTF-8 into `filename="…"`.
    /// If the bytes form valid UTF-8, use that reading ("Ã¶zet.pdf" → "özet.pdf").
    private static string RepairUtf8(string s)
    {
        if (s.All(c => c < 0x80) || s.Any(c => c > 0xFF)) return s;
        try
        {
            var strict = new UTF8Encoding(false, throwOnInvalidBytes: true);
            return strict.GetString(Encoding.Latin1.GetBytes(s));
        }
        catch (ArgumentException)
        {
            return s;
        }
    }
}
