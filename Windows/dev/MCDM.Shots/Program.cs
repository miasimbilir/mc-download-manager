using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Styling;
using Avalonia.Threading;
using MCDM;
using MCDM.App;
using MCDM.App.Views;

var outDir = Path.GetFullPath(args.Length > 0 ? args[0] : "shots");
var lang = args.Length > 1 ? args[1] : "tr";
Directory.CreateDirectory(outDir);
var data = Path.Combine(Path.GetTempPath(), "mcdm-shots-" + Guid.NewGuid().ToString("N")[..6]);
Environment.SetEnvironmentVariable("MCDM_DATA_DIR", data);
// Not the default port: with the app itself running, the status bar would show "address already in use".
Directory.CreateDirectory(data);
File.WriteAllText(Path.Combine(data, "settings.json"), "{\"ServerPort\":48557}");
Environment.SetEnvironmentVariable("MCDM_DOWNLOADS_DIR", @"C:\Users\Kullanıcı\Downloads");
Environment.SetEnvironmentVariable("MCDM_LANG", lang);
var culture = Environment.GetEnvironmentVariable("SHOTS_CULTURE") ?? (lang == "tr" ? "tr-TR" : "en-US");
System.Globalization.CultureInfo.DefaultThreadCurrentCulture = System.Globalization.CultureInfo.CurrentCulture = new(culture);
System.Globalization.CultureInfo.DefaultThreadCurrentUICulture = System.Globalization.CultureInfo.CurrentUICulture = new(culture);
var only = Environment.GetEnvironmentVariable("SHOTS_ONLY");

App.Headless = true;
var builder = AppBuilder.Configure<App>().UseSkia().UseHeadless(new AvaloniaHeadlessPlatformOptions { UseHeadlessDrawing = false });
// The headless default on macOS (Helvetica) draws "İ" without its dot; Arial is closer to what Windows shows.
var font = Environment.GetEnvironmentVariable("SHOTS_FONT") is { Length: > 0 } f ? f : OperatingSystem.IsWindows() ? "Segoe UI" : "Arial";
builder = builder.With(new Avalonia.Media.FontManagerOptions { DefaultFamilyName = font });
builder.SetupWithoutStarting();
Console.WriteLine($"culture {culture}, default font {Avalonia.Media.FontManager.Current.DefaultFontFamily.Name}");
var app = App.Instance;
app.Settings.AutoStart = false;
app.Settings.MaxConcurrent = 1;     // with two rows already "downloading" nothing in the list is ever really started
app.Settings.ShowDetailOnStart = false;
app.Settings.OnboardingDone = true;
app.Settings.DownloadDirectory = @"C:\Users\Kullanıcı\Downloads\MC Download Manager";
app.Settings.BrowserOnlySites = ["drive.google.com", "wetransfer.com"];

DownloadItem Add(string url, DownloadKind kind, Action<DownloadItem> setup)
{
    var item = app.Store.Add(new NewDownloadRequest(new Uri(url)) { Kind = kind });
    setup(item);
    item.Touch();
    return item;
}

const long MB = 1024 * 1024;
Add("https://example.com/tatil-fotograflari.jpg", DownloadKind.file, i => { i.State = DownloadState.completed; i.TotalBytes = i.ReceivedBytes = 4 * MB; i.CreatedAt = DateTime.UtcNow.AddDays(-3); i.CompletedAt = i.CreatedAt; });
var queued = Add("https://example.com/muzik-arsivi.zip", DownloadKind.file, i => { i.CreatedAt = DateTime.UtcNow.AddHours(-5); });
var failed = Add("https://download.example.com/setup-x64.exe", DownloadKind.file, i => { i.State = DownloadState.failed; i.ErrorMessage = Loc.T("Server returned HTTP {0}", 403); i.CreatedAt = DateTime.UtcNow.AddHours(-3); });
var paused = Add("https://static.media.example.com/TV_FOOTAGE_AMG_GLC_53_4MATIC_high_tech_silver_HD_PAL.mp4", DownloadKind.file, i =>
{
    i.State = DownloadState.paused; i.TotalBytes = 2355 * MB; i.SupportsRanges = true;
    i.Segments = [.. SegmentedDownloader.MakeSegments(i.TotalBytes, 8).Select((s, n) => new SegmentInfo(s.Start, s.End, (long)(s.Length * (0.35 + 0.07 * n))))];
    i.ReceivedBytes = i.Segments.Sum(s => s.Received); i.CreatedAt = DateTime.UtcNow.AddMinutes(-50);
});
var done = Add("https://uyap.example.gov.tr/dilekce-ornegi.pdf", DownloadKind.file, i =>
{
    i.State = DownloadState.completed; i.TotalBytes = i.ReceivedBytes = 1_300_000; i.CompletedAt = DateTime.UtcNow.AddMinutes(-12);
    i.FinalPath = @"C:\Users\Kullanıcı\Downloads\MC Download Manager\Belge\dilekce-ornegi.pdf"; i.CreatedAt = DateTime.UtcNow.AddMinutes(-13);
});
var video = Add("https://www.youtube.com/watch?v=1H-0x4xk2Xk", DownloadKind.video, i =>
{
    i.State = DownloadState.downloading; i.FileName = "Squadron 42 CitizenCon 2954 Live Gameplay Reveal [1H-0x4xk2Xk].mp4";
    i.TotalBytes = 1824 * MB; i.ReceivedBytes = 186 * MB; i.Speed = 18.3 * MB; i.Stage = Loc.T("Downloading video…"); i.CreatedAt = DateTime.UtcNow.AddMinutes(-2);
    i.Log = "[youtube] Extracting URL: https://www.youtube.com/watch?v=1H-0x4xk2Xk\n[youtube] 1H-0x4xk2Xk: Downloading webpage\n[youtube] 1H-0x4xk2Xk: Downloading tv client config\n[youtube] 1H-0x4xk2Xk: Downloading player 5203c085-main\n[youtube] [jsc:deno] Solving JS challenges using deno\n[info] 1H-0x4xk2Xk: Downloading 1 format(s): 299+140\nMCFMT|1920x818|mp4|avc1.64002A|mp4a.40.2|1912913608|299+140|4572\n[download] Destination: C:\\Users\\Kullanıcı\\Downloads\\MC Download Manager\\Video\\Squadron 42 CitizenCon 2954 Live Gameplay Reveal [1H-0x4xk2Xk].f299.mp4\n";
});
var active = Add("https://releases.ubuntu.com/26.04/ubuntu-26.04-desktop-amd64.iso", DownloadKind.file, i =>
{
    i.State = DownloadState.downloading; i.TotalBytes = 5912 * MB; i.SupportsRanges = true; i.Speed = 106.1 * MB;
    double[] f = [0.52, 0.47, 0.61, 0.44, 0.39, 0.5, 0.33, 0.28];
    i.Segments = [.. SegmentedDownloader.MakeSegments(i.TotalBytes, 8).Select((s, n) => new SegmentInfo(s.Start, s.End, (long)(s.Length * f[n])))];
    i.ReceivedBytes = i.Segments.Sum(s => s.Received);
});

void Pump()
{
    Dispatcher.UIThread.RunJobs();
    AvaloniaHeadlessPlatform.ForceRenderTimerTick();
    Dispatcher.UIThread.RunJobs();
}

void Shot(Window w, string name, Action? before = null)
{
    if (only != null && !name.StartsWith(only)) return;
    w.Show();
    Pump();
    before?.Invoke();
    Pump();
    Pump();
    using var frame = w.CaptureRenderedFrame();
    var file = Path.Combine(outDir, name + ".png");
    frame?.Save(file);
    Console.WriteLine($"{name}: {(frame == null ? "NO FRAME" : $"{frame.PixelSize.Width}x{frame.PixelSize.Height}")}");
    w.Hide();
}

// Speeds from the start up to where each download is now, for the graph in the download window.
var wobble = new Random(3);
for (int s = 0; s <= 110; s++) active.History.Add((8 + 30 * (1 - Math.Exp(-s / 14.0)) + wobble.NextDouble() * 1.2) * MB, active.Progress * s / 110);
for (int s = 0; s <= 80; s++) paused.History.Add((9 + 4 * Math.Sin(s / 6.0) + wobble.NextDouble()) * MB, paused.Progress * s / 80);

// SessionEnd reaches into Avalonia's lifetime by name: a new Avalonia that renames these would quietly bring back the
// old way (the app ends at Windows' question), so the names are checked here.
{
    var bf = System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.NonPublic;
    var lt = typeof(Avalonia.Controls.ApplicationLifetimes.ClassicDesktopStyleApplicationLifetime);
    var ok = lt.GetField("_platformLifetimeEventsImpl", bf) != null && lt.GetMethod("OnShutdownRequested", bf) != null
        && typeof(Avalonia.Platform.IPlatformLifetimeEventsImpl).GetEvent("ShutdownRequested", bf) != null;
    Console.WriteLine($"CHECK session end: Avalonia's lifetime has what SessionEnd uses: {(ok ? "OK" : "FAILED")}");
}

foreach (var theme in new[] { ThemeVariant.Light, ThemeVariant.Dark })
{
    app.RequestedThemeVariant = theme;
    var t = theme == ThemeVariant.Dark ? "dark" : "light";
    Shot(new MainWindow(app), $"main-{t}");
    Shot(new DetailWindow(app, active), $"detail-file-{t}");
    if (theme == ThemeVariant.Dark) continue;
    Shot(new DetailWindow(app, video), "detail-video");
    Shot(new DetailWindow(app, paused), "detail-paused");
    Shot(new DetailWindow(app, queued), "detail-queued");
    // "Download Later": paused before anything was fetched. Nothing to resume, so the button says what it does.
    queued.State = DownloadState.paused;
    var later = new DetailWindow(app, queued);
    Shot(later, "detail-later", () =>
        Console.WriteLine($"CHECK not started: the button says Download: {(later.FindControl<Button>("PrimaryButton")?.Content as string == Loc.T("Download") ? "OK" : "FAILED")}"));
    queued.State = DownloadState.queued;
    Shot(new DetailWindow(app, done), "detail-done");
    Shot(new DetailWindow(app, failed), "detail-failed");
    Shot(new AddDownloadWindow(app), "add");
    // 2.2.1: an extension that spoke in an earlier session shows as installed while its browser is closed.
    app.Settings.NoteExtensionSeen("chrome", "1.4.1");
    for (int tab = 0; tab < 4; tab++)
    {
        var s = new SettingsWindow(app) { Height = tab is 0 or 3 ? 1080 : 640 };
        s.SelectTab(tab);
        Shot(s, $"settings-{tab}");
    }
    var wizard = new WizardWindow(app);
    Shot(wizard, "wizard-0");
    for (int step = 1; step < 4; step++)
    {
        wizard.Show();
        wizard.GetType().GetMethod("Next", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)!.Invoke(wizard, null);
        Shot(wizard, $"wizard-{step}");
    }
    app.Settings.OnboardingDone = false;
    var onboarding = new OnboardingWindow(app);
    Shot(onboarding, "onboarding-0");
    onboarding.GetType().GetField("step", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)!.SetValue(onboarding, 1);
    onboarding.GetType().GetMethod("Render", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)!.Invoke(onboarding, null);
    Shot(onboarding, "onboarding-1");
    app.Settings.OnboardingDone = true;
    Shot(PromptWindow.Create(Loc.T("A link was copied. Download it?"), "https://releases.ubuntu.com/26.04/ubuntu-26.04-desktop-amd64.iso",
        [Loc.T("Download"), Loc.T("Download Video (yt-dlp)"), Loc.T("Ignore")], Loc.T("Stop watching the clipboard"), 2), "prompt");
    Shot(ToastWindow.Create(app, Loc.T("Download completed"), done.FileName, done), "toast");
    // The quality question, fed with a recorded yt-dlp listing (run from the Windows folder).
    var fixture = Path.Combine("tests", "MCDM.Tests", "Fixtures", "formats-x.json");
    if (File.Exists(fixture))
    {
        using var listing = System.Text.Json.JsonDocument.Parse(File.ReadAllText(fixture));
        var parsed = VideoFormats.Parse(listing.RootElement, "mp4") with { Title = "Belgesel: Boğaz'ın iki yakası — 4. bölüm" };
        Shot(new VideoFormatWindow(app.Store, video, parsed), "quality");
        Shot(new VideoFormatWindow(app.Store, video, parsed with { Playlist = new PlaylistInfo("Boğaz'ın iki yakası — bütün bölümler", 12, false) }), "quality-playlist");
        Shot(new VideoFormatWindow(app.Store, video, parsed with { Playlist = new PlaylistInfo("Boğaz'ın iki yakası — bütün bölümler", 12, true) }), "quality-playlist-only");
    }
    // 2.0: the question before a browser download, the duplicate question, the countdown, the update window.
    var asked = Add("https://releases.ubuntu.com/26.04/ubuntu-26.04-desktop-amd64.iso?token=abcdef0123456789", DownloadKind.file, i =>
    {
        i.AwaitingConfirmation = true; i.Probed = true; i.TotalBytes = 5912 * MB; i.FileName = "ubuntu-26.04-desktop-amd64.iso";
    });
    Shot(new DownloadAskWindow(app, asked), "ask");
    asked.Probed = false; asked.TotalBytes = -1; asked.FileName = "download"; asked.Touch();
    Shot(new DownloadAskWindow(app, asked), "ask-probing");
    // The server's answer arrives while the question is open: the name box has to follow it (it once did
    // not, because TextChanged for the window's own text arrives late and was taken for the user's typing).
    var follows = new DownloadAskWindow(app, asked);
    Shot(follows, "ask-after-probe", () => { asked.FileName = "rapor 2026.pdf"; asked.Probed = true; asked.TotalBytes = 3 * MB; asked.Touch(); });
    var box = (TextBox)typeof(DownloadAskWindow).GetField("name", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)!.GetValue(follows)!;
    var edited = (bool)typeof(DownloadAskWindow).GetField("nameEdited", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)!.GetValue(follows)!;
    Console.WriteLine(box.Text == "rapor 2026.pdf" && !edited ? "CHECK ask window follows the probe: OK" : $"CHECK ask window follows the probe: FAILED (box \"{box.Text}\", edited {edited})");
    app.Store.Remove(asked.Id);
    Shot(PromptWindow.Create(Loc.T("This file was already downloaded"), done.FileName + "\n" + done.FinalPath + "\n" + Loc.T("Downloaded: {0}", Fmt.DateTimeShort(done.CompletedAt!.Value)),
        [Loc.T("Show in Folder"), Loc.T("Open"), Loc.T("Download Again"), Loc.T("Cancel")], null, 3), "duplicate");
    // 2.1: a refused download offered to the browser, an extension that stays outdated.
    Shot(PromptWindow.Create(Loc.T("Download in the browser instead?"),
        Loc.T("“{0}” could not be downloaded: {1}\n\nSome sites (for example WeTransfer) only allow their downloads in a browser. MC Download Manager can hand this download back to the browser.", failed.FileName, failed.ErrorMessage ?? ""),
        [Loc.T("Download in Browser"), Loc.T("Retry Here"), Loc.T("Close")], Loc.T("Always leave downloads from {0} to the browser", "download.example.com"), 2), "handoff");
    Shot(PromptWindow.Create(Loc.T("The {0} extension is out of date", "Microsoft Edge"),
        Loc.T("{0} runs extension {1}, this app comes with {2}. The extension folder has been updated; click the reload icon (↻) of MC Download Manager on the extensions page, or restart {3}.", "Microsoft Edge", "1.3.0", "1.4.1", "Microsoft Edge"),
        [Loc.T("Open Extensions Page"), Loc.T("Later")], null, 1), "outdated");
    Shot(new CountdownWindow(QueueEndAction.Shutdown, 30), "countdown-shutdown");
    Shot(new CountdownWindow(QueueEndAction.Sleep, 30), "countdown-sleep");
    var release = new UpdateInfo("2.1.0", Updater.ReleasesUrl, "https://example.com/Setup.exe", new string('a', 64), 98 * MB,
        "## Yenilikler\n- Zamanlanmış indirme: kuyruğu gece başlatın\n- Site başına bağlantı sayısı\n\n## Düzeltmeler\n- Çok uzun dosya adlarında ilerleme penceresi taşmıyor");
    Shot(UpdateWindow.Create(app, release, canInstall: true), "update");
    Shot(UpdateWindow.Create(app, release, canInstall: false), "update-zip");
    // The status bar with a speed limit set and "shut down when done" chosen.
    app.Settings.SpeedLimitEnabled = true;
    app.Store.WhenDone = QueueEndAction.Shutdown;
    Shot(new MainWindow(app), "main-limited");
    app.Settings.SpeedLimitEnabled = false;
    app.Store.WhenDone = QueueEndAction.None;
}

// 2.2: theme and accent colour chosen in Settings (they set RequestedThemeVariant themselves).
foreach (var (theme, accent) in new[] { ("dark", "#107C10"), ("light", "#8764B8"), ("dark", "#CA5010") })
{
    app.Settings.Theme = theme;
    app.Settings.AccentColor = accent;
    var tag = $"{theme}-{accent.TrimStart('#').ToLowerInvariant()}";
    Shot(new MainWindow(app), $"appearance-main-{tag}");
    Shot(new DetailWindow(app, active), $"appearance-detail-{tag}");
    var s = new SettingsWindow(app) { Height = 1180 };
    Shot(s, $"appearance-settings-{tag}");
}
app.Settings.Theme = "system";
app.Settings.AccentColor = "";

// Release card pictures: dark theme, the store's speed sampler stopped so the graph shows exactly the curve below.
(typeof(DownloadStore).GetField("timer", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)!
    .GetValue(app.Store) as System.Threading.Timer)?.Change(Timeout.Infinite, Timeout.Infinite);
app.Settings.Theme = "dark";
active.History.Clear();
for (int s = 0; s <= 120; s++) active.History.Add((7 + 31 * (1 - Math.Exp(-s / 16.0)) + wobble.NextDouble() * 1.4) * MB, active.Progress * s / 120);
active.Speed = active.History.Now;
active.Touch();
Shot(new MainWindow(app), "promo-main");
var promo = new DetailWindow(app, active);
typeof(DetailWindow).GetField("showDetails", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)!.SetValue(promo, false);
Shot(promo, "promo-detail", () =>
{
    active.Speed = active.History.Now;
    typeof(DetailWindow).GetMethod("Refresh", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)!.Invoke(promo, null);
});
// 2.2.2: the one question before the first video download (same text as App.AskInstallToolsAsync).
Shot(PromptWindow.Create(Loc.T("Download the tools for videos?"),
    Loc.T("Downloading videos needs these free tools. They are downloaded once from their official GitHub pages, checked, and kept in the app's data folder:") + "\n\n" + string.Join("\n",
        Loc.T("• yt-dlp ({0}): finds the video and downloads it", ToolInstaller.YtDlpDownloadSize),
        Loc.T("• ffmpeg ({0}): joins the picture and the sound into one file", ToolInstaller.FfmpegDownloadSize),
        Loc.T("• deno ({0}): needed to unlock YouTube's video streams", ToolInstaller.DenoDownloadSize)),
    [Loc.T("Download"), Loc.T("Not Now")], null, 1), "promo-tools");
app.Settings.Theme = "system";

// The Delete key: asks about an unfinished download, Escape and the default button keep it, a finished one just goes.
{
    app.RequestedThemeVariant = ThemeVariant.Light;
    void Check(string what, bool ok) => Console.WriteLine($"CHECK delete key: {what}: {(ok ? "OK" : "FAILED")}");
    var w = new MainWindow(app);
    w.Show();
    Dispatcher.UIThread.RunJobs();
    var list = w.FindControl<DataGrid>("List")!;
    PromptWindow? Press(params DownloadItem[] rows)
    {
        // While the question is open the keyboard is the question's: only the key itself is sent again.
        if (!w.OwnedWindows.Any())
        {
            list.SelectedItems.Clear();
            foreach (var r in rows) list.SelectedItems.Add(r);
            list.Focus();
        }
        w.KeyPress(Avalonia.Input.Key.Delete, Avalonia.Input.RawInputModifiers.None, Avalonia.Input.PhysicalKey.Delete, null);
        Dispatcher.UIThread.RunJobs();
        return w.OwnedWindows.OfType<PromptWindow>().FirstOrDefault();
    }
    void Answer(PromptWindow p, Avalonia.Input.Key key, Avalonia.Input.PhysicalKey physical)
    {
        p.KeyPress(key, Avalonia.Input.RawInputModifiers.None, physical, null);
        Dispatcher.UIThread.RunJobs();
    }
    bool There(DownloadItem i) => app.Store.Find(i.Id) != null;

    var first = Press(paused);
    Check("unfinished is asked about and stays meanwhile", first != null && There(paused));
    Check("a second press opens no second question", Press(paused) != null && w.OwnedWindows.OfType<PromptWindow>().Count() == 1);
    if (first != null) Answer(first, Avalonia.Input.Key.Escape, Avalonia.Input.PhysicalKey.Escape);
    Check("Escape keeps it", There(paused) && !w.OwnedWindows.Any());
    if (Press(paused) is { } second) Answer(second, Avalonia.Input.Key.Enter, Avalonia.Input.PhysicalKey.Enter);
    Check("Enter keeps it", There(paused) && !w.OwnedWindows.Any());
    if (Press(paused, done) is { } third) Answer(third, Avalonia.Input.Key.Escape, Avalonia.Input.PhysicalKey.Escape);
    Check("a mixed selection is kept whole", There(paused) && There(done));
    var question = MainWindow.RemoveQuestion([paused]);
    Shot(PromptWindow.Create(question.Title, question.Message, [Loc.T("Never Mind"), Loc.T("Delete")], null, 0), "remove");
    question = MainWindow.RemoveQuestion([active, paused, video, active, paused, video, active]);
    Shot(PromptWindow.Create(question.Title, question.Message, [Loc.T("Never Mind"), Loc.T("Delete")], null, 0), "remove-many");
    if (Press(paused) is { } fourth)
    {
        var button = Avalonia.VisualTree.VisualExtensions.GetVisualDescendants(fourth).OfType<Button>().First(x => (x.Content as string) == Loc.T("Delete"));
        button.RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
        Dispatcher.UIThread.RunJobs();
    }
    Check("Remove removes it", !There(paused));
    Check("a finished one goes without a question", Press(done) == null && !There(done));
    w.Hide();
}

// An empty list
foreach (var i in app.Store.Items.ToList()) app.Store.Remove(i.Id);
app.RequestedThemeVariant = ThemeVariant.Light;
Shot(new MainWindow(app), "main-empty");

try { Directory.Delete(data, true); } catch { }
if (!OperatingSystem.IsWindows())
    foreach (var stray in Directory.GetDirectories(Environment.CurrentDirectory, @"C:\*"))
        try { Directory.Delete(stray, false); } catch { }
Environment.Exit(0);
