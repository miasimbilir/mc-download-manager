using System.IO.Compression;
using Xunit;

namespace MCDM.Tests;

/// yt-dlp and ffmpeg no longer come with the app: the first video download asks for them.
public class ToolsTests
{
    private sealed class ToolsUi(bool install) : IStoreUi
    {
        public readonly List<string[]> Asked = [];
        public void ShowDetail(Guid id) { }
        public void DetailCompleted(Guid id, bool autoClose) { }
        public void NotifyCompleted(DownloadItem item) { }
        public async Task<(bool Install, bool DontAskAgain)> AskInstallToolsAsync(IReadOnlyList<string> tools)
        {
            Asked.Add([.. tools]);
            await Task.Delay(300);      // a person reads the question meanwhile: other videos come in and wait too
            return (install, false);
        }
        public Task<VideoFormatAnswer?> AskVideoFormatAsync(DownloadItem item, VideoInfo info) => Task.FromResult<VideoFormatAnswer?>(VideoFormatAnswer.Default);
    }

    [Fact]
    public async Task Asks_once_for_the_tools_of_the_waiting_videos_and_asks_again_for_the_next_one()
    {
        VideoDownloader.SearchSystem = false;       // as on a PC where nothing is installed yet
        try
        {
            var ui = new ToolsUi(install: false);
            using var rig = new StoreTests.Rig(s => { s.MaxConcurrent = 3; s.YtdlpPath = ""; }, ui);
            var first = rig.Add("https://video.example/watch/1", DownloadKind.video);
            var second = rig.Add("https://video.example/watch/2", DownloadKind.video);
            await rig.Wait(first, DownloadState.failed);
            await rig.Wait(second, DownloadState.failed);
            Assert.Equal([["yt-dlp", "ffmpeg"]], ui.Asked);      // not YouTube: no deno
            Assert.Contains("yt-dlp not found", first.ErrorMessage);

            // Saying no once does not stop the question for good: the next video asks again, and YouTube adds deno.
            var third = rig.Add("https://www.youtube.com/watch?v=dQw4w9WgXcQ", DownloadKind.video);
            await rig.Wait(third, DownloadState.failed);
            Assert.Equal(2, ui.Asked.Count);
            Assert.Equal(["yt-dlp", "ffmpeg", "deno"], ui.Asked[1]);
        }
        finally
        {
            VideoDownloader.SearchSystem = true;
        }
    }

    [Fact]
    public async Task Not_now_on_the_full_question_still_offers_deno_with_the_next_video()
    {
        VideoDownloader.SearchSystem = false;
        try
        {
            var ui = new ToolsUi(install: false);
            using var rig = new StoreTests.Rig(s => { s.YtdlpPath = ""; s.DenoPromptSuppressed = false; }, ui);
            var first = rig.Add("https://www.youtube.com/watch?v=jNQXAC9IVRw", DownloadKind.video);
            await rig.Wait(first, DownloadState.failed);
            var second = rig.Add("https://www.youtube.com/watch?v=aqz-KE-bpKQ", DownloadKind.video);
            await rig.Wait(second, DownloadState.failed);
            Assert.Equal([["yt-dlp", "ffmpeg", "deno"], ["yt-dlp", "ffmpeg", "deno"]], ui.Asked);
        }
        finally
        {
            VideoDownloader.SearchSystem = true;
        }
    }

    [Fact]
    public async Task A_refused_ffmpeg_is_not_asked_again_after_the_quality_question()
    {
        if (OperatingSystem.IsWindows()) return;        // the stand-in yt-dlp is a shell script
        VideoDownloader.SearchSystem = false;           // no ffmpeg anywhere
        try
        {
            var dir = Setup.TempDir();
            var fake = Path.Combine(dir, "yt-dlp");
            var listing = Path.Combine(AppContext.BaseDirectory, "Fixtures", "formats-x.json");
            File.WriteAllText(fake, $$"""
                #!/bin/sh
                for a in "$@"; do if [ "$a" = "-J" ]; then cat '{{listing}}'; exit 0; fi; done
                out='{{dir}}/dl/clip.mp4'
                mkdir -p '{{dir}}/dl'
                echo "[download] Destination: $out"
                printf 'video' > "$out"
                echo "$out"
                """.Replace("\r\n", "\n"));
            File.SetUnixFileMode(fake, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
            var ui = new ToolsUi(install: false);
            using var rig = new StoreTests.Rig(s => { s.YtdlpPath = fake; s.AskVideoQuality = true; s.VideoFormat = ""; }, ui);
            var item = rig.Add("https://video.example/watch/1", DownloadKind.video);
            await rig.Wait(item, DownloadState.completed);
            Assert.Equal([["ffmpeg"]], ui.Asked);
        }
        finally
        {
            VideoDownloader.SearchSystem = true;
        }
    }

    /// yt-dlp takes options (`--exec` among them) from a "yt-dlp.conf" in the folder it is started in.
    [Fact]
    public async Task Yt_dlp_is_never_started_in_the_download_folder_or_the_apps_own()
    {
        if (OperatingSystem.IsWindows()) return;        // the stand-in yt-dlp is a shell script
        var dir = Setup.TempDir();
        var fake = Path.Combine(dir, "yt-dlp");
        var listing = Path.Combine(AppContext.BaseDirectory, "Fixtures", "formats-x.json");
        File.WriteAllText(fake, $$"""
            #!/bin/sh
            pwd -P >> '{{dir}}/started-in'
            for a in "$@"; do if [ "$a" = "-J" ]; then cat '{{listing}}'; exit 0; fi; done
            """.Replace("\r\n", "\n"));
        File.SetUnixFileMode(fake, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        var headers = new Dictionary<string, string>();
        var url = new Uri("https://video.example/watch/1");
        var (info, _) = await VideoFormats.ProbeAsync(fake, url, headers, null, false, "mp4", CancellationToken.None);
        Assert.NotNull(info);
        var done = new TaskCompletionSource();
        VideoDownloader.Run(fake, url, Setup.TempDir(), [], headers, null, false, _ => { }, _ => { }, _ => done.TrySetResult());
        await done.Task.WaitAsync(TimeSpan.FromSeconds(30));
        // macOS: /var is a link to /private/var, and `pwd -P` prints the target.
        static string Real(string p) => p.StartsWith("/private/", StringComparison.Ordinal) ? p["/private".Length..] : p;
        var expected = Real(Path.GetFullPath(AppPaths.DataDir));
        Assert.Equal([expected, expected], File.ReadAllLines(Path.Combine(dir, "started-in")).Select(Real));
    }

    [Fact]
    public void Cookie_copies_of_runs_that_never_ended_go_when_the_app_starts_and_nothing_else_does()
    {
        Directory.CreateDirectory(AppPaths.CookiesDir);
        var stray = Path.Combine(AppPaths.CookiesDir, $"merged-{Guid.NewGuid()}.txt");
        var own = Path.Combine(AppPaths.CookiesDir, $"{Guid.NewGuid()}.txt");      // a listed video's cookies
        File.WriteAllText(stray, "x");
        File.WriteAllText(own, "x");
        VideoDownloader.CleanUpCookieCopies();
        Assert.False(File.Exists(stray));
        Assert.True(File.Exists(own));
        File.Delete(own);
    }

    [Fact]
    public void Unpacks_ffmpeg_ffprobe_their_dlls_and_the_licence_from_the_ffmpeg_build()
    {
        var dir = Setup.TempDir();
        var zip = Path.Combine(dir, "ffmpeg.zip");
        using (var archive = ZipFile.Open(zip, ZipArchiveMode.Create))
        {
            foreach (var name in new[]
            {
                "ffmpeg-master-latest-win64-gpl-shared/bin/ffmpeg.exe", "ffmpeg-master-latest-win64-gpl-shared/bin/ffprobe.exe",
                "ffmpeg-master-latest-win64-gpl-shared/bin/ffplay.exe", "ffmpeg-master-latest-win64-gpl-shared/bin/avcodec-62.dll",
                "ffmpeg-master-latest-win64-gpl-shared/LICENSE.txt", "ffmpeg-master-latest-win64-gpl-shared/doc/ffmpeg.html",
                "ffmpeg-master-latest-win64-gpl-shared/lib/avcodec.lib", "ffmpeg-master-latest-win64-gpl-shared/include/x/bin/y.dll",
            })
                using (var w = new StreamWriter(archive.CreateEntry(name).Open())) w.Write(name);
        }
        var folder = Path.Combine(dir, "out");
        var exe = ToolInstaller.UnpackFfmpeg(zip, folder);
        Assert.Equal(Path.Combine(folder, "ffmpeg.exe"), exe);
        Assert.Equal(["LICENSE.txt", "avcodec-62.dll", "ffmpeg.exe", "ffprobe.exe"],
            Directory.GetFiles(folder).Select(Path.GetFileName).Order(StringComparer.Ordinal));
    }

    [Fact]
    public void An_archive_without_ffmpeg_is_refused()
    {
        var dir = Setup.TempDir();
        var zip = Path.Combine(dir, "other.zip");
        using (var archive = ZipFile.Open(zip, ZipArchiveMode.Create)) archive.CreateEntry("build/bin/other.exe");
        Assert.Throws<DownloadFailure>(() => ToolInstaller.UnpackFfmpeg(zip, Path.Combine(dir, "out")));
    }

    [Theory]
    [InlineData("ffmpeg version N-128713-g0f89d936b3-20261108 Copyright (c) 2000-2026 the FFmpeg developers", "ffmpeg N-128713-g0f89d936b3-20261108")]
    [InlineData("ffmpeg version 7.1", "ffmpeg 7.1")]
    [InlineData("something else", "something else")]
    public void The_ffmpeg_version_line_loses_its_copyright(string line, string shown) =>
        Assert.Equal(shown, ToolInstaller.ShortFfmpegVersion(line));
}

/// yt-dlp kept current before a video (1.4.2 of the macOS app): only the copy the app manages, at most every 12 hours,
/// and a check or install that fails never holds the video up.
public class YtDlpUpdateTests
{
    [Theory]
    [InlineData("2026.11.23", "2026.10.10", true)]
    [InlineData("2026.11.23", "2026.11.23", false)]
    [InlineData("2026.11.23.1", "2026.11.23", true)]
    [InlineData("2026.11.23", "2026.11.23.232000", false)]
    [InlineData("2026.11.3", "2026.11.23", false)]
    [InlineData("nightly", "2026.11.23", false)]
    public void Versions_compare_part_by_part(string latest, string current, bool newer) =>
        Assert.Equal(newer, ToolInstaller.IsNewer(latest, current));

    /// A stand-in yt-dlp where the app keeps its own copy: it says its version and "downloads" a video.
    private static void ManagedYtDlp(string version, string dir)
    {
        Directory.CreateDirectory(AppPaths.BinDir);
        File.WriteAllText(ToolInstaller.UserYtDlpPath, $$"""
            #!/bin/sh
            for a in "$@"; do if [ "$a" = "--version" ]; then echo '{{version}}'; exit 0; fi; done
            out='{{dir}}/clip.mp4'
            echo "[download] Destination: $out"
            printf 'video' > "$out"
            echo "$out"
            """.Replace("\r\n", "\n"));
        File.SetUnixFileMode(ToolInstaller.UserYtDlpPath, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
    }

    private static async Task<(int Lookups, int Installs)> Run(string? latest, string current, Action<AppSettings>? configure = null, int videos = 2, Exception? installError = null, int pauseMs = 0)
    {
        var lookups = 0;
        var installs = 0;
        var lookup = ToolInstaller.LatestYtDlpLookup;
        var update = ToolInstaller.YtDlpUpdate;
        ToolInstaller.LatestYtDlpLookup = () => { Interlocked.Increment(ref lookups); return Task.FromResult(latest); };
        ToolInstaller.YtDlpUpdate = () => { Interlocked.Increment(ref installs); return Task.FromResult((installError == null ? latest : null, installError)); };
        try
        {
            var dir = Setup.TempDir();
            ManagedYtDlp(current, dir);
            using var rig = new StoreTests.Rig(s =>
            {
                s.YtdlpPath = ""; s.AskVideoQuality = false; s.VideoFormat = ""; s.DenoPromptSuppressed = true;
                configure?.Invoke(s);
            });
            for (int n = 0; n < videos; n++)
            {
                var item = rig.Add($"https://video.example/watch/{n}", DownloadKind.video);
                await rig.Wait(item, DownloadState.completed);
                await Task.Delay(pauseMs);
            }
            return (lookups, installs);
        }
        finally
        {
            ToolInstaller.LatestYtDlpLookup = lookup;
            ToolInstaller.YtDlpUpdate = update;
            try { File.Delete(ToolInstaller.UserYtDlpPath); } catch { }
        }
    }

    [Fact]
    public async Task A_newer_release_is_installed_before_the_video_and_looked_for_once_in_12_hours()
    {
        if (OperatingSystem.IsWindows()) return;        // the stand-in yt-dlp is a shell script
        Assert.Equal((1, 1), await Run("2026.12.10", "2026.11.23"));
    }

    [Fact]
    public async Task The_same_release_is_not_installed_again()
    {
        if (OperatingSystem.IsWindows()) return;
        Assert.Equal((1, 0), await Run("2026.11.23", "2026.11.23"));
    }

    [Fact]
    public async Task Turned_off_nothing_is_looked_for()
    {
        if (OperatingSystem.IsWindows()) return;
        Assert.Equal((0, 0), await Run("2026.12.10", "2026.11.23", s => s.AutoUpdateYtDlp = false));
    }

    [Fact]
    public async Task A_check_that_fails_does_not_hold_the_video_up()
    {
        if (OperatingSystem.IsWindows()) return;
        // The videos complete (Run waits for that); the second one is not made to wait for GitHub again.
        Assert.Equal((1, 0), await Run(null, "2026.11.23"));
        Assert.Equal((1, 1), await Run("2026.12.10", "2026.11.23", installError: new IOException("offline")));
    }

    [Fact]
    public async Task The_time_of_the_last_check_is_kept_so_a_new_start_does_not_check_again()
    {
        if (OperatingSystem.IsWindows()) return;
        Assert.Equal((0, 0), await Run("2026.12.10", "2026.11.23", s => s.LastYtDlpCheck = DateTime.UtcNow.AddHours(-1), videos: 1));
        Assert.Equal((1, 1), await Run("2026.12.10", "2026.11.23", s => s.LastYtDlpCheck = DateTime.UtcNow.AddHours(-13), videos: 1));
        // A time ahead of the clock (the clock was put back) does not stop checks for good.
        Assert.Equal((1, 1), await Run("2026.12.10", "2026.11.23", s => s.LastYtDlpCheck = DateTime.UtcNow.AddDays(3), videos: 1));
    }

    [Fact]
    public async Task A_check_is_written_down_in_the_settings()
    {
        if (OperatingSystem.IsWindows()) return;
        AppSettings? settings = null;
        await Run("2026.11.23", "2026.11.23", s => settings = s, videos: 1);
        Assert.InRange(DateTime.UtcNow - settings!.LastYtDlpCheck, TimeSpan.Zero, TimeSpan.FromMinutes(1));
    }

    [Fact]
    public async Task A_check_that_failed_is_not_written_down_and_is_made_again_after_a_while()
    {
        if (OperatingSystem.IsWindows()) return;
        AppSettings? settings = null;
        await Run(null, "2026.11.23", s => settings = s, videos: 1);
        Assert.Equal(default, settings!.LastYtDlpCheck);
        await Run("2026.12.10", "2026.11.23", s => settings = s, videos: 1, installError: new IOException("offline"));
        Assert.Equal(default, settings!.LastYtDlpCheck);

        var retry = DownloadStore.YtDlpCheckRetry;
        DownloadStore.YtDlpCheckRetry = TimeSpan.FromSeconds(1);
        try { Assert.Equal((2, 0), await Run(null, "2026.11.23", pauseMs: 1200)); }
        finally { DownloadStore.YtDlpCheckRetry = retry; }
    }

    [Fact]
    public void Only_the_apps_own_copy_is_managed()
    {
        Assert.True(ToolInstaller.Manages(ToolInstaller.UserYtDlpPath));
        Assert.False(ToolInstaller.Manages("/opt/homebrew/bin/yt-dlp"));
        Assert.False(ToolInstaller.Manages(null));
    }
}
