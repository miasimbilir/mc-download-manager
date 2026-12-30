using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using System.Text;

namespace MCDM.Tests;

/// A deliberately awkward origin server: ranges, no ranges, rate limits, dropped connections, redirects.
public sealed class TestServer : IDisposable
{
    private readonly TcpListener listener = new(IPAddress.Loopback, 0);
    private readonly CancellationTokenSource cts = new();
    public int Port { get; }
    /// Replaceable: /etag serves whatever is here, under an ETag that changes with it.
    public byte[] Data { get; set; }
    public int Version = 1;

    public ConcurrentQueue<(string Path, Dictionary<string, string> Headers, string Method)> Requests { get; } = new();
    public int MaxConcurrent;           // /throttle: answer 429 above this many open transfers
    public bool LimitPage;              // /throttle: … by a redirect to a page that says 423 (myabandonware.com), the probe included
    public int DropFirst;               // /flaky: cut this many range responses short
    public int WrongStartOnce = 1;
    public int Changes;
    public int BusyFirst;               // /busy: answer this many part requests with 503 (an overloaded server)
    public int ChunkDelayMs;            // /slow: pause between chunks
    public long SlowStart = -1;         // /one-slow: the part request starting here trickles (once), the others do not
    public int SlowOnce = 1;
    public int SlowChunkDelayMs;
    public int Token = 1;               // /signed: the signature that is valid now; /link redirects to it
    public int? Issued;                 // /link: hands out this signature instead (a site that keeps giving a dead link)
    public int ExpiredStatus = 403;     // /signed: what a signature that is no longer valid is answered with
    public bool ExpiredPage;            // /signed: … or with a web page that says so (200)
    public int Refused;                 // /signed: requests turned away
    public Action? OnCut;               // /flaky, /signed: called when a response is cut short, before the connection closes
    private int concurrent;
    public int PeakConcurrent;
    public int Throttled;

    public TestServer(int size = 6 * 1024 * 1024)
    {
        Data = new byte[size];
        new Random(42).NextBytes(Data);
        listener.Start();
        Port = ((IPEndPoint)listener.LocalEndpoint).Port;
        _ = Task.Run(Accept);
    }

    public string Url(string path, string host = "127.0.0.1") => $"http://{host}:{Port}{path}";

    private async Task Accept()
    {
        while (!cts.IsCancellationRequested)
        {
            TcpClient c;
            try { c = await listener.AcceptTcpClientAsync(cts.Token); } catch { return; }
            _ = Task.Run(() => Serve(c));
        }
    }

    private async Task Serve(TcpClient client)
    {
        using (client)
        {
            try
            {
                var stream = client.GetStream();
                while (true)
                {
                    var head = await ReadHead(stream);
                    if (head == null) return;
                    var lines = head.Split("\r\n");
                    var method = lines[0].Split(' ')[0];
                    var path = lines[0].Split(' ')[1];
                    var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                    foreach (var l in lines.Skip(1))
                    {
                        var i = l.IndexOf(':');
                        if (i > 0) headers[l[..i].Trim()] = l[(i + 1)..].Trim();
                    }
                    Requests.Enqueue((path, headers, method));
                    if (!await Respond(stream, path, headers, method == "HEAD")) return;
                }
            }
            catch { }
        }
    }

    private static async Task<string?> ReadHead(NetworkStream s)
    {
        var buf = new List<byte>();
        var one = new byte[1];
        while (true)
        {
            if (await s.ReadAsync(one) == 0) return null;
            buf.Add(one[0]);
            var n = buf.Count;
            if (n >= 4 && buf[n - 4] == 13 && buf[n - 3] == 10 && buf[n - 2] == 13 && buf[n - 1] == 10)
                return Encoding.ASCII.GetString(buf.ToArray(), 0, n - 4);
        }
    }

    private static Task Head(NetworkStream s, string status, params string[] headers) =>
        s.WriteAsync(Encoding.ASCII.GetBytes($"HTTP/1.1 {status}\r\n" + string.Concat(headers.Select(h => h + "\r\n")) + "\r\n")).AsTask();

    private static (long, long)? Range(Dictionary<string, string> headers, long total)
    {
        if (!headers.TryGetValue("Range", out var r) || !r.StartsWith("bytes=")) return null;
        var parts = r[6..].Split('-');
        var start = long.Parse(parts[0]);
        var end = parts[1].Length > 0 ? Math.Min(long.Parse(parts[1]), total - 1) : total - 1;
        return (start, end);
    }

    /// Returns false when the connection must be closed.
    private async Task<bool> Respond(NetworkStream s, string path, Dictionary<string, string> headers, bool head)
    {
        var route = path.Split('?')[0];
        var data = Data;
        var total = data.LongLength;
        var range = Range(headers, total);
        var etag = $"\"v{Version}\"";

        switch (route)
        {
            case "/redirect-cross":
                // 127.0.0.1 -> localhost is a different origin for the credential rule
                await Head(s, "302 Found", $"Location: http://localhost:{Port}/file", "Content-Length: 0");
                return true;
            case "/redirect-same":
                await Head(s, "302 Found", "Location: /file", "Content-Length: 0");
                return true;
            case "/missing":
                await Head(s, "404 Not Found", "Content-Length: 0");
                return true;
            case "/norange":
                range = null;
                break;
            case "/no-range-requests":
                // Anti download-manager check: any Range request is refused, the plain GET a browser sends is served.
                if (range != null) { await Head(s, "403 Forbidden", "Content-Length: 0"); return true; }
                break;
            case "/no-parallel":
                // Answers the probe, refuses the parallel segment requests.
                if (range is not null and not (0, 0)) { await Head(s, "403 Forbidden", "Content-Length: 0"); return true; }
                break;
            case "/late-refusal":
                // Serves the probe and the first segment, then refuses the rest (a link that expires mid-download).
                if (range is (0, 0) || range is (0, _)) break;
                if (range != null) { await Task.Delay(400); await Head(s, "403 Forbidden", "Content-Length: 0"); return true; }
                break;
            case "/forbidden":
                await Head(s, "403 Forbidden", "Content-Length: 0");
                return true;
            case "/not-a-browser":
                // Like w3.org (Victus, round 9): a browser's User-Agent without the rest of what a browser sends is a bot.
                if (headers.GetValueOrDefault("User-Agent", "").StartsWith("Mozilla/")) { await Head(s, "403 Forbidden", "Content-Length: 0"); return true; }
                break;
            case "/busy":
                if (range is not null and not (0, 0) && Interlocked.Decrement(ref BusyFirst) >= 0)
                {
                    await Head(s, "503 Service Unavailable", "Content-Length: 0", "Connection: close");
                    return false;
                }
                break;
            case "/head-refused":
                // Signed links are often signed for GET only.
                if (head) { await Head(s, "403 Forbidden", "Content-Length: 0"); return true; }
                break;
            case "/etag":
                // If-Range: the range only while the file is still the one named.
                if (headers.TryGetValue("If-Range", out var ifRange) && ifRange != etag) range = null;
                break;
            case "/lie":
                // Advertises ranges on the probe, then ignores them
                if (range is (0, 0)) break;
                range = null;
                break;
            case "/link":
                // A lasting address that sends on to a signed one, the way download pages and release assets do.
                await Head(s, "302 Found", $"Location: /signed?t={Issued ?? Volatile.Read(ref Token)}", "Content-Length: 0");
                return true;
            case "/signed":
                // Served only under the signature that is valid now.
                if (path != $"/signed?t={Volatile.Read(ref Token)}")
                {
                    Interlocked.Increment(ref Refused);
                    if (ExpiredPage)
                    {
                        var page = Encoding.ASCII.GetBytes("<html><body>This link has expired.</body></html>");
                        await Head(s, "200 OK", "Content-Type: text/html", $"Content-Length: {page.Length}");
                        if (!head) await s.WriteAsync(page);
                    }
                    else await Head(s, $"{ExpiredStatus} Refused", "Content-Length: 0");
                    return true;
                }
                break;
            case "/unknown-size":
                // Answers the probe with a part, but does not tell the size of the file.
                if (range is (0, 0))
                {
                    await Head(s, "206 Partial Content", "Content-Range: bytes 0-0/*", "Content-Length: 1", "Accept-Ranges: bytes", "Content-Type: application/octet-stream");
                    await s.WriteAsync(data.AsMemory(0, 1));
                    return true;
                }
                break;
            case "/wrong-start":
                // The first part asked for (not the probe) comes from further on than asked: a broken proxy or cache.
                if (range is (var askedFrom, var askedTo) && askedTo > 0 && Interlocked.Decrement(ref WrongStartOnce) >= 0)
                    range = (Math.Min(askedTo, askedFrom + 1000), askedTo);
                break;
            case "/changing":
                // Made on request: every answer to a part has another size. The plain GET sends the whole file.
                if (range is not null)
                {
                    total = data.LongLength - 1 - Interlocked.Increment(ref Changes) % 7;
                    range = Range(headers, total);
                }
                break;
            case "/empty-parts":
                // Promises every part and sends none of it.
                if (range is not null and not (0, 0))
                {
                    var (first, last) = range.Value;
                    await Head(s, "206 Partial Content", $"Content-Range: bytes {first}-{last}/{total}", $"Content-Length: {last - first + 1}", "Accept-Ranges: bytes");
                    return false;
                }
                break;
        }

        if (route == "/423")
        {
            await Head(s, "423 Locked", "Content-Type: text/html; charset=utf-8", "Content-Length: 0");
            return true;
        }
        if (route == "/throttle" && LimitPage && range is (0, 0) && Volatile.Read(ref concurrent) >= MaxConcurrent)
        {
            await Head(s, "307 Temporary Redirect", "Location: /423", "Content-Type: text/html", "Content-Length: 0");
            return true;
        }
        if (route == "/throttle" && range is not (0, 0))
        {
            if (Interlocked.Increment(ref concurrent) > MaxConcurrent)
            {
                Interlocked.Decrement(ref concurrent);
                Interlocked.Increment(ref Throttled);
                if (LimitPage) await Head(s, "307 Temporary Redirect", "Location: /423", "Content-Type: text/html", "Content-Length: 0", "Connection: close");
                else await Head(s, "429 Too Many Requests", "Content-Length: 0", "Connection: close");
                return false;
            }
            InterlockedMax(ref PeakConcurrent, concurrent);
        }

        try
        {
            var extra = new List<string>();
            if (route is "/named" or "/no-range-requests") extra.Add("Content-Disposition: attachment; filename=\"report 2026.pdf\"");
            if (route == "/etag") { extra.Add($"ETag: {etag}"); extra.Add("Last-Modified: Thu, 29 Oct 2026 10:00:00 GMT"); }
            if (route == "/typed") extra.Add("Content-Type: application/pdf");
            else extra.Add("Content-Type: application/octet-stream");

            long start = 0, end = total - 1;
            if (range is { } r)
            {
                (start, end) = r;
                await Head(s, "206 Partial Content", [$"Content-Range: bytes {start}-{end}/{total}", $"Content-Length: {end - start + 1}", "Accept-Ranges: bytes", .. extra]);
            }
            else
            {
                await Head(s, "200 OK", [$"Content-Length: {total}", .. head && route is not ("/norange" or "/no-range-requests") ? (string[])["Accept-Ranges: bytes"] : [], .. extra]);
            }
            if (head) return true;

            var length = end - start + 1;
            var trickle = route == "/one-slow" && range != null && start == SlowStart && Interlocked.Decrement(ref SlowOnce) >= 0;
            var cut = route is "/flaky" or "/signed" && length > 1 && Interlocked.Decrement(ref DropFirst) >= 0 ? length / 2 : -1;
            const int chunk = 64 * 1024;
            for (long sent = 0; sent < length;)
            {
                if (cut >= 0 && sent >= cut) { OnCut?.Invoke(); return false; }      // drop the connection mid-body
                var n = (int)Math.Min(chunk, length - sent);
                await s.WriteAsync(data.AsMemory((int)(start + sent), n));
                sent += n;
                if (trickle) await Task.Delay(SlowChunkDelayMs);
                else if (ChunkDelayMs > 0 && (route is "/slow" or "/throttle" or "/etag" or "/one-slow" || (route == "/slow-start" && start == 0))) await Task.Delay(ChunkDelayMs);
            }
            return true;
        }
        finally
        {
            if (route == "/throttle" && range is not (0, 0)) Interlocked.Decrement(ref concurrent);
        }
    }

    private static void InterlockedMax(ref int target, int value)
    {
        int current;
        while (value > (current = Volatile.Read(ref target)))
            if (Interlocked.CompareExchange(ref target, value, current) == current) break;
    }

    public void Dispose()
    {
        cts.Cancel();
        listener.Stop();
    }
}
