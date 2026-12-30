using System.Collections.ObjectModel;
using System.Diagnostics;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace MCDM;

public sealed class NewDownloadRequest(Uri url)
{
    public Uri Url { get; } = url;
    public string? FileName { get; set; }
    public string? Referer { get; set; }
    public string? UserAgent { get; set; }
    public string? CookieHeader { get; set; }
    public List<BrowserCookie>? Cookies { get; set; }
    public DownloadKind Kind { get; set; } = DownloadKind.file;
    public Dictionary<string, string> ExtraHeaders { get; set; } = new(StringComparer.OrdinalIgnoreCase);
    public int? Segments { get; set; }
    /// Handed over by the browser rather than typed or pasted into the app: the user has not seen it yet,
    /// so a file is shown first ("download this?") and an address that is already in the list is not added twice.
    public bool Confirm { get; set; }
    /// The user asked for another copy of something that was already downloaded.
    public bool AllowDuplicate { get; set; }
    /// The browser whose extension sent it (chrome, edge, brave, opera, firefox).
    public string? SourceBrowser { get; set; }
}

public enum DownloadDecision { Start, Later, Cancel }

/// The answer to "download this file?". `Directory` and `FileName` are null unless the user changed them.
public sealed record DownloadAnswer(DownloadDecision Decision, string? Directory = null, string? FileName = null, bool DontAskAgain = false)
{
    public static DownloadAnswer Start { get; } = new(DownloadDecision.Start);
}

public enum DuplicateDecision { Open, Reveal, DownloadAgain, Cancel }

/// What to do with the computer once nothing is left to download. Chosen for one run of the queue.
public enum QueueEndAction { None, Sleep, Shutdown }

public enum HandOffDecision { Browser, Retry, Close }

/// The answer to "download in the browser instead?". `Always`: leave this site's downloads to the browser from now on.
public sealed record HandOffAnswer(HandOffDecision Decision, bool Always = false)
{
    public static HandOffAnswer Close { get; } = new(HandOffDecision.Close);
}

public sealed record BrowserCookie(string Name, string Value, string Domain, string Path, bool Secure, double ExpirationDate);

/// What the store needs from the UI. The app implements it; headless use gets `NoUi`.
public interface IStoreUi
{
    void ShowDetail(Guid id);
    void DetailCompleted(Guid id, bool autoClose);
    /// The download left the app (handed to the browser): its window goes too.
    void CloseDetail(Guid id) { }
    void NotifyCompleted(DownloadItem item);
    /// Asks once whether to download the tools a video needs ("yt-dlp", "ffmpeg", "deno"). Returns (install, don't ask
    /// again); the latter only counts when deno is all that is asked for.
    Task<(bool Install, bool DontAskAgain)> AskInstallToolsAsync(IReadOnlyList<string> tools);
    /// Lets the user pick a resolution (or audio only) for a video. null = the user cancelled the download.
    Task<VideoFormatAnswer?> AskVideoFormatAsync(DownloadItem item, VideoInfo info);
    /// Shows a file the browser handed over (its size and the server's name for it arrive on the item a
    /// moment later) and asks whether and where to download it. Without a UI: download it as it is.
    Task<DownloadAnswer> AskDownloadAsync(DownloadItem item) => Task.FromResult(DownloadAnswer.Start);
    /// The browser handed over something that was downloaded before and is still on disk.
    /// Without a UI: download it again (it gets a numbered name).
    Task<DuplicateDecision> AskDuplicateAsync(DownloadItem existing) => Task.FromResult(DuplicateDecision.DownloadAgain);
    /// The last download ended and the user asked for the computer to sleep or shut down after that.
    void QueueFinished(QueueEndAction action) { }
    /// The queue ended, but a download in it failed: the computer is left as it is, and the user is told why.
    void QueueEndSkipped(QueueEndAction action) { }
    /// A file the app could not get (the server refused it): offer to download it in the browser instead.
    /// `site` is the site the download belongs to. Without a UI: leave it failed.
    Task<HandOffAnswer> AskHandOffAsync(DownloadItem item, string site) => Task.FromResult(HandOffAnswer.Close);
}

public sealed class NoUi : IStoreUi
{
    public void ShowDetail(Guid id) { }
    public void DetailCompleted(Guid id, bool autoClose) { }
    public void NotifyCompleted(DownloadItem item) { }
    public Task<(bool Install, bool DontAskAgain)> AskInstallToolsAsync(IReadOnlyList<string> tools) => Task.FromResult((false, false));
    public Task<VideoFormatAnswer?> AskVideoFormatAsync(DownloadItem item, VideoInfo info) => Task.FromResult<VideoFormatAnswer?>(VideoFormatAnswer.Default);
}

/// State of all downloads, the queue and persistence. Used on the main thread only.
public sealed class DownloadStore
{
    public ObservableCollection<DownloadItem> Items { get; } = [];
    public AppSettings Settings { get; }
    public IStoreUi Ui { get; set; } = new NoUi();

    /// Raised after anything changed (twice a second at most while downloads run): counts, speeds, states.
    public event Action? Changed;

    private readonly Dictionary<Guid, SegmentedDownloader> downloaders = [];
    private readonly Dictionary<Guid, Process> videoProcesses = [];
    /// yt-dlp downloads several files (video, audio): bytes completed in earlier phases + approx total.
    private readonly Dictionary<Guid, (long Base, long LastDownloaded, long ApproxTotal)> videoPhase = [];
    /// Video downloads waiting for the tools question and the installs to finish.
    private readonly List<Guid> toolWaiters = [];
    private bool toolPrompting;
    private bool denoDeclinedThisLaunch;
    /// The tools each video has already been asked about: refused or failed ones are not asked again for it (it goes on
    /// without them, and fails with the reason when yt-dlp is missing) until the user resumes it. A new video asks again.
    private readonly Dictionary<Guid, HashSet<string>> toolsAsked = [];
    /// Why a tool could not be installed, kept for the video's log (StartVideo clears the log).
    private readonly Dictionary<Guid, string> toolNotes = [];
    /// Video downloads that are retried without cookies after YouTube rejected the signed-in client.
    private readonly HashSet<Guid> cookielessVideos = [];
    /// Videos whose formats are being listed, or whose quality question is on screen.
    private readonly Dictionary<Guid, CancellationTokenSource> formatQuestions = [];
    /// Videos that have been through the quality question in this run (answered, or nothing to choose from).
    private readonly HashSet<Guid> formatDecided = [];
    /// Files whose "download this?" question is on screen.
    private readonly Dictionary<Guid, CancellationTokenSource> confirmations = [];
    /// Finished downloads whose "you already have this" question is on screen.
    private readonly HashSet<Guid> duplicateQuestions = [];
    /// Playlists: which video yt-dlp is at.
    private readonly Dictionary<Guid, (int Index, int Count)> playlistPosition = [];
    private QueueEndAction whenDone;
    /// Failed downloads waiting for the "download in the browser instead?" question, one at a time.
    private readonly List<Guid> handOffQueue = [];
    private bool handOffAsking;
    /// Sites the extensions must leave to the browser for a few minutes (a download was just handed back to it).
    private readonly Dictionary<string, DateTime> browserBypass = new(StringComparer.Ordinal);
    private readonly Dictionary<Guid, (long Bytes, long Ticks)> samples = [];
    /// How much of each download that has run since the app started is on the disk itself, no longer only in the
    /// system's write cache (SegmentedDownloader.OnFlushed). This, not the live count, is what downloads.json says
    /// of it: after a power failure the list must not claim bytes that never reached the disk, or the file would be
    /// finished around a hole of zeros and nobody would notice. A download that is not in here has not run since
    /// the list was read, and is as the list says.
    private readonly Dictionary<Guid, (long Received, List<SegmentInfo> Segments)> flushed = [];
    /// Downloads whose part file could not be flushed when they last stopped (SegmentedDownloader.OnFlushFailed):
    /// their live count is not to be trusted, and the next start goes on from `flushed`.
    private readonly HashSet<Guid> unflushed = [];
    private readonly Timer timer;
    private readonly string storePath;
    private int tickCount;
    private bool saveScheduled;
    private bool dirty;

    public DownloadStore(AppSettings settings, string? storePath = null)
    {
        Settings = settings;
        this.storePath = storePath ?? AppPaths.DownloadsFile;
        Load();
        RateLimiter.BytesPerSecond = settings.SpeedLimitBytes;
        settings.PropertyChanged += OnSettingsChanged;
        timer = new Timer(_ => MainThread.Post(Tick), null, 500, 500);
    }

    private void OnSettingsChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs e)
    {
        if (e.PropertyName is not (nameof(AppSettings.SpeedLimitEnabled) or nameof(AppSettings.SpeedLimitKb))) return;
        RateLimiter.BytesPerSecond = Settings.SpeedLimitBytes;
        RaiseChanged();
    }

    /// One-shot: what happens to the computer when the last download has ended. Back to None once it fired.
    public QueueEndAction WhenDone
    {
        get => whenDone;
        set
        {
            if (whenDone == value) return;
            // Chosen anew: nothing has ended since. Switched from one action to the other (sleep, shut down) while
            // the first still waits for a question to be answered: what has ended still counts.
            if (whenDone == QueueEndAction.None) endedSince = false;
            whenDone = value;
            // What had failed before the choice was made (and was seen then) does not count against it.
            failedBefore = [.. Items.Where(i => i.State == DownloadState.failed).Select(i => i.Id)];
            handedOff = false;
            RaiseChanged();
        }
    }

    // ---- Queries ----

    /// Final folder for an item: base folder, plus a category subfolder when enabled; a folder the user
    /// picked for this download is taken as it is.
    public string DestinationDirectory(DownloadItem item) =>
        Settings.OrganizeByCategory && !item.ExactDirectory ? Path.Combine(item.Directory, item.Category.Label()) : item.Directory;

    /// Where `item` would go under another name (the category follows the extension).
    public string DestinationDirectory(DownloadItem item, string fileName) =>
        Settings.OrganizeByCategory && !item.ExactDirectory ? Path.Combine(item.Directory, FileCategories.Detect(fileName, item.Kind).Label()) : item.Directory;

    public string DestinationPath(DownloadItem item) => Path.Combine(DestinationDirectory(item), item.FileName);

    /// Another folder for a download that has not started: taken as it is (no category subfolder). False once
    /// something has been fetched, since its part file is already in the old folder.
    public bool SetDirectory(Guid id, string directory)
    {
        if (Find(id) is not { NotStarted: true } || string.IsNullOrWhiteSpace(directory)) return false;
        Update(id, i => { i.Directory = directory; i.ExactDirectory = true; });
        ScheduleSave();
        RaiseChanged();
        return true;
    }

    public int ActiveCount => Items.Count(i => i.State.IsActive());
    public int UnfinishedCount => Items.Count(i => !i.IsFinished);
    public double TotalSpeed => Items.Where(i => i.State == DownloadState.downloading).Sum(i => i.Speed);

    /// Byte-weighted progress of active downloads with a known size (null when nothing measurable is running).
    public double? OverallProgress
    {
        get
        {
            long total = 0, received = 0;
            foreach (var i in Items)
            {
                if (!i.State.IsActive() || i.TotalBytes <= 0) continue;
                total += i.TotalBytes;
                received += Math.Min(i.ReceivedBytes, i.TotalBytes);
            }
            return total > 0 ? (double)received / total : null;
        }
    }

    public DownloadItem? Find(Guid id) => Items.FirstOrDefault(i => i.Id == id);

    private void Update(Guid id, Action<DownloadItem> mutate)
    {
        var item = Find(id);
        if (item == null) return;
        mutate(item);
        item.Touch();
        dirty = true;
    }

    private void RaiseChanged()
    {
        dirty = false;
        Changed?.Invoke();
    }

    // ---- Adding ----

    public DownloadItem Add(NewDownloadRequest req)
    {
        var headers = new Dictionary<string, string>(req.ExtraHeaders, StringComparer.OrdinalIgnoreCase);
        if (!string.IsNullOrEmpty(req.Referer)) headers["Referer"] = req.Referer;
        if (!string.IsNullOrEmpty(req.UserAgent)) headers["User-Agent"] = req.UserAgent;
        if (!string.IsNullOrEmpty(req.CookieHeader)) headers["Cookie"] = req.CookieHeader;
        if (!headers.ContainsKey("User-Agent")) headers["User-Agent"] = DefaultUserAgent;

        var fromBrowser = req.Confirm && req.Kind == DownloadKind.file;
        if (fromBrowser && !req.AllowDuplicate && AlreadyKnown(req, headers) is { } known) return known;

        var name = string.IsNullOrEmpty(req.FileName) ? FileNames.FromUrl(req.Url) : req.FileName;
        if (req.Kind == DownloadKind.video) name = req.Url.Host.Length > 0 ? req.Url.Host : "video";
        name = FileNames.Sanitize(name);

        var item = new DownloadItem
        {
            Url = req.Url.AbsoluteUri,
            FileName = name,
            Directory = Settings.DownloadDirectory,
            Kind = req.Kind,
            Headers = headers,
            RequestedSegments = req.Segments ?? 0,
            SourceBrowser = req.SourceBrowser,
        };
        if (req.Kind == DownloadKind.video && req.Cookies is { Count: > 0 })
            item.CookieFile = WriteCookieFile(req.Cookies, item.Id);
        try { Directory.CreateDirectory(item.Directory); } catch { }
        Items.Insert(0, item);
        ScheduleSave();
        if (fromBrowser && Settings.AskBeforeDownload) AskBeforeStart(item);
        else
        {
            if (Settings.AutoStart) PumpQueue();
            if (Settings.ShowDetailOnStart) Ui.ShowDetail(item.Id);
        }
        RaiseChanged();
        return item;
    }

    /// The browser handed over an address that is already in the list. An unfinished download is shown
    /// instead of being added a second time; for a finished one whose file is still there the user is asked.
    /// Returns the existing item, or null when the request should be added as usual.
    private DownloadItem? AlreadyKnown(NewDownloadRequest req, Dictionary<string, string> headers)
    {
        var url = req.Url.AbsoluteUri;
        foreach (var old in Items.Where(i => i.Kind == DownloadKind.file && i.Url == url).ToList())
        {
            switch (old.State)
            {
                case DownloadState.cancelled:
                    Remove(old.Id);                     // the new request takes its place
                    break;
                case DownloadState.completed:
                    if (!FileNames.Exists(old.FinalPath)) break;
                    if (duplicateQuestions.Add(old.Id)) AskAboutDuplicate(old, req);
                    return old;
                case DownloadState.failed:
                    // Try again with what the browser sends now (an expired sign-in is a common reason for the failure).
                    old.Headers = headers;
                    Resume(old.Id);
                    if (Settings.ShowDetailOnStart) Ui.ShowDetail(old.Id);
                    return old;
                default:
                    if (old.State == DownloadState.paused) old.Headers = headers;
                    if (!old.AwaitingConfirmation) Ui.ShowDetail(old.Id);
                    return old;
            }
        }
        return null;
    }

    private void AskAboutDuplicate(DownloadItem old, NewDownloadRequest req)
    {
        var id = old.Id;
        Ui.AskDuplicateAsync(old).ContinueWith(t => MainThread.Post(() =>
        {
            duplicateQuestions.Remove(id);
            MainThread.Post(QueueMayHaveEnded);     // once what the answer starts (if anything) is in the list
            switch (t.IsCompletedSuccessfully ? t.Result : DuplicateDecision.Cancel)
            {
                case DuplicateDecision.Open: Open(old); break;
                case DuplicateDecision.Reveal: Reveal(old); break;
                case DuplicateDecision.DownloadAgain:
                    // The user has just asked for it: no second question, and it starts now.
                    req.AllowDuplicate = true;
                    req.Confirm = false;
                    var again = Add(req);
                    if (again.State == DownloadState.queued) StartNow(again.Id);
                    break;
            }
        }));
    }

    /// A file from the browser waits in the list until the user has seen what it is and where it goes.
    private void AskBeforeStart(DownloadItem item)
    {
        var id = item.Id;
        var cts = new CancellationTokenSource();
        confirmations[id] = cts;
        item.AwaitingConfirmation = true;
        bool Waiting() => confirmations.TryGetValue(id, out var c) && ReferenceEquals(c, cts);

        // Size and the server's name for the file, for the question. The download asks again when it starts.
        var url = item.Uri;
        var headers = new Dictionary<string, string>(item.Headers, StringComparer.OrdinalIgnoreCase);
        Task.Run(async () =>
        {
            ProbeResult? probe = null;
            int? refused = null;
            try { probe = await SegmentedDownloader.ProbeOnceAsync(url, headers, cts.Token).ConfigureAwait(false); }
            catch (HttpStatusError e) { refused = e.Status; }     // shown in the question; the download may still work
            catch { }               // the question works without it; a real problem shows when the download starts
            MainThread.Post(() =>
            {
                if (!Waiting() || Find(id) is not { } current) return;
                if (probe != null) ApplyProbe(current, probe);
                current.ProbeStatus = refused;
                current.Probed = true;
                current.Touch();
                RaiseChanged();
            });
        });

        Ui.AskDownloadAsync(item).ContinueWith(t => MainThread.Post(() =>
        {
            if (!Waiting()) return;         // removed or paused meanwhile, or the app is closing
            StopConfirmation(id);
            var answer = t.IsCompletedSuccessfully ? t.Result : DownloadAnswer.Start;
            if (answer.DontAskAgain) Settings.AskBeforeDownload = false;
            if (answer.Decision == DownloadDecision.Cancel) { Remove(id); return; }
            Update(id, i =>
            {
                if (!string.IsNullOrWhiteSpace(answer.FileName) && FileNames.Sanitize(answer.FileName) is var name && name != i.FileName)
                {
                    i.FileName = name;
                    i.NameLocked = true;
                }
                if (!string.IsNullOrWhiteSpace(answer.Directory))
                {
                    i.Directory = answer.Directory;
                    i.ExactDirectory = true;
                }
                if (answer.Decision == DownloadDecision.Later) i.State = DownloadState.paused;
            });
            ScheduleSave();
            if (answer.Decision == DownloadDecision.Start && Find(id) is { } go)
            {
                // The user has just said "download": it starts now, whatever the queue settings are.
                StartItem(go);
                if (Settings.ShowDetailOnStart) Ui.ShowDetail(id);
            }
            RaiseChanged();
        }));
    }

    private void StopConfirmation(Guid id)
    {
        if (!confirmations.Remove(id, out var cts)) return;
        try { cts.Cancel(); } catch { }
        if (Find(id) is { } item) item.AwaitingConfirmation = false;
        MainThread.Post(QueueMayHaveEnded);     // that may have been the last thing the queue waited for
    }

    public int AddUrls(string text, DownloadKind kind, int? segments = null)
    {
        var count = 0;
        foreach (var line in text.Split(['\n', '\r'], StringSplitOptions.RemoveEmptyEntries))
        {
            if (Links.ParseHttp(line.Trim()) is not { } url) continue;
            Add(new NewDownloadRequest(url) { Kind = kind, Segments = segments });
            count++;
        }
        return count;
    }

    // ---- Queue ----

    public void PumpQueue()
    {
        var slots = Math.Max(0, Settings.MaxConcurrent - ActiveCount);
        foreach (var item in Items.Reverse().ToList())
        {
            if (slots <= 0) break;
            if (item.State != DownloadState.queued || item.AwaitingConfirmation) continue;
            if (waitingForSite.Contains(item.Id) && SiteBusy(item)) continue;
            StartItem(item);
            slots--;
        }
    }

    /// "Download" on something that has not started yet: starts it now, ahead of the queue and its limit.
    public void StartNow(Guid id)
    {
        var item = Find(id);
        if (item == null) return;
        StopConfirmation(id);       // "Download" in the list answers the open question as well
        if (item.State is DownloadState.paused or DownloadState.failed or DownloadState.cancelled)
        {
            Update(id, i => { i.State = DownloadState.queued; i.ErrorMessage = null; i.LastHttpStatus = null; });
            cookielessVideos.Remove(id);
            formatDecided.Remove(id);
        }
        if (item.State != DownloadState.queued) return;
        StartItem(item);
        RaiseChanged();
    }

    /// Downloads the server turned away with "too many connections" while another one from the same site was running:
    /// they stay in the queue until none is (PumpQueue).
    private readonly HashSet<Guid> waitingForSite = [];

    private bool SiteBusy(DownloadItem item) =>
        Sites.Key(item.Url) is { } site && Items.Any(i => i.Id != item.Id && i.Kind == DownloadKind.file && i.State.IsActive() && Sites.Key(i.Url) == site);

    private void StartItem(DownloadItem item)
    {
        failedBefore.Remove(item.Id);
        waitingForSite.Remove(item.Id);
        if (item.Kind == DownloadKind.video) StartVideo(item); else StartFile(item);
    }

    private void StartFile(DownloadItem item)
    {
        var id = item.Id;
        // Its disk went away under this download when it last ran (the part file could not be flushed at the end): of
        // what was counted then, only what had been flushed before is certain to have arrived there.
        if (unflushed.Remove(id) && flushed.TryGetValue(id, out var onDisk))
        {
            item.ReceivedBytes = onDisk.Received;
            item.Segments = onDisk.Segments.ToList();
        }
        var hasParts = item.SupportsRanges && item.TotalBytes > 0 && item.Segments.Count > 0;
        // The unfinished file is on a disk that is not there right now (an external disk that is unplugged, a network
        // folder that is offline). Starting over would throw away what is on it: say so and leave the parts alone.
        if (hasParts && !File.Exists(item.PartPath) && MissingRoot(item.PartPath) is { } root)
        {
            Update(id, i =>
            {
                i.State = DownloadState.failed;
                i.ErrorMessage = Loc.T("The disk or network folder this download is saved on was not found: {0}. What has been downloaded is kept: connect it and resume.", root);
                i.Speed = 0;
            });
            ScheduleSave();
            MainThread.Post(() => { PumpQueue(); DownloadEnded(); });
            return;
        }
        // A part file of another length than the file is not the one the parts describe (see PartFileMatches).
        var resumable = hasParts && SegmentedDownloader.PartFileMatches(item.PartPath, item.TotalBytes);
        var connections = item.RequestedSegments > 0 ? item.RequestedSegments : Settings.SegmentCount;
        // A server that accepted fewer connections last time gets that many from the start.
        if (Settings.ConnectionLimit(item.Url, DateTime.UtcNow) is { } accepted) connections = Math.Min(connections, accepted);
        var dl = new SegmentedDownloader(new SegmentedDownloader.Configuration
        {
            Url = item.Uri,
            Headers = item.Headers,
            PartPath = item.PartPath,
            SegmentCount = connections,
            ResumeSegments = resumable ? [.. item.Segments] : [],
            ResumeTotal = resumable ? item.TotalBytes : -1,
            ResumeETag = resumable ? item.ETag : null,
            ResumeLastModified = resumable ? item.LastModified : null,
        });
        bool Current() => downloaders.TryGetValue(id, out var d) && ReferenceEquals(d, dl);
        dl.OnProbe = probe => MainThread.Post(() => { if (Current()) HandleProbe(id, probe); });
        dl.OnProgress = (received, segs) => MainThread.Post(() =>
        {
            if (!Current()) return;
            Update(id, i =>
            {
                i.ReceivedBytes = received;
                i.Segments = [.. segs];
                if (i.State == DownloadState.probing) i.State = DownloadState.downloading;
            });
        });
        var url = item.Url;
        dl.OnConnectionLimit = n => MainThread.Post(() => Settings.RememberConnections(url, n, DateTime.UtcNow));
        dl.OnRestart = () => MainThread.Post(() =>
        {
            if (Current()) Update(id, i => { i.Note = Loc.T("the file on the server had changed, downloaded again from the start"); i.History.Clear(); });
        });
        dl.OnFinish = error => MainThread.Post(() => { if (Current()) HandleFinish(id, error); });
        dl.OnFlushed = (received, segs) => MainThread.Post(() =>
        {
            if (!Current()) return;
            flushed[id] = (received, segs.ToList());
            // A running download is saved every few seconds (Tick). One that has just stopped is saved now: only
            // now is all it fetched on the disk, and only now may the list say so.
            if (!shutDown && Find(id) is { } i && !i.State.IsActive()) ScheduleSave();
        });
        dl.OnFlushFailed = () => MainThread.Post(() => { if (Current()) unflushed.Add(id); });
        downloaders[id] = dl;
        // Starting over: nothing of the new part file is on the disk yet. Resuming: what the list says is, unless
        // an earlier run in this session has left a more careful count.
        if (!resumable) flushed[id] = (0L, new List<SegmentInfo>());
        else if (!flushed.ContainsKey(id)) flushed[id] = (item.ReceivedBytes, item.Segments.ToList());
        Update(id, i =>
        {
            i.State = resumable ? DownloadState.downloading : DownloadState.probing;
            i.ErrorMessage = null;
            i.Speed = 0;
            i.Note = hasParts && !resumable ? Loc.T("the unfinished file on the disk was missing or damaged, downloaded again from the start") : null;
            if (!resumable) { i.ReceivedBytes = 0; i.Segments = []; i.History.Clear(); }
        });
        dl.Start();
    }

    private void HandleProbe(Guid id, ProbeResult p)
    {
        // Paused or cancelled just before the answer arrived: the row must not come back to life. A download that
        // fell back to one connection reports again while downloading.
        if (Find(id) is not { State: DownloadState.probing or DownloadState.downloading }) return;
        Update(id, item =>
        {
            ApplyProbe(item, p);
            item.State = DownloadState.downloading;
        });
    }

    /// What the server says about the file: its size and, unless the user named it, its name.
    private static void ApplyProbe(DownloadItem item, ProbeResult p)
    {
        item.Probed = true;
        item.TotalBytes = p.TotalBytes;
        item.SupportsRanges = p.SupportsRanges;
        item.ETag = p.ETag;
        item.LastModified = p.LastModified;
        if (item.NameLocked) return;
        if (!string.IsNullOrEmpty(p.SuggestedFileName))
        {
            item.FileName = FileNames.Sanitize(p.SuggestedFileName);
        }
        else if (p.FinalUrl != null && p.FinalUrl != item.Uri && item.FileName == FileNames.Sanitize(FileNames.FromUrl(item.Uri)))
        {
            var candidate = FileNames.FromUrl(p.FinalUrl);
            if (FileNames.Extension(candidate).Length > 0) item.FileName = FileNames.Sanitize(candidate);
        }
        if (FileNames.Extension(item.FileName).Length == 0 && FileNames.ExtensionForMime(p.ContentType) is { } ext)
            item.FileName += "." + ext;
    }

    private void HandleFinish(Guid id, Exception? error)
    {
        downloaders.Remove(id);
        var item = Find(id);
        if (item == null) return;
        if (error == null)
        {
            try
            {
                var destDir = DestinationDirectory(item);
                Directory.CreateDirectory(destDir);
                var dest = FileNames.UniqueDestination(Path.Combine(destDir, item.FileName));
                File.Move(item.PartPath, dest);
                Shell.MarkAsDownloaded(dest, item.Url, item.Headers.GetValueOrDefault("Referer"));
                flushed.Remove(id);         // the whole file was flushed before it was reported finished
                unflushed.Remove(id);
                ForgetCredentials(item);
                asItself.Remove(id);
                item.FileName = Path.GetFileName(dest);
                item.FinalPath = dest;
                item.State = DownloadState.completed;
                item.CompletedAt = DateTime.UtcNow;
                item.Speed = 0;
                if (item.TotalBytes <= 0) item.TotalBytes = item.ReceivedBytes;
                item.Touch();
                if (Settings.NotifyOnComplete) Ui.NotifyCompleted(item);
                Ui.DetailCompleted(id, Settings.AutoCloseDetail);
            }
            catch (Exception e)
            {
                item.State = DownloadState.failed;
                item.ErrorMessage = e.Message;
                item.Speed = 0;
                item.Touch();
            }
        }
        else if (item.State.IsActive() && error is HttpStatusError e && SegmentedDownloader.IsTooMany(e.Status) && SiteBusy(item))
        {
            // The site's connections are taken by our own other download from it: not a failure, a matter of waiting.
            waitingForSite.Add(id);
            item.State = DownloadState.queued;
            item.Speed = 0;
            item.Touch();
        }
        else if (item.State is not (DownloadState.paused or DownloadState.cancelled) && TryAsItself(item, error))
        {
            StartFile(item);
            return;
        }
        else if (item.State is not (DownloadState.paused or DownloadState.cancelled))
        {
            AsItselfFailed(item);
            item.State = DownloadState.failed;
            item.ErrorMessage = Describe(error);
            item.LastHttpStatus = (error as HttpStatusError)?.Status;
            item.Speed = 0;
            item.Touch();
            if (BrowserMightHelp(error)) OfferHandOff(id);
        }
        ScheduleSave();
        PumpQueue();
        if (item.State is DownloadState.completed or DownloadState.failed) DownloadEnded();
        RaiseChanged();
    }

    /// The app's own name, for the one more try below.
    public static string OwnUserAgent => $"MCDownloadManager/{AppInfo.Version}";
    /// Downloads asked for once more under the app's own name, with the User-Agent they had before.
    private readonly Dictionary<Guid, string?> asItself = [];

    /// Some sites (w3.org) refuse a request that says it is a browser and does not send the rest of what a browser
    /// sends, and serve the same file to a program that says what it is (Victus, round 9). A 403 before anything
    /// arrived is asked once more that way.
    private bool TryAsItself(DownloadItem item, Exception error)
    {
        if (error is not HttpStatusError { Status: 403 } || item.Kind != DownloadKind.file || item.ReceivedBytes > 0) return false;
        var ua = item.Headers.GetValueOrDefault("User-Agent");
        if (asItself.ContainsKey(item.Id) || ua == OwnUserAgent) return false;
        asItself[item.Id] = ua;
        item.Headers["User-Agent"] = OwnUserAgent;
        return true;
    }

    /// That try did not help either: the download keeps the User-Agent it came with (a retry, the browser hand-off).
    private void AsItselfFailed(DownloadItem item)
    {
        if (!asItself.Remove(item.Id, out var ua)) return;
        if (ua == null) item.Headers.Remove("User-Agent"); else item.Headers["User-Agent"] = ua;
    }

    /// Called when a download ended by itself (finished or failed, not paused by the user): if that was
    /// the last one and the user asked for it, the computer goes to sleep or shuts down.
    /// Not when a download in the queue failed (the user would come back to a computer that is off and a file that is
    /// not there), and not while a question waits for an answer: then it waits for that answer (Victus, round 9).
    private void QueueMayHaveEnded()
    {
        if (whenDone == QueueEndAction.None) return;
        // A question that was answered, put off or closed is looked at again here, but is no end of the queue by
        // itself: with nothing downloaded since the choice, "Download Later" or "Cancel" on a file from the browser
        // (or pausing it, or closing "downloaded before") would otherwise start the countdown to shut down.
        if (!endedSince) return;
        if (Items.Any(i => i.State.IsActive() || i.State == DownloadState.queued))
        {
            // Something still runs: what has ended was not the last one, and the end of the queue is the one that is
            // still to come (DownloadEnded says so again). Kept, it would turn a question closed after the user paused
            // the rest into the end of the queue. A file behind its own question does not run: the end waits for it.
            if (Items.Any(i => (i.State.IsActive() || i.State == DownloadState.queued) && !i.AwaitingConfirmation)) endedSince = false;
            return;
        }
        if (QuestionOpen) return;
        var action = whenDone;
        whenDone = QueueEndAction.None;
        var failed = handedOff || Items.Any(i => i.State == DownloadState.failed && !failedBefore.Contains(i.Id));
        Save();
        RaiseChanged();
        if (failed) Ui.QueueEndSkipped(action);
        else Ui.QueueFinished(action);
    }

    /// A download ended by itself (finished or failed): from now on the queue can have ended.
    private void DownloadEnded()
    {
        if (whenDone != QueueEndAction.None) endedSince = true;
        QueueMayHaveEnded();
    }

    /// A download has ended by itself since "When done" was chosen, and nothing was running then (or has been seen
    /// running since): the end of the queue, unless a question is still open.
    private bool endedSince;
    /// Downloads that had already failed when "When done" was chosen.
    private HashSet<Guid> failedBefore = [];
    /// A download was handed to the browser since: it is still coming down there.
    private bool handedOff;

    /// A question about a download is waiting for the user ("download in the browser instead?", the one before a
    /// download from the browser starts, "downloaded before").
    private bool QuestionOpen => handOffAsking || handOffQueue.Count > 0 || confirmations.Count > 0 || duplicateQuestions.Count > 0;

    private static string Describe(Exception e)
    {
        // HttpRequestException usually wraps the socket error that actually says what went wrong.
        var inner = e;
        while (inner.InnerException != null && inner is HttpRequestException or AggregateException) inner = inner.InnerException;
        return inner.Message;
    }

    // ---- Handing a download back to the browser ----

    /// Refusals and odd answers from the server: a browser (its own cookies, one connection, the site's own
    /// flow) may well get the file. Problems on this computer or with the network would stop it as well.
    internal static bool BrowserMightHelp(Exception e) => e switch
    {
        DownloadFailure f => !f.Local,          // includes HttpStatusError
        HttpRequestException h => h.HttpRequestError is HttpRequestError.SecureConnectionError
            or HttpRequestError.InvalidResponse or HttpRequestError.ResponseEnded,
        _ => false,
    };

    /// Sites the extensions must not capture right now: listed by the bridge's /ping.
    public List<string> BypassHosts
    {
        get
        {
            var now = DateTime.UtcNow;
            foreach (var k in browserBypass.Where(p => p.Value <= now).Select(p => p.Key).ToList()) browserBypass.Remove(k);
            return [.. browserBypass.Keys.Order(StringComparer.Ordinal)];
        }
    }

    /// The site a download belongs to: the page it was started from, else its own host.
    public static string? SiteOf(DownloadItem item) => Sites.Key(item.Referer) ?? Sites.Key(item.Host);

    private void OfferHandOff(Guid id)
    {
        if (!handOffQueue.Contains(id)) handOffQueue.Add(id);
        if (!handOffAsking) AskNextHandOff();
    }

    private void AskNextHandOff()
    {
        while (handOffQueue.Count > 0)
        {
            var id = handOffQueue[0];
            handOffQueue.RemoveAt(0);
            if (Find(id) is not { State: DownloadState.failed, Kind: DownloadKind.file } item) continue;
            handOffAsking = true;
            var site = SiteOf(item);
            Ui.AskHandOffAsync(item, site ?? item.Host ?? item.Url).ContinueWith(t => MainThread.Post(() =>
            {
                handOffAsking = false;
                var answer = t.IsCompletedSuccessfully ? t.Result : HandOffAnswer.Close;
                if (answer.Always && site != null) Settings.SetBrowserOnly(site, true);
                // The download may have been retried or removed while the question was open.
                if (Find(id) is { State: DownloadState.failed })
                {
                    if (answer.Decision == HandOffDecision.Browser) HandOffToBrowser(id);
                    else if (answer.Decision == HandOffDecision.Retry) Resume(id);
                }
                AskNextHandOff();
            }));
            return;
        }
        QueueMayHaveEnded();        // the last question has been answered
    }

    /// Opens the download in the browser it came from (the default browser otherwise) and removes it from the
    /// list. For a few minutes the extensions let downloads from that site through, so the browser keeps it.
    public void HandOffToBrowser(Guid id)
    {
        if (Find(id) is not { Kind: DownloadKind.file } item) return;
        if (whenDone != QueueEndAction.None) handedOff = true;
        var until = DateTime.UtcNow.AddMinutes(3);
        foreach (var key in new[] { Sites.Key(item.Host), Sites.Key(item.Referer) })
            if (key != null) browserBypass[key] = until;
        BrowserIntegration.OpenInBrowser(Sites.HandOffTarget(item.Uri, item.Referer, item.LastHttpStatus), item.SourceBrowser);
        Ui.CloseDetail(id);
        Remove(id);
    }

    // ---- Video (yt-dlp) ----

    private static readonly TimeSpan YtDlpCheckInterval = TimeSpan.FromHours(12);
    internal static TimeSpan YtDlpCheckRetry { get; set; } = TimeSpan.FromMinutes(15);      // tests shorten it

    /// No check for 12 hours after the last one (Settings.LastYtDlpCheck); a time ahead of the clock (it was put back)
    /// counts as due.
    /// After one that failed (no network) the next is due sooner, though not for every video: each may wait for GitHub.
    private bool YtDlpCheckDue()
    {
        if (ytDlpCheckFailed is { } at && at.Elapsed < YtDlpCheckRetry) return false;
        var since = DateTime.UtcNow - Settings.LastYtDlpCheck;
        return since < TimeSpan.Zero || since >= YtDlpCheckInterval;
    }
    private bool ytDlpChecking;
    private System.Diagnostics.Stopwatch? ytDlpCheckFailed;
    /// Videos waiting for that check (and the install it may lead to).
    private readonly HashSet<Guid> updateWaiters = [];

    private async void UpdateYtDlpIfNewer()
    {
        var done = false;
        try
        {
            var latest = await ToolInstaller.LatestYtDlpLookup().ConfigureAwait(true);
            done = latest != null;
            if (latest != null
                && VideoDownloader.LocateYtDlp(Settings.YtdlpPath) is { } exe
                && await Task.Run(() => VideoDownloader.Version(exe)).ConfigureAwait(true) is { Length: > 0 } current
                && ToolInstaller.IsNewer(latest, current))
            {
                foreach (var id in updateWaiters) Update(id, i => i.Stage = Loc.T("Updating yt-dlp…"));
                while (ToolInstaller.Shared.Busy) await Task.Delay(500).ConfigureAwait(true);
                done = false;
                done = (await ToolInstaller.YtDlpUpdate().ConfigureAwait(true)).Error == null;      // a failure leaves the copy there was
            }
        }
        catch { }
        finally
        {
            if (done) Settings.LastYtDlpCheck = DateTime.UtcNow;
            ytDlpCheckFailed = done ? null : System.Diagnostics.Stopwatch.StartNew();
            ytDlpChecking = false;
            var waiting = updateWaiters.ToList();
            updateWaiters.Clear();
            foreach (var id in waiting)
                if (Find(id) is { State: DownloadState.downloading } item) StartVideo(item);
        }
    }

    private void StartVideo(DownloadItem item)
    {
        var id = item.Id;
        // Tools a video needs and does not have yet (none comes with the app): asked for once, for all the downloads
        // waiting, and the downloads go on when they are in.
        if (MissingTools(item).Count > 0)
        {
            Update(id, i =>
            {
                i.State = DownloadState.downloading; i.ErrorMessage = null; i.Speed = 0;
                i.Stage = Loc.T("Waiting for the video tools…");
            });
            if (!toolWaiters.Contains(id)) toolWaiters.Add(id);
            if (!toolPrompting)
            {
                toolPrompting = true;
                MainThread.Post(PromptForTools);
            }
            return;
        }
        var exe = VideoDownloader.LocateYtDlp(Settings.YtdlpPath);
        if (exe == null)
        {
            Update(id, i =>
            {
                i.State = DownloadState.failed;
                i.ErrorMessage = Loc.T("yt-dlp not found. Use “Install yt-dlp” in Settings ▸ Video.");
            });
            MainThread.Post(() => { PumpQueue(); DownloadEnded(); });
            return;
        }
        // A newer yt-dlp release is installed before the video starts: an outdated one is the most common reason a
        // video download fails. Checked at most every 12 hours; a check or install that fails never holds the video up.
        if (Settings.AutoUpdateYtDlp && string.IsNullOrWhiteSpace(Settings.YtdlpPath) && ToolInstaller.Manages(exe)
            && YtDlpCheckDue())
        {
            Update(id, i =>
            {
                i.State = DownloadState.downloading; i.ErrorMessage = null; i.Speed = 0;
                i.Stage = Loc.T("Checking for yt-dlp updates…");
            });
            updateWaiters.Add(id);
            if (!ytDlpChecking)
            {
                ytDlpChecking = true;
                MainThread.Post(UpdateYtDlpIfNewer);
            }
            return;
        }
        if (item.FormatArgs == null && Settings.AskVideoQuality && Settings.VideoFormat.Trim().Length == 0 && !formatDecided.Contains(id))
        {
            AskFormat(item, exe);
            return;
        }
        var useCookies = !cookielessVideos.Contains(id);
        // An address that names nothing but a playlist is one, asked or not.
        var playlist = item.Playlist || Links.Playlist(item.Uri) == PlaylistKind.Only;
        Update(id, i =>
        {
            i.State = DownloadState.downloading; i.ErrorMessage = null; i.ReceivedBytes = 0; i.Speed = 0; i.TotalBytes = -1;
            i.Stage = Loc.T("Fetching video information…");
            i.Playlist = playlist;
            i.Note = null;
            i.WorkingPath = null;
            if (useCookies) i.Log = toolNotes.GetValueOrDefault(id, "");     // keep the failed attempt's output visible above the retry

        });
        var outDir = DestinationDirectory(item);
        try { Directory.CreateDirectory(outDir); } catch { }
        var options = new VideoOptions
        {
            QualityTag = item.QualityTag,
            Playlist = playlist,
            SubtitleLanguages = item.Subtitles ?? Settings.VideoSubtitles ? Settings.SubtitleLanguages : null,
            LimitKb = Settings.SpeedLimitEnabled ? Settings.SpeedLimitKb : 0,
        };
        Process? started = null;
        bool Current() => started != null && videoProcesses.TryGetValue(id, out var p) && ReferenceEquals(p, started);
        videoPhase[id] = (0, 0, -1);
        playlistPosition.Remove(id);
        string Staged(string stage) => playlistPosition.TryGetValue(id, out var at) ? $"{at.Index}/{at.Count} · {stage}" : stage;
        started = VideoDownloader.Run(exe, item.Uri, outDir, item.FormatArgs ?? Settings.YtdlpFormatArguments, item.Headers, item.CookieFile, useCookies,
            onProgress: p => MainThread.Post(() =>
            {
                if (!Current()) return;
                var ph = videoPhase.GetValueOrDefault(id, (0, 0, -1));
                if (p.Downloaded < ph.LastDownloaded) ph.Base += ph.LastDownloaded;     // a new file started
                ph.LastDownloaded = p.Downloaded;
                videoPhase[id] = ph;
                var received = ph.Base + p.Downloaded;
                Update(id, i =>
                {
                    i.ReceivedBytes = received;
                    var phaseTotal = p.Total > 0 ? ph.Base + p.Total : -1;
                    i.TotalBytes = Math.Max(ph.ApproxTotal, Math.Max(phaseTotal, received));
                    i.Speed = p.Speed;
                });
            }),
            onLine: line => MainThread.Post(() =>
            {
                if (!Current()) return;
                Update(id, i =>
                {
                    var log = i.Log + line + "\n";
                    i.Log = log.Length > 6000 ? log[^6000..] : log;
                    if (VideoDownloader.PlaylistPosition(line) is { } at)
                    {
                        // The next video of the list: its sizes start from nothing again.
                        playlistPosition[id] = at;
                        videoPhase[id] = (0, 0, -1);
                        i.ReceivedBytes = 0; i.TotalBytes = -1; i.Speed = 0;
                        i.Stage = Staged(Loc.T("Fetching video information…"));
                    }
                    if (VideoDownloader.Stage(line) is { } st) i.Stage = Staged(st);
                    if (line.StartsWith("MCFMT|", StringComparison.Ordinal))
                    {
                        var parts = line.Split('|');
                        if (parts.Length > 5 && VideoDownloader.ParseNumber(parts[5]) is > 0 and var n)
                        {
                            var ph = videoPhase.GetValueOrDefault(id, (0, 0, -1));
                            ph.ApproxTotal = (long)n;
                            videoPhase[id] = ph;
                            if (i.TotalBytes < (long)n) i.TotalBytes = (long)n;
                        }
                    }
                    var d = line.IndexOf("Destination: ", StringComparison.Ordinal);
                    if (d >= 0)
                    {
                        // Show the final title; strip yt-dlp's intermediate ".f137" format suffix.
                        var path = line[(d + "Destination: ".Length)..].Trim();
                        var name = Path.GetFileName(path);
                        if (name.Length > 0)
                        {
                            i.WorkingPath = Path.Combine(Path.GetDirectoryName(path) ?? "", VideoDownloader.StripFormatSuffix(name));
                            // A playlist keeps the list's name in the row; its folder says so as soon as it exists.
                            if (!playlist) i.FileName = VideoDownloader.StripFormatSuffix(name);
                            else if (Path.GetFileName(Path.GetDirectoryName(path)) is { Length: > 0 } folder && Path.IsPathFullyQualified(path)) i.FileName = folder;
                        }
                    }
                    if (!playlist && line.StartsWith("[Merger] Merging formats into \"", StringComparison.Ordinal))
                    {
                        int q1 = line.IndexOf('"'), q2 = line.LastIndexOf('"');
                        if (q1 >= 0 && q2 > q1) i.FileName = Path.GetFileName(line[(q1 + 1)..q2]);
                    }
                });
            }),
            onFinish: result => MainThread.Post(() => { if (Current() || started == null) HandleVideoFinish(id, result); }),
            options);
        if (started != null) videoProcesses[id] = started;
    }

    /// Lists the formats the video offers and asks which one to download. The download itself starts
    /// (through StartVideo again) once the question is answered.
    private void AskFormat(DownloadItem item, string exe)
    {
        var id = item.Id;
        if (formatQuestions.ContainsKey(id)) return;
        var cts = new CancellationTokenSource();
        formatQuestions[id] = cts;
        Update(id, i =>
        {
            i.State = DownloadState.downloading; i.ErrorMessage = null; i.Speed = 0;
            i.Stage = Loc.T("Fetching quality options…");
        });
        var useCookies = !cookielessVideos.Contains(id);
        var url = item.Uri;
        var headers = new Dictionary<string, string>(item.Headers, StringComparer.OrdinalIgnoreCase);
        var cookieFile = item.CookieFile;
        var container = Settings.VideoContainer;

        // The question is still this download's own: not paused, cancelled, removed or restarted meanwhile.
        bool Current() => formatQuestions.TryGetValue(id, out var c) && ReferenceEquals(c, cts) && Find(id) is { State: DownloadState.downloading };
        void Close() { if (formatQuestions.TryGetValue(id, out var c) && ReferenceEquals(c, cts)) formatQuestions.Remove(id); }

        Task.Run(async () =>
        {
            var (info, error) = await VideoFormats.ProbeAsync(exe, url, headers, cookieFile, useCookies, container, cts.Token).ConfigureAwait(false);
            MainThread.Post(() =>
            {
                if (!Current()) { Close(); return; }
                var current = Find(id)!;
                if (info == null)
                {
                    Close();
                    if (useCookies && VideoDownloader.IsYouTube(url) && VideoDownloader.IsSignedInClientFailure(error ?? "")
                        && VideoDownloader.HasCookies(cookieFile, url.Host))
                    {
                        cookielessVideos.Add(id);
                        Update(id, i => i.Log += Loc.T("→ YouTube rejected the signed-in request; retrying without cookies…") + "\n");
                        AskFormat(current, exe);
                        return;
                    }
                    // Could not list the formats: download with the defaults; if the page really is broken, that run says why.
                    formatDecided.Add(id);
                    StartVideo(current);
                    if (!string.IsNullOrEmpty(error)) Update(id, i => i.Log = error + "\n" + i.Log);
                    return;
                }
                if (info.Choices.Count == 0)
                {
                    Close();
                    formatDecided.Add(id);
                    StartVideo(current);
                    return;
                }
                Update(id, i =>
                {
                    var title = info.Playlist is { Only: true, Title.Length: > 0 } list ? list.Title : info.Title;
                    if (title.Length > 0) i.FileName = FileNames.LikeYtDlp(title);
                    i.Stage = Loc.T("Waiting for the quality choice…");
                });
                Ui.AskVideoFormatAsync(current, info).ContinueWith(t => MainThread.Post(() =>
                {
                    var mine = Current();
                    Close();
                    if (!mine) return;
                    var answer = t.IsCompletedSuccessfully ? t.Result : VideoFormatAnswer.Default;
                    if (answer == null) { Cancel(id); return; }
                    Update(id, i =>
                    {
                        i.Playlist = answer.Playlist;
                        if (answer.Subtitles != null) i.Subtitles = answer.Subtitles;
                        if (!string.IsNullOrWhiteSpace(answer.Directory))
                        {
                            i.Directory = answer.Directory;
                            i.ExactDirectory = true;
                        }
                    });
                    if (answer.MaxHeight != VideoFormatAnswer.UseDefault)
                    {
                        if (answer.Remember)
                        {
                            Settings.VideoMaxHeight = answer.Nominal;
                            Settings.AskVideoQuality = false;
                        }
                        Update(id, i =>
                        {
                            if (answer.Playlist)
                            {
                                // Format ids change from video to video: the list gets the picked height as a general cap.
                                var cap = answer.MaxHeight > 0 ? Math.Max(answer.MaxHeight, answer.Nominal) : answer.MaxHeight;
                                i.FormatArgs = AppSettings.BuildFormatArguments("", Settings.VideoContainer, cap);
                                i.QualityTag = null;
                            }
                            else
                            {
                                i.FormatArgs = AppSettings.BuildFormatArguments("", Settings.VideoContainer, answer.MaxHeight, answer.Selector);
                                i.QualityTag = answer.MaxHeight > 0 ? answer.Nominal + "p" : null;
                            }
                        });
                    }
                    ScheduleSave();
                    formatDecided.Add(id);
                    if (Find(id) is { } again) StartVideo(again);
                }));
            });
        });
    }

    private void StopFormatQuestion(Guid id)
    {
        if (formatQuestions.Remove(id, out var cts)) try { cts.Cancel(); } catch { }
    }

    private void HandleVideoFinish(Guid id, VideoResult result)
    {
        videoProcesses.Remove(id);
        videoPhase.Remove(id);
        var position = playlistPosition.GetValueOrDefault(id);
        playlistPosition.Remove(id);
        var item = Find(id);
        if (item == null || item.State != DownloadState.downloading) return;    // paused or cancelled by the user
        var error = result.Error;
        var files = result.Files.Where(File.Exists).ToList();
        // yt-dlp can end with an error and still have done its job: a playlist with one video that is no
        // longer there, a subtitle the site would not give. What was saved counts.
        if (error == null || files.Count > 0)
        {
            item.State = DownloadState.completed;
            item.CompletedAt = DateTime.UtcNow;
            item.Speed = 0;
            item.Stage = "";
            item.WorkingPath = null;
            ForgetCredentials(item);
            if (error != null) item.Log += "→ " + error.Message + "\n";
            foreach (var f in files) Shell.MarkAsDownloaded(f, item.Url, null);
            if (item.Playlist && files.Count > 0)
            {
                // The row stands for the folder the videos went into.
                var folder = Path.GetDirectoryName(files[^1])!;
                item.FinalPath = folder;
                item.FileName = Path.GetFileName(folder);
                long size = 0;
                foreach (var f in files) try { size += new FileInfo(f).Length; } catch { }
                item.TotalBytes = item.ReceivedBytes = size;
                if (position.Count > files.Count) item.Note = Loc.T("{0} of {1} videos saved", files.Count, position.Count);
            }
            else if (files.Count > 0)
            {
                var path = files[^1];
                item.FinalPath = path;
                item.FileName = Path.GetFileName(path);
                try
                {
                    var size = new FileInfo(path).Length;
                    item.TotalBytes = size;
                    item.ReceivedBytes = size;
                }
                catch { }
            }
            else if (item.TotalBytes > 0)
            {
                item.ReceivedBytes = item.TotalBytes;
            }
            item.Touch();
            if (Settings.NotifyOnComplete) Ui.NotifyCompleted(item);
            Ui.DetailCompleted(id, Settings.AutoCloseDetail);
        }
        else
        {
            if (!cookielessVideos.Contains(id) && VideoDownloader.IsYouTube(item.Uri)
                && VideoDownloader.IsSignedInClientFailure(error.Message)
                && VideoDownloader.HasCookies(item.CookieFile, item.Host))
            {
                cookielessVideos.Add(id);
                item.Log += Loc.T("→ YouTube rejected the signed-in request; retrying without cookies…") + "\n";
                item.Touch();
                StartVideo(item);
                return;
            }
            item.State = DownloadState.failed;
            item.ErrorMessage = error.Message;
            item.Speed = 0;
            item.Touch();
        }
        ScheduleSave();
        PumpQueue();
        DownloadEnded();
        RaiseChanged();
    }

    /// yt-dlp and ffmpeg for every video, deno for YouTube (yt-dlp needs it to unlock the streams) unless the user said no.
    private List<string> MissingTools(DownloadItem item)
    {
        var tools = new List<string>();
        if (VideoDownloader.LocateYtDlp(Settings.YtdlpPath) == null) tools.Add("yt-dlp");
        if (VideoDownloader.LocateFfmpeg() == null) tools.Add("ffmpeg");
        if (VideoDownloader.IsYouTube(item.Uri) && VideoDownloader.LocateDeno() == null
            && !Settings.DenoPromptSuppressed && !denoDeclinedThisLaunch)
            tools.Add("deno");
        if (toolsAsked.TryGetValue(item.Id, out var asked)) tools.RemoveAll(asked.Contains);
        return tools;
    }

    private bool IsPresent(string tool) => tool switch
    {
        "yt-dlp" => VideoDownloader.LocateYtDlp(Settings.YtdlpPath) != null,
        "ffmpeg" => VideoDownloader.LocateFfmpeg() != null,
        _ => VideoDownloader.LocateDeno() != null,
    };

    /// Asks once whether to download the tools the waiting videos need, installs them one after another, then starts
    /// the waiting downloads.
    private async void PromptForTools()
    {
        string[] order = ["yt-dlp", "ffmpeg", "deno"];
        var tools = toolWaiters.Select(Find).OfType<DownloadItem>().SelectMany(MissingTools).Distinct()
            .OrderBy(t => Array.IndexOf(order, t)).ToList();
        try
        {
            if (tools.Count == 0) { ResumeToolWaiters(tools); return; }
            var (install, dontAsk) = await Ui.AskInstallToolsAsync(tools);
            if (dontAsk && tools is ["deno"]) Settings.DenoPromptSuppressed = true;
            if (!install)
            {
                // Only the deno-only question counts as "no deno for this launch". "Not Now" on the question that also
                // offers yt-dlp/ffmpeg says nothing about deno, and the next video's question (which comes again) has
                // to offer it again, or a YouTube video goes ahead without it (Victus, round 8).
                if (tools is ["deno"]) denoDeclinedThisLaunch = true;
                ResumeToolWaiters(tools);
                return;
            }
            foreach (var tool in tools)
            {
                foreach (var id in toolWaiters) Update(id, i => i.Stage = Loc.T("Installing {0}…", tool));
                // An install started from Settings ▸ Video is waited for, not counted as a failure.
                while (ToolInstaller.Shared.Busy) await Task.Delay(500);
                // That install (or one before it in this loop) may have brought this tool in: don't download it twice
                // (Victus, round 8: ffmpeg from Settings, then the same ~86 MB again for the video waiting on it).
                if (IsPresent(tool)) continue;
                var (_, error) = tool switch
                {
                    "yt-dlp" => await ToolInstaller.Shared.InstallOrUpdateYtDlpAsync(),
                    "ffmpeg" => await ToolInstaller.Shared.InstallFfmpegAsync(),
                    _ => await ToolInstaller.Shared.InstallDenoAsync(),
                };
                if (error == null) continue;
                // Don't loop on a failing install (the videos are not asked again); Settings ▸ Video can retry.
                if (tool == "deno") denoDeclinedThisLaunch = true;
                var line = Loc.T("{0} could not be installed: {1}", tool, error.Message) + "\n";
                foreach (var id in toolWaiters) toolNotes[id] = toolNotes.GetValueOrDefault(id, "") + line;
            }
        }
        catch
        {
            denoDeclinedThisLaunch = true;
        }
        ResumeToolWaiters(tools);
    }

    /// `asked`: what the question offered. It counts as answered for the waiting videos and for those queued behind
    /// them (added before the answer), so none of them asks the same again.
    private void ResumeToolWaiters(List<string> asked)
    {
        toolPrompting = false;
        var waiting = toolWaiters.ToList();
        toolWaiters.Clear();
        foreach (var item in Items.Where(i => i.Kind == DownloadKind.video && (i.State == DownloadState.queued || waiting.Contains(i.Id))))
        {
            if (!toolsAsked.TryGetValue(item.Id, out var set)) toolsAsked[item.Id] = set = [];
            set.UnionWith(asked);
        }
        foreach (var id in waiting)
        {
            var item = Find(id);
            if (item is { State: DownloadState.downloading }) StartVideo(item);
        }
    }

    // ---- User actions ----

    public void Pause(Guid id)
    {
        var item = Find(id);
        if (item == null || !(item.State.IsActive() || item.State == DownloadState.queued)) return;
        Update(id, i => { i.State = DownloadState.paused; i.Speed = 0; });
        if (downloaders.TryGetValue(id, out var dl)) dl.Stop();
        if (videoProcesses.Remove(id, out var p)) VideoDownloader.Kill(p);
        toolWaiters.Remove(id);
        updateWaiters.Remove(id);
        StopFormatQuestion(id);
        StopConfirmation(id);
        ScheduleSave();
        PumpQueue();
        RaiseChanged();
    }

    public void Resume(Guid id)
    {
        var item = Find(id);
        if (item == null || item.State is not (DownloadState.paused or DownloadState.failed or DownloadState.cancelled)) return;
        Update(id, i => { i.State = DownloadState.queued; i.ErrorMessage = null; i.LastHttpStatus = null; });
        cookielessVideos.Remove(id);
        formatDecided.Remove(id);       // a video without a stored choice is asked about again
        toolsAsked.Remove(id);          // and about the tools it still lacks
        toolNotes.Remove(id);
        PumpQueue();
        RaiseChanged();
    }

    public void Cancel(Guid id)
    {
        var item = Find(id);
        if (item == null || item.State == DownloadState.completed) return;
        if (downloaders.Remove(id, out var dl)) dl.Stop(discard: true);
        flushed.Remove(id);
        unflushed.Remove(id);
        if (videoProcesses.Remove(id, out var p)) VideoDownloader.Kill(p);
        toolWaiters.Remove(id);
        updateWaiters.Remove(id);
        StopFormatQuestion(id);
        StopConfirmation(id);
        TryDelete(item.PartPath);
        DeleteVideoPartials(item, p);
        Update(id, i =>
        {
            i.State = DownloadState.cancelled; i.Speed = 0; i.ReceivedBytes = 0; i.Segments = [];
            i.FormatArgs = null; i.QualityTag = null; i.Stage = "";
        });
        ScheduleSave();
        PumpQueue();
        RaiseChanged();
    }

    public void Remove(Guid id, bool deleteFile = false)
    {
        var item = Find(id);
        if (item == null) return;
        // Always goes to the Recycle Bin so the user can recover the file. If it could not be moved
        // (open in a player, the user declined a permanent delete), the row stays so that is visible.
        // Two rows can stand for the same playlist folder (the list downloaded twice): it goes with the last of them.
        if (deleteFile && FileNames.Exists(item.FinalPath) && !Items.Any(o => !ReferenceEquals(o, item) && o.FinalPath == item.FinalPath))
        {
            Shell.MoveToRecycleBin(item.FinalPath!);
            if (FileNames.Exists(item.FinalPath)) return;
        }
        if (downloaders.Remove(id, out var dl)) dl.Stop(discard: true);
        flushed.Remove(id);
        unflushed.Remove(id);
        if (videoProcesses.Remove(id, out var p)) VideoDownloader.Kill(p);
        toolWaiters.Remove(id);
        updateWaiters.Remove(id);
        toolsAsked.Remove(id);
        toolNotes.Remove(id);
        asItself.Remove(id);
        StopFormatQuestion(id);
        StopConfirmation(id);
        playlistPosition.Remove(id);
        formatDecided.Remove(id);
        TryDelete(item.PartPath);
        DeleteVideoPartials(item, p);
        if (item.CookieFile != null) TryDelete(item.CookieFile);
        Items.Remove(item);
        samples.Remove(id);
        cookielessVideos.Remove(id);
        ScheduleSave();
        PumpQueue();
        RaiseChanged();
    }

    public void PauseAll()
    {
        foreach (var i in Items.Where(i => i.State.IsActive() || i.State == DownloadState.queued).ToList()) Pause(i.Id);
    }

    public void ResumeAll()
    {
        foreach (var i in Items.Where(i => i.State is DownloadState.paused or DownloadState.failed).ToList()) Resume(i.Id);
        PumpQueue();    // also starts downloads added while "Start new downloads immediately" is off
        RaiseChanged();
    }

    public void ClearFinished()
    {
        foreach (var i in Items.Where(i => i.State is DownloadState.completed or DownloadState.cancelled).ToList()) Remove(i.Id);
    }

    public void Reveal(DownloadItem item)
    {
        if (FileNames.Exists(item.FinalPath)) Shell.RevealFile(item.FinalPath!);
        else Shell.OpenFolder(Directory.Exists(DestinationDirectory(item)) ? DestinationDirectory(item) : item.Directory);
    }

    public void Open(DownloadItem item)
    {
        if (File.Exists(item.FinalPath)) Shell.OpenFile(item.FinalPath);
        else if (Directory.Exists(item.FinalPath)) Shell.OpenFolder(item.FinalPath);       // a playlist
    }

    /// Creates the download folder up front so the first download does not fail on a missing folder.
    public void PrepareDownloadFolder()
    {
        try { Directory.CreateDirectory(Settings.DownloadDirectory); } catch { }
    }

    public void Shutdown()
    {
        timer.Dispose();
        Settings.PropertyChanged -= OnSettingsChanged;
        shutDown = true;
        PauseAll();
        FlushStoppedAndSave();
    }

    /// What the list is about to say of the downloads that were running has to be on the disk first. Their own last
    /// flush reports come after this, or never when the app is closing, so their part files are flushed here; the
    /// list then says what was last counted. Where the flush fails, now or when the download stopped (the disk is
    /// gone), the last report stands.
    private void FlushStoppedAndSave()
    {
        foreach (var id in flushed.Keys.ToList())
        {
            var item = Find(id);
            var resumable = item != null && item.Kind == DownloadKind.file && item.State != DownloadState.completed && item.Segments.Count > 0;
            if (!resumable || (!unflushed.Contains(id) && SegmentedDownloader.TryFlushToDisk(item!.PartPath))) flushed.Remove(id);
        }
        Save();
    }

    /// Paused for Windows ending the session, and started again if it does not end after all.
    private readonly List<Guid> suspended = [];

    /// Windows asks whether the session may end: the list is saved with the downloads paused, as when the app closes,
    /// but the app goes on. Another app may still stop the shutdown (ResumeAfterSessionEnd).
    public void SuspendForSessionEnd()
    {
        // A file still waiting for "download this?" is not running, and is left with its question: paused here and
        // resumed after a shutdown that was called off, it would start without ever having been answered.
        foreach (var item in Items.Where(i => (i.State.IsActive() || i.State == DownloadState.queued) && !i.AwaitingConfirmation).ToList())
        {
            if (!suspended.Contains(item.Id)) suspended.Add(item.Id);
            Pause(item.Id);
        }
        FlushStoppedAndSave();
    }

    /// The session did not end: what was paused for it goes on (what was removed or started again meanwhile is left be).
    public void ResumeAfterSessionEnd()
    {
        var ids = suspended.ToList();
        suspended.Clear();
        foreach (var id in ids)
            if (Find(id) is { State: DownloadState.paused }) Resume(id);
        PumpQueue();
        RaiseChanged();
    }

    // ---- Speed measurement ----

    private void Tick()
    {
        var now = Environment.TickCount64;
        var activeIds = new HashSet<Guid>();
        foreach (var item in Items)
        {
            if (item.State != DownloadState.downloading || item.Kind == DownloadKind.video) continue;
            activeIds.Add(item.Id);
            if (samples.TryGetValue(item.Id, out var s) && now > s.Ticks)
            {
                var inst = Math.Max(0, (item.ReceivedBytes - s.Bytes) / ((now - s.Ticks) / 1000.0));
                item.Speed = item.Speed == 0 ? inst : item.Speed * 0.6 + inst * 0.4;
                item.Touch();
                dirty = true;
            }
            samples[item.Id] = (item.ReceivedBytes, now);
        }
        foreach (var gone in samples.Keys.Where(k => !activeIds.Contains(k)).ToList()) samples.Remove(gone);
        tickCount++;
        // One sample a second for the speed graph (videos included: yt-dlp reports their speed).
        if (tickCount % 2 == 0)
            foreach (var item in Items)
                if (item.State == DownloadState.downloading)
                {
                    item.History.Add(item.Speed, item.TotalBytes > 0 ? item.Progress : -1);
                    item.Touch();
                    dirty = true;
                }
        if (activeIds.Count > 0 && tickCount % 10 == 0) Save();     // segment state goes to disk every 5 s
        if (listUnread && tickCount % 4 == 0) AdoptUnreadList();     // asked for again every 2 s until it can be read
        if (dirty) RaiseChanged();
    }

    // ---- Persistence ----

    private static readonly JsonSerializerOptions json = new() { WriteIndented = false };

    /// The list as it was before the last save: what Load falls back on when the list itself is missing or damaged.
    private string BackupPath => storePath + ".bak";

    /// The list file is there but could not be opened when the app started (another program held it). Nothing is
    /// written over it until it has been read after all (AdoptUnreadList); its downloads join the list then.
    private bool listUnread;
    private long unreadSince;
    /// Shutdown has run: it saves the list itself, and the flush reports that arrive after it ask for no save of
    /// their own.
    private bool shutDown;
    /// Sign-in data was taken off a row (ForgetCredentials): the backup of the list still has it.
    private bool scrubBackup;

    private enum ListFile { Missing, Read, Unreadable, Damaged }

    private void Load()
    {
        if (TryLoad(attempts: 10, giveUp: false)) return;
        listUnread = true;
        unreadSince = Environment.TickCount64;
    }

    /// True once the list on the disk has been dealt with and may be written over.
    private bool AdoptUnreadList()
    {
        if (!listUnread) return true;
        // Not for ever: a list that stays closed to the app would keep it from saving anything at all.
        if (!TryLoad(attempts: 1, giveUp: Environment.TickCount64 - unreadSince >= 60_000)) return false;
        listUnread = false;
        dirty = true;
        return true;
    }

    /// Brings in the list from the disk, or the backup of it when the list is missing or damaged. False: the list is
    /// there and could not be opened, and has to be asked for again (`giveUp`: no longer; it is set aside instead).
    private bool TryLoad(int attempts, bool giveUp)
    {
        var state = ReadList(storePath, attempts, out var list);
        if (state == ListFile.Unreadable && !(giveUp && SetAside())) return false;
        // A list that is not one (blanked or cut short by a power failure, a failing disk) is kept under another
        // name: the next save does not write over it, and somebody can still look at it.
        if (state == ListFile.Damaged) SetAside();
        var asItStood = state == ListFile.Read;
        if (!asItStood && ReadList(BackupPath, attempts, out var backup) == ListFile.Read) list = backup;
        foreach (var item in list)
        {
            try
            {
                if (item != null && Find(item.Id) == null && Restore(item)) Items.Add(item);
            }
            catch { asItStood = false; }
        }
        // Part files without a row are deleted only when the list was read as it stood. After any doubt (no list,
        // a backup's list, a row that could not be read, a list set aside not long ago) such a part file may well
        // belong to a download that is merely missing from the list, and deleting it is what cannot be undone.
        if (asItStood && !SetAsideLately()) CleanupOrphanParts();
        // Brought back from the backup: written out at once, not at the first change. Until then the backup would be
        // the only copy, and the next save would make the list it replaces (none) the backup (Victus, round 9).
        if (scrubBackup || (!asItStood && Items.Count > 0)) ScheduleSave();
        return true;
    }

    /// Reads one list file. Unreadable: it is there and could not be opened (asked `attempts` times, a tenth of a
    /// second apart: virus scanners and backup programs hold a file for a moment). Damaged: it was read and is not
    /// a list.
    private static ListFile ReadList(string path, int attempts, out List<DownloadItem> list)
    {
        list = [];
        var text = "";
        for (int attempt = 1; ; attempt++)
        {
            try
            {
                if (!File.Exists(path)) return ListFile.Missing;
                text = File.ReadAllText(path);
                break;
            }
            catch (Exception e) when (e is FileNotFoundException or DirectoryNotFoundException)
            {
                return ListFile.Missing;
            }
            catch
            {
                if (attempt >= attempts) return ListFile.Unreadable;
                Thread.Sleep(100);
            }
        }
        try
        {
            if (JsonSerializer.Deserialize<List<DownloadItem>>(text, json) is not { } read) return ListFile.Damaged;
            list = read;
            return ListFile.Read;
        }
        catch
        {
            return ListFile.Damaged;
        }
    }

    /// A row as it comes from the file: nothing runs yet. False for one that cannot be used.
    private bool Restore(DownloadItem item)
    {
        if (item.State.IsActive() || item.State == DownloadState.queued) item.State = DownloadState.paused;
        item.Headers = new Dictionary<string, string>(item.Headers ?? [], StringComparer.OrdinalIgnoreCase);
        item.Segments ??= [];
        if (Links.ParseHttp(item.Url) == null) return false;
        if (item.State == DownloadState.completed) ForgetCredentials(item);     // lists written by earlier versions kept them
        return true;
    }

    /// Moves the list file out of the way, under a name that says when ("downloads.json.unread-20261203-031500").
    /// False when it could be neither moved nor copied.
    private bool SetAside()
    {
        var aside = storePath + ".unread-" + DateTime.Now.ToString(AsideStamp, System.Globalization.CultureInfo.InvariantCulture);
        try { File.Move(storePath, aside, true); return true; }
        catch { }
        try { File.Copy(storePath, aside, true); return true; }
        catch { return false; }
    }

    private const string AsideStamp = "yyyyMMdd-HHmmss";

    /// A list was set aside within the last 30 days: rows may be missing from the list that took its place, and their
    /// part files are what a repaired list would go on from. Lists set aside before that are deleted: they may hold
    /// the cookies of downloads that were never finished, and after a month nobody is going to repair from them.
    private bool SetAsideLately()
    {
        try
        {
            var dir = Path.GetDirectoryName(storePath);
            if (string.IsNullOrEmpty(dir) || !Directory.Exists(dir)) return false;
            var since = DateTime.Now.AddDays(-30);
            var lately = false;
            foreach (var f in Directory.EnumerateFiles(dir, Path.GetFileName(storePath) + ".unread-*").ToList())
            {
                if (f.Length < AsideStamp.Length || !DateTime.TryParseExact(f[^AsideStamp.Length..], AsideStamp,
                        System.Globalization.CultureInfo.InvariantCulture, System.Globalization.DateTimeStyles.None, out var at)) continue;
                if (at > since) lately = true;
                else TryDelete(f);
            }
            return lately;
        }
        catch { return true; }
    }

    /// A finished download does not need its sign-in again (a new request for the same file brings its own): the
    /// cookies the browser sent for it stay neither in downloads.json nor in the cookies folder.
    private void ForgetCredentials(DownloadItem item)
    {
        var names = item.Headers.Keys.Where(SegmentedDownloader.IsCredentialHeader).ToList();
        if (names.Count == 0 && item.CookieFile == null) return;
        scrubBackup = true;
        foreach (var name in names) item.Headers.Remove(name);
        if (item.CookieFile is not { } file) return;
        item.CookieFile = null;
        // Only a file the app wrote itself (WriteCookieFile): the path comes from the list file.
        try
        {
            if (string.Equals(Path.GetDirectoryName(Path.GetFullPath(file)), Path.GetFullPath(AppPaths.CookiesDir), StringComparison.OrdinalIgnoreCase))
                TryDelete(file);
        }
        catch { }
    }

    /// Tests stand in for a disk that is not there.
    internal static Func<string, bool> RootExists { get; set; } = Directory.Exists;

    /// The drive or network share `path` is on, when that cannot be reached right now; null when it can (or when
    /// there is no telling).
    internal static string? MissingRoot(string path)
    {
        try
        {
            var root = Path.GetPathRoot(Path.GetFullPath(path));
            return string.IsNullOrEmpty(root) || RootExists(root) ? null : root;
        }
        catch { return null; }
    }

    /// Deletes `.dm-<id>.part` files left behind by downloads that are no longer in the list.
    private void CleanupOrphanParts()
    {
        try
        {
            var dir = Settings.DownloadDirectory;
            if (!Directory.Exists(dir)) return;
            var known = new HashSet<string>(Items.Select(i => Path.GetFileName(i.PartPath)), StringComparer.OrdinalIgnoreCase);
            foreach (var f in Directory.EnumerateFiles(dir, ".dm-*.part"))
                if (!known.Contains(Path.GetFileName(f))) TryDelete(f);
        }
        catch { }
    }

    /// Internal for the tests, which look at the file right after.
    internal void Save()
    {
        if (!AdoptUnreadList()) return;
        try
        {
            WriteList();
            // The cookies of a download that has just finished are gone from the list, but the backup is the list
            // from before: written once more, the list without them is the backup too.
            if (scrubBackup)
            {
                scrubBackup = false;
                WriteList();
            }
        }
        catch { }
    }

    private void WriteList()
    {
        Directory.CreateDirectory(Path.GetDirectoryName(storePath)!);
        var tmp = storePath + ".tmp";
        // Written out and forced onto the disk before it takes the list's place: a rename can survive a power
        // failure that the content did not, and the list would come back as a file of zeros.
        using (var stream = new FileStream(tmp, FileMode.Create, FileAccess.Write, FileShare.None))
        {
            stream.Write(Serialize());
            stream.Flush(flushToDisk: true);
        }
        if (!File.Exists(storePath))
        {
            File.Move(tmp, storePath);
            return;
        }
        try
        {
            // One step for the file system; the list it replaces stays as the backup.
            File.Replace(tmp, storePath, BackupPath, ignoreMetadataErrors: true);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or PlatformNotSupportedException)
        {
            File.Move(tmp, storePath, true);        // a file system that cannot swap with a backup: without one
        }
    }

    /// The list as it goes to the disk: of a download that has run, only what has been flushed (see `flushed`).
    /// The rows themselves are not touched: they go on showing what has arrived.
    private byte[] Serialize()
    {
        var items = Items.ToList();
        var list = JsonSerializer.SerializeToNode(items, json)!.AsArray();
        for (int n = 0; n < items.Count; n++)
        {
            if (!flushed.TryGetValue(items[n].Id, out var onDisk) || list[n] is not JsonObject row) continue;
            row[nameof(DownloadItem.ReceivedBytes)] = onDisk.Received;
            row[nameof(DownloadItem.Segments)] = JsonSerializer.SerializeToNode(onDisk.Segments, json);
        }
        return Encoding.UTF8.GetBytes(list.ToJsonString(json));
    }

    private void ScheduleSave()
    {
        if (saveScheduled) return;
        saveScheduled = true;
        Task.Delay(500).ContinueWith(_ => MainThread.Post(() => { saveScheduled = false; Save(); }));
    }

    private static string? WriteCookieFile(List<BrowserCookie> cookies, Guid id)
    {
        var sb = new StringBuilder("# Netscape HTTP Cookie File\n");
        foreach (var c in cookies)
        {
            if (string.IsNullOrEmpty(c.Name) || string.IsNullOrEmpty(c.Domain)) continue;
            var value = c.Value ?? "";
            if (c.Name.IndexOfAny(['\t', '\n', '\r']) >= 0 || value.IndexOfAny(['\t', '\n', '\r']) >= 0
                || c.Domain.IndexOfAny(['\t', '\n', '\r']) >= 0) continue;
            var path = string.IsNullOrEmpty(c.Path) ? "/" : c.Path;
            var flag = c.Domain.StartsWith('.') ? "TRUE" : "FALSE";
            sb.Append(string.Join('\t', c.Domain, flag, path, c.Secure ? "TRUE" : "FALSE", ((long)c.ExpirationDate).ToString(System.Globalization.CultureInfo.InvariantCulture), c.Name, value)).Append('\n');
        }
        try
        {
            Directory.CreateDirectory(AppPaths.CookiesDir);
            var file = Path.Combine(AppPaths.CookiesDir, id + ".txt");
            File.WriteAllText(file, sb.ToString(), new UTF8Encoding(false));
            return file;
        }
        catch
        {
            return null;
        }
    }

    private static void TryDelete(string path)
    {
        try { if (File.Exists(path)) File.Delete(path); } catch { }
    }

    /// A cancelled or removed video leaves yt-dlp's part files in the download folder (hundreds of MB for
    /// a long video); nothing else would ever clean them up. Waits for the killed process to let go of them.
    private void DeleteVideoPartials(DownloadItem item, Process? killed)
    {
        if (item.Kind != DownloadKind.video || item.State == DownloadState.completed) return;
        // Another row may be fetching the same video into the same files.
        if (Items.Any(i => !ReferenceEquals(i, item) && i.Kind == DownloadKind.video && i.State.IsActive() && i.Url == item.Url)) return;
        var id = item.Id;
        // A playlist writes into its own folder, one video after the other; the row itself carries the list's name.
        var dir = item.WorkingPath != null && Path.GetDirectoryName(item.WorkingPath) is { Length: > 0 } working ? working : DestinationDirectory(item);
        var name = item.WorkingPath != null ? Path.GetFileName(item.WorkingPath) : item.FileName;
        Task.Run(async () =>
        {
            try { if (killed != null) await killed.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(5)).ConfigureAwait(false); } catch { }
            // Windows keeps a file locked for a moment after its process is gone.
            for (int attempt = 0; attempt < 4; attempt++)
            {
                // Retried in the meantime: the files belong to the new run.
                if (!await MainThread.Run(() => Find(id) is not { } i || i.State == DownloadState.cancelled).ConfigureAwait(false)) return;
                if (VideoDownloader.DeletePartials(dir, name)) return;
                await Task.Delay(500).ConfigureAwait(false);
            }
        });
    }

    public const string DefaultUserAgent =
        "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/141.0.0.0 Safari/537.36";
}

public enum PlaylistKind { None, WithVideo, Only }

/// Parsing of links typed, pasted or copied by the user.
public static class Links
{
    public static Uri? ParseHttp(string? s)
    {
        if (string.IsNullOrWhiteSpace(s)) return null;
        if (!Uri.TryCreate(s.Trim(), UriKind.Absolute, out var url)) return null;
        if (url.Scheme != Uri.UriSchemeHttp && url.Scheme != Uri.UriSchemeHttps) return null;
        return url.Host.Length > 0 ? url : null;
    }

    /// Returns the links if every non-empty line of `text` is a single http(s) URL; null otherwise.
    public static List<Uri>? UrlOnlyContent(string text)
    {
        var lines = text.Split(['\n', '\r'], StringSplitOptions.RemoveEmptyEntries).Select(l => l.Trim()).Where(l => l.Length > 0).ToList();
        if (lines.Count == 0 || lines.Count > 50) return null;
        var urls = new List<Uri>();
        foreach (var line in lines)
        {
            if (line.Contains(' ') || ParseHttp(line) is not { } url) return null;
            if (!urls.Contains(url)) urls.Add(url);
        }
        return urls;
    }

    private static readonly string[] videoHosts =
        ["youtube.com", "youtu.be", "vimeo.com", "dailymotion.com", "twitter.com", "x.com",
         "instagram.com", "tiktok.com", "twitch.tv", "facebook.com", "reddit.com", "bilibili.com"];

    /// Whether a YouTube address carries a playlist: on its own (/playlist?list=…) or along with the video
    /// being watched (watch?v=…&list=…). "Mixes" (list=RD…) are endless and made up per viewer; they do not count.
    public static PlaylistKind Playlist(Uri url)
    {
        if (!VideoDownloader.IsYouTube(url)) return PlaylistKind.None;
        string? list = null, video = null;
        foreach (var pair in url.Query.TrimStart('?').Split('&', StringSplitOptions.RemoveEmptyEntries))
        {
            var kv = pair.Split('=', 2);
            if (kv.Length != 2 || kv[1].Length == 0) continue;
            if (kv[0] == "list") list = kv[1];
            else if (kv[0] == "v") video = kv[1];
        }
        if (list == null || list.StartsWith("RD", StringComparison.Ordinal)) return PlaylistKind.None;
        var path = url.AbsolutePath.TrimEnd('/');
        if (path.EndsWith("/playlist", StringComparison.Ordinal)) return PlaylistKind.Only;
        // youtu.be/<id>?list=… and /watch?v=<id>&list=…
        return video != null || VideoDownloader.HostMatches(url.Host, "youtu.be") ? PlaylistKind.WithVideo : PlaylistKind.None;
    }

    public static bool LooksLikeVideoPage(Uri url)
    {
        if (FileCategories.Detect(FileNames.FromUrl(url), DownloadKind.file) != FileCategory.other) return false;
        return VideoDownloader.HostMatches(url.Host, videoHosts);
    }
}
