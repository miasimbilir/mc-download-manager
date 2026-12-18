using Avalonia.Platform.Storage;
using System.ComponentModel;
using Avalonia.Controls;

namespace MCDM.App.Views;

public sealed record ConnectionRow(int Index, string Received, string Start, string Info);

/// Per-download window (IDM style): status, segment bar and the connection table.
/// Turns into a "completed" view when the download finishes.
public partial class DetailWindow : Window
{
    private readonly App app = null!;
    private readonly DownloadItem item = null!;
    private bool showDetails = true;
    private string lastLog = "";
    private int graphVersion = -1;

    public DetailWindow() => InitializeComponent();      // designer

    public DetailWindow(App app, DownloadItem item)
    {
        this.app = app;
        this.item = item;
        InitializeComponent();
        Icon = Icons.AppIcon;

        CloseWhenDone.IsChecked = app.Settings.AutoCloseDetail;
        CloseWhenDone.IsCheckedChanged += (_, _) => app.Settings.AutoCloseDetail = CloseWhenDone.IsChecked == true;
        ToggleDetails.Click += (_, _) => { showDetails = !showDetails; Refresh(); };
        PrimaryButton.Click += (_, _) =>
        {
            // Not started yet (waiting for a free slot, or added with "start immediately" off): start it now.
            if (item.State == DownloadState.queued || item.NotStarted) app.Store.StartNow(item.Id);
            else if (item.State is DownloadState.downloading or DownloadState.probing) app.Store.Pause(item.Id);
            else app.Store.Resume(item.Id);
        };
        SecondaryButton.Click += (_, _) =>
        {
            if (item.State is DownloadState.downloading or DownloadState.probing or DownloadState.queued) app.Store.Cancel(item.Id);
            else { app.Store.Remove(item.Id); Close(); }
        };
        BrowserButton.Click += (_, _) => { app.Store.HandOffToBrowser(item.Id); Close(); };
        ChangeFolder.Click += async (_, _) =>
        {
            try
            {
                IStorageFolder? start = null;
                var dir = app.Store.DestinationDirectory(item);
                while (!string.IsNullOrEmpty(dir) && !Directory.Exists(dir)) dir = Path.GetDirectoryName(dir);
                try { if (!string.IsNullOrEmpty(dir)) start = await StorageProvider.TryGetFolderFromPathAsync(dir); } catch { }
                var folders = await StorageProvider.OpenFolderPickerAsync(new FolderPickerOpenOptions
                {
                    Title = Loc.T("Save to"), AllowMultiple = false, SuggestedStartLocation = start,
                });
                if (folders.Count > 0 && folders[0].TryGetLocalPath() is { Length: > 0 } chosen)
                    app.Store.SetDirectory(item.Id, chosen);
                Refresh();
            }
            catch { }
        };
        DoneClose.Click += (_, _) => Close();
        DoneReveal.Click += (_, _) => app.Store.Reveal(item);
        DoneOpen.Click += (_, _) => { app.Store.Open(item); Close(); };

        item.PropertyChanged += OnItemChanged;
        app.Store.Changed += OnStoreChanged;
        Closed += (_, _) =>
        {
            item.PropertyChanged -= OnItemChanged;
            app.Store.Changed -= OnStoreChanged;
        };
        Refresh();
    }

    private void OnItemChanged(object? sender, PropertyChangedEventArgs e) => Refresh();

    private void OnStoreChanged()
    {
        if (app.Store.Find(item.Id) != null) return;
        ActiveView.IsVisible = false;
        CompletedView.IsVisible = false;
        RemovedText.IsVisible = true;
        Title = item.FileName;
    }

    private void Refresh()
    {
        var done = item.State == DownloadState.completed;
        // "28% · file.zip" also shows in the taskbar.
        Title = item.TotalBytes > 0 && !done ? $"{item.Percent}% · {item.FileName}" : item.FileName;
        ActiveView.IsVisible = !done;
        CompletedView.IsVisible = done;
        if (done) { RefreshCompleted(); return; }

        UrlText.Text = item.Url;
        ToolTip.SetTip(UrlText, item.Url);
        StatusText.Text = item.State switch
        {
            DownloadState.downloading when item.Kind == DownloadKind.video => item.Stage.Length > 0 ? item.Stage : Loc.T("Downloading with yt-dlp…"),
            DownloadState.downloading => Loc.T("Receiving data…"),
            DownloadState.failed => item.ErrorMessage ?? Loc.T("Error"),
            _ => item.State.Label(),
        };
        StatusText.Classes.Set("error", item.State == DownloadState.failed);
        ToolTip.SetTip(StatusText, item.State == DownloadState.failed ? item.ErrorMessage : null);
        SizeText.Text = item.TotalBytes > 0 ? Fmt.Size(item.TotalBytes) : Loc.T("Unknown");
        DownloadedText.Text = item.TotalBytes > 0 ? $"{Fmt.Size(item.ReceivedBytes)}  ({item.Percent}%)" : Fmt.Size(item.ReceivedBytes);
        RateText.Text = item.State == DownloadState.downloading ? Fmt.Speed(item.Speed) : "—";
        EtaText.Text = item.State == DownloadState.downloading && item.Eta is { } eta ? Fmt.Duration(eta) : "—";
        ResumeText.Text = item.Kind == DownloadKind.video ? "yt-dlp"
            : item.SupportsRanges ? Loc.T("Yes")
            : item.State is DownloadState.queued or DownloadState.probing ? "?" : Loc.T("No");
        // Waiting to start: what is to come, not progress, speed and time left, which would make it look started and
        // paused; and the folder can still be changed.
        var notStarted = item.NotStarted;
        foreach (var c in new Control[] { DownloadedKey, DownloadedText, RateKey, RateText, EtaKey, EtaText, ResumeKey, ResumeText }) c.IsVisible = !notStarted;
        ChangeFolder.IsVisible = notStarted;
        var save = item.FinalPath ?? app.Store.DestinationPath(item);
        SaveText.Text = save;
        ToolTip.SetTip(SaveText, save);

        var history = item.History;
        var graph = history.Count > 1 && item.State is DownloadState.downloading or DownloadState.paused;
        Graph.IsVisible = graph;
        GraphStats.IsVisible = graph;
        Graph.Paused = item.State == DownloadState.paused;
        if (graph && history.Version != graphVersion)
        {
            graphVersion = history.Version;
            Graph.SetPoints(history.Points(item.TotalBytes > 0 ? item.Progress : -1));
        }
        // Outside the version check: pausing adds no sample, yet "Now" has to turn into "—" at once.
        if (graph)
            GraphStats.Text = Loc.T("Now {0}   Average {1}   Peak {2}",
                item.State == DownloadState.downloading ? Fmt.Speed(history.Now) : "—", Fmt.Speed(history.Average), Fmt.Speed(history.Peak));

        Bar.Segments = item.Segments;
        Bar.Total = item.TotalBytes;
        Bar.Fallback = item.Progress;
        Bar.Paused = item.State == DownloadState.paused;
        Bar.Failed = item.State == DownloadState.failed;

        ToggleDetails.Content = showDetails ? Loc.T("<< Hide Details") : Loc.T("Show Details >>");
        var running = item.State is DownloadState.downloading or DownloadState.probing or DownloadState.queued;
        // Nothing fetched yet ("Download Later", or paused before it began): there is nothing to resume (Victus, round 9).
        var waiting = item.State == DownloadState.queued || item.NotStarted;
        PrimaryButton.Content = waiting ? Loc.T("Download") : running ? Loc.T("Pause") : Loc.T("Resume");
        PrimaryButton.Classes.Set("accent", !running || waiting);
        SecondaryButton.Content = running ? Loc.T("Cancel") : Loc.T("Remove from List");
        // A file the server refused may still come down in the browser (its own cookies, one connection).
        var handOff = item.State == DownloadState.failed && item.Kind == DownloadKind.file;
        BrowserButton.IsVisible = handOff;
        CloseWhenDone.IsVisible = !handOff;

        Bar.IsVisible = !notStarted;
        ToggleDetails.IsVisible = !notStarted;
        DetailsPanel.IsVisible = showDetails && !notStarted;
        if (!DetailsPanel.IsVisible) return;
        var video = item.Kind == DownloadKind.video;
        ConnView.IsVisible = !video;
        LogView.IsVisible = video;
        if (video)
        {
            var log = item.Log.Length == 0 ? Loc.T("Waiting…") : item.Log;
            if (log != lastLog)
            {
                lastLog = log;
                LogText.Text = log.TrimEnd('\n');
                LogScroll.ScrollToEnd();
            }
        }
        else
        {
            Connections.ItemsSource = ConnectionRows();
        }
    }

    private List<ConnectionRow> ConnectionRows()
    {
        var rows = new List<ConnectionRow>();
        if (item.Segments.Count == 0)
        {
            if (item.State == DownloadState.queued) return rows;
            var info = item.State switch
            {
                DownloadState.probing => Loc.T("Sending GET…"),
                DownloadState.downloading => Loc.T("Receiving data… (single stream)"),
                DownloadState.paused => Loc.T("Paused"),
                _ => item.State.Label(),
            };
            rows.Add(new ConnectionRow(1, Fmt.Size(item.ReceivedBytes), Fmt.Size(0), info));
            return rows;
        }
        // Finished parts are left out: a free connection splits the largest remaining part, so the list of parts
        // grows during a download while only a few are still being fetched.
        for (int i = 0; i < item.Segments.Count; i++)
        {
            var s = item.Segments[i];
            if (s.IsDone) continue;
            var info = item.State == DownloadState.downloading ? (s.Received == 0 ? Loc.T("Sending GET…") : Loc.T("Receiving data…"))
                : item.State == DownloadState.paused ? Loc.T("Paused")
                : item.State.Label();
            rows.Add(new ConnectionRow(rows.Count + 1, Fmt.Size(s.Received), Fmt.Size(s.Start), info));
        }
        if (rows.Count == 0) rows.Add(new ConnectionRow(1, Fmt.Size(item.ReceivedBytes), Fmt.Size(0), Loc.T("Completed")));
        return rows;
    }

    private void RefreshCompleted()
    {
        DoneName.Text = string.IsNullOrEmpty(item.Note) ? item.FileName : item.FileName + " — " + item.Note;
        DoneSize.Text = Fmt.Size(item.TotalBytes);
        // A playlist's "file" is the folder its videos are in.
        var location = item.FinalPath == null ? app.Store.DestinationDirectory(item)
            : Directory.Exists(item.FinalPath) ? item.FinalPath : Path.GetDirectoryName(item.FinalPath) ?? "";
        DoneLocation.Text = location;
        ToolTip.SetTip(DoneLocation, location);
        DoneUrl.Text = item.Url;
        ToolTip.SetTip(DoneUrl, item.Url);
        DoneAt.Text = item.CompletedAt is { } d ? Fmt.DateTimeShort(d) : "";
    }
}
