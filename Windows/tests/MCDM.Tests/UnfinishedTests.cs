using System.Text.Json;
using Xunit;

namespace MCDM.Tests;

/// Unfinished downloads must survive what goes wrong around them: a list file that cannot be read, a disk that is
/// not plugged in, a power failure. And a finished one does not keep the cookies it was fetched with.
public class UnfinishedTests
{
    /// Saves the list and returns what the file now says of one download.
    private static JsonElement Saved(StoreTests.Rig rig, Guid id)
    {
        rig.On(s => s.Save());
        using var doc = JsonDocument.Parse(File.ReadAllText(rig.StoreFile));
        return doc.RootElement.EnumerateArray().Single(e => e.GetProperty("Id").GetGuid() == id).Clone();
    }

    /// The last flush report of a stopped download has arrived: the list on the disk says what the row says.
    private static Task Settled(StoreTests.Rig rig, DownloadItem item) =>
        Setup.Until(() => item.ReceivedBytes > 0 && Saved(rig, item.Id).GetProperty("ReceivedBytes").GetInt64() == item.ReceivedBytes,
            15, "the last flush report");

    private static string[] SetAside(StoreTests.Rig rig) => Directory.GetFiles(rig.Dir, "downloads.json.unread-*");

    // ---- The list file (downloads.json) ----

    [Fact]
    public async Task The_list_before_the_last_save_is_kept_as_a_backup_and_no_half_written_file_is_left()
    {
        using var rig = new StoreTests.Rig(s => s.AutoStart = false);
        var first = rig.Add("http://127.0.0.1:9/one.zip");
        rig.On(s => s.Save());
        await Task.Delay(700);                              // the save that follows every change has run as well
        var second = rig.Add("http://127.0.0.1:9/two.zip");
        rig.On(s => s.Save());
        var list = File.ReadAllText(rig.StoreFile);
        var backup = File.ReadAllText(rig.StoreFile + ".bak");
        Assert.Contains(first.Id.ToString(), list);
        Assert.Contains(second.Id.ToString(), list);
        Assert.Contains(first.Id.ToString(), backup);
        Assert.DoesNotContain(second.Id.ToString(), backup);
        Assert.Equal(1, JsonDocument.Parse(backup).RootElement.GetArrayLength());       // a whole list, not a piece of one
        Assert.False(File.Exists(rig.StoreFile + ".tmp"));
    }

    [Fact]
    public async Task A_damaged_list_is_set_aside_the_backup_brings_the_downloads_back_and_no_part_file_is_deleted()
    {
        var rig = new StoreTests.Rig(s => s.AutoStart = false);
        var first = rig.Add("http://127.0.0.1:9/one.zip");
        var second = rig.Add("http://127.0.0.1:9/two.zip");
        await Task.Delay(700);                              // the save that follows every change has run: none comes later
        rig.On(s => s.Save());
        rig.On(s => s.Save());                              // the backup has both as well
        File.WriteAllBytes(first.PartPath, new byte[10]);
        File.WriteAllBytes(second.PartPath, new byte[10]);
        rig.Dispose();
        await Task.Delay(1200);                             // the save closing asks for has run (see the test below)
        // What a power failure can leave of a file that was being written: its length, and zeros.
        File.WriteAllBytes(rig.StoreFile, new byte[300]);

        rig.Open();
        Assert.Equal(new[] { second.Id, first.Id }, rig.On(s => s.Items.Select(i => i.Id).ToArray()));
        Assert.True(File.Exists(first.PartPath));
        Assert.True(File.Exists(second.PartPath));
        var aside = Assert.Single(SetAside(rig));
        Assert.Equal(new byte[300], File.ReadAllBytes(aside));                  // the damaged file itself is kept
        // Written again by itself, without waiting for a change: until then the backup was the only copy.
        await Setup.Until(() => File.Exists(rig.StoreFile), 5, "the list written back");
        Assert.Equal(2, JsonDocument.Parse(File.ReadAllText(rig.StoreFile)).RootElement.GetArrayLength());

        // A part file with no row is left alone as long as that set-aside list is recent: it may belong to a
        // download the backup did not have yet.
        var orphan = Path.Combine(rig.Settings.DownloadDirectory, $".dm-{Guid.NewGuid()}.part");
        File.WriteAllBytes(orphan, new byte[10]);
        rig.Dispose();
        rig.Open();
        Assert.True(File.Exists(orphan));
        rig.Dispose();
        // A month on (the name says when it was set aside) such leftovers are cleared away again, as they always were.
        File.Move(aside, rig.StoreFile + ".unread-20200101-000000");
        rig.Open();
        Assert.False(File.Exists(orphan));
        Assert.True(File.Exists(first.PartPath));
        Assert.True(File.Exists(second.PartPath));
        rig.Dispose();
    }

    [Fact]
    public async Task A_list_that_cannot_be_opened_is_not_written_over_and_its_downloads_come_once_it_can()
    {
        var rig = new StoreTests.Rig(s => s.AutoStart = false);
        var old = rig.Add("http://127.0.0.1:9/old.zip");
        File.WriteAllBytes(old.PartPath, new byte[10]);
        rig.Dispose();
        // Closing pauses the row, which asks for one more save half a second later. Here the app does not end with it:
        // run while the list is held below, that save would put a new, unlocked file in its place.
        await Task.Delay(1200);
        File.Delete(rig.StoreFile + ".bak");                // the worst case: no backup to fall back on
        var before = File.ReadAllBytes(rig.StoreFile);

        DownloadItem added;
        // Another program (a virus scanner, a backup) has the list open when the app starts.
        using (new FileStream(rig.StoreFile, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
        {
            rig.Open();                                     // asks for about a second, then starts without it
            Assert.Empty(rig.On(s => s.Items.ToList()));
            added = rig.Add("http://127.0.0.1:9/new.zip");
            rig.On(s => s.Save());
            await Task.Delay(700);                          // the save that follows every change, too
            Assert.True(File.Exists(old.PartPath));
        }
        Assert.Equal(before, File.ReadAllBytes(rig.StoreFile));     // nothing was written over the list that was not read

        rig.On(s => s.Save());                              // the first save after it can be read (or the next 2 s tick)
        var ids = rig.On(s => s.Items.Select(i => i.Id).ToList());
        Assert.Contains(old.Id, ids);
        Assert.Contains(added.Id, ids);
        Assert.True(File.Exists(old.PartPath));
        var list = File.ReadAllText(rig.StoreFile);
        Assert.Contains(old.Id.ToString(), list);
        Assert.Contains(added.Id.ToString(), list);
        Assert.Empty(SetAside(rig));
        rig.Dispose();
    }

    [Fact]
    public void Lists_set_aside_more_than_a_month_ago_are_deleted_and_newer_ones_kept()
    {
        var rig = new StoreTests.Rig();
        rig.Dispose();
        var old = rig.StoreFile + ".unread-" + DateTime.Now.AddDays(-40).ToString("yyyyMMdd-HHmmss");
        var recent = rig.StoreFile + ".unread-" + DateTime.Now.AddDays(-2).ToString("yyyyMMdd-HHmmss");
        File.WriteAllText(old, "[]");
        File.WriteAllText(recent, "[]");
        rig.Open();
        Assert.False(File.Exists(old));
        Assert.True(File.Exists(recent));
        rig.Dispose();
    }

    // ---- A disk that is not there ----

    [Fact]
    public async Task Resume_with_the_disk_missing_keeps_what_was_downloaded_and_says_so()
    {
        using var server = new TestServer(4 * 1024 * 1024) { ChunkDelayMs = 60 };
        using var rig = new StoreTests.Rig(s => s.SegmentCount = 4);
        var item = rig.Add(server.Url("/slow"));
        await Setup.Until(() => item.ReceivedBytes > 400_000, what: "progress");
        rig.On(s => s.Pause(item.Id));
        await Settled(rig, item);
        var pausedAt = item.ReceivedBytes;
        var parts = item.Segments.ToArray();
        var seen = server.Requests.Count;

        // The external disk is unplugged: its files are not to be found, nor is the disk.
        var away = item.PartPath + ".away";
        File.Move(item.PartPath, away);
        DownloadStore.RootExists = _ => false;
        try
        {
            rig.On(s => s.Resume(item.Id));
            Assert.Equal(DownloadState.failed, item.State);
            Assert.Contains("was not found: " + Path.GetPathRoot(item.PartPath), item.ErrorMessage);
            Assert.Equal(pausedAt, item.ReceivedBytes);
            Assert.Equal(parts, item.Segments.ToArray());
            await Task.Delay(300);
            Assert.Equal(seen, server.Requests.Count);      // and nothing was started
            Assert.Equal(pausedAt, Saved(rig, item.Id).GetProperty("ReceivedBytes").GetInt64());
        }
        finally
        {
            DownloadStore.RootExists = Directory.Exists;
        }

        // Plugged in again: the download goes on from where it was.
        File.Move(away, item.PartPath);
        server.ChunkDelayMs = 0;
        rig.On(s => s.Resume(item.Id));
        await rig.Wait(item, DownloadState.completed);
        Assert.Equal(server.Data, File.ReadAllBytes(item.FinalPath!));
        Assert.DoesNotContain(server.Requests.Skip(seen), q => q.Headers["Range"].StartsWith("bytes=0-"));
    }

    [Fact]
    public async Task A_download_whose_disk_went_away_under_it_goes_on_from_what_had_been_flushed()
    {
        var interval = SegmentedDownloader.FlushInterval;
        SegmentedDownloader.FlushInterval = TimeSpan.FromHours(1);      // nothing has been flushed yet when the disk goes
        try
        {
            using var server = new TestServer(4 * 1024 * 1024) { ChunkDelayMs = 60 };
            using var rig = new StoreTests.Rig(s => s.SegmentCount = 4);
            var item = rig.Add(server.Url("/slow"));
            await Setup.Until(() => item.ReceivedBytes > 400_000, what: "progress");
            // The disk is pulled out while it downloads: the part file cannot be flushed when the download stops,
            // and what was still in the system's write cache never arrives on it.
            var away = item.PartPath + ".away";
            File.Move(item.PartPath, away);
            rig.On(s => s.Pause(item.Id));
            await Task.Delay(600);
            Assert.True(item.ReceivedBytes > 400_000);
            Assert.Equal(0, Saved(rig, item.Id).GetProperty("ReceivedBytes").GetInt64());

            // Plugged in again. The row's count cannot be trusted; nothing had been flushed, so it starts over (with
            // a new question to the server) instead of finishing the file around bytes that are not there.
            File.Move(away, item.PartPath);
            var seen = server.Requests.Count;
            server.ChunkDelayMs = 0;
            rig.On(s => s.Resume(item.Id));
            await rig.Wait(item, DownloadState.completed);
            Assert.Equal(server.Data, File.ReadAllBytes(item.FinalPath!));
            Assert.Contains(server.Requests.Skip(seen), q => q.Headers.GetValueOrDefault("Range") == "bytes=0-0");
        }
        finally
        {
            SegmentedDownloader.FlushInterval = interval;
        }
    }

    [Fact]
    public async Task A_resume_that_ends_before_its_first_answer_still_reports_the_parts_it_started_from()
    {
        // A Google Drive link is asked about before the parts are picked up again. When that request failed (no
        // network), the state reported at the end was "nothing yet", and the row lost its parts. Stopped before it is
        // started, the request ends at once without a connection being made: the same path, with no network needed.
        var part = Path.Combine(Setup.TempDir(), "file.part");
        File.WriteAllBytes(part, new byte[600_000]);
        SegmentInfo[] segs = [new(0, 299_999, 100_000), new(300_000, 599_999, 50_000)];
        var reported = new TaskCompletionSource<(long Received, SegmentInfo[] Segments)>();
        var dl = new SegmentedDownloader(new SegmentedDownloader.Configuration
        {
            Url = new Uri("https://drive.google.com/uc?export=download&id=1AbC"), PartPath = part,
            ResumeSegments = [.. segs], ResumeTotal = 600_000,
        })
        {
            OnProgress = (r, s) => reported.TrySetResult((r, s)),
        };
        dl.Stop();
        dl.Start();
        var last = await reported.Task.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Equal(150_000, last.Received);
        Assert.Equal(segs, last.Segments);
    }

    // ---- A power failure ----

    [Fact]
    public async Task The_list_says_no_more_of_a_download_than_has_been_flushed_to_the_disk()
    {
        var interval = SegmentedDownloader.FlushInterval;
        SegmentedDownloader.FlushInterval = TimeSpan.FromHours(1);      // nothing is flushed until the download stops
        try
        {
            using var server = new TestServer(4 * 1024 * 1024) { ChunkDelayMs = 60 };
            using var rig = new StoreTests.Rig(s => s.SegmentCount = 4);
            var item = rig.Add(server.Url("/slow"));
            await Setup.Until(() => item.ReceivedBytes > 400_000, what: "progress");
            // What has arrived is in the system's write cache, for all anyone knows. After a power failure now the
            // part file would hold zeros there: the list must not say those bytes are in.
            var saved = Saved(rig, item.Id);
            Assert.Equal(0, saved.GetProperty("ReceivedBytes").GetInt64());
            Assert.Equal(0, saved.GetProperty("Segments").GetArrayLength());
            Assert.Equal("downloading", saved.GetProperty("State").GetString());
            // The row itself goes on showing what has arrived.
            Assert.True(item.ReceivedBytes > 400_000);
            Assert.True(item.Segments.Count >= 4);

            // Pausing flushes the part file; from then on the list says all of it.
            rig.On(s => s.Pause(item.Id));
            await Settled(rig, item);
            saved = Saved(rig, item.Id);
            Assert.Equal(item.Segments.Count, saved.GetProperty("Segments").GetArrayLength());
            Assert.Equal(item.Segments.Sum(s => s.Received), saved.GetProperty("Segments").EnumerateArray().Sum(s => s.GetProperty("Received").GetInt64()));

            server.ChunkDelayMs = 0;
            rig.On(s => s.Resume(item.Id));
            await rig.Wait(item, DownloadState.completed);
            Assert.Equal(server.Data, File.ReadAllBytes(item.FinalPath!));
            Assert.Equal(item.TotalBytes, Saved(rig, item.Id).GetProperty("ReceivedBytes").GetInt64());
        }
        finally
        {
            SegmentedDownloader.FlushInterval = interval;
        }
    }

    [Fact]
    public async Task The_part_file_is_flushed_while_it_downloads_and_once_more_before_the_download_is_reported_finished()
    {
        var interval = SegmentedDownloader.FlushInterval;
        SegmentedDownloader.FlushInterval = TimeSpan.FromMilliseconds(100);
        try
        {
            using var server = new TestServer(8 * 1024 * 1024) { ChunkDelayMs = 60 };       // about two seconds
            var part = Path.Combine(Setup.TempDir(), "file.part");
            var reports = new List<long>();
            long lastBeforeFinish = -1;
            var ahead = false;
            var done = new TaskCompletionSource<Exception?>();
            var dl = new SegmentedDownloader(new SegmentedDownloader.Configuration
            {
                Url = new Uri(server.Url("/slow")), PartPath = part, SegmentCount = 4, MinSegmentSize = 64 * 1024,
            })
            {
                OnFlushed = (r, s) =>
                {
                    lock (reports)
                    {
                        reports.Add(r);
                        if (r != s.Sum(x => x.Received)) ahead = true;
                    }
                },
                OnFinish = e =>
                {
                    lock (reports) lastBeforeFinish = reports.Count > 0 ? reports[^1] : -1;
                    done.TrySetResult(e);
                },
            };
            dl.Start();
            Assert.Null(await done.Task.WaitAsync(TimeSpan.FromSeconds(30)));
            lock (reports)
            {
                Assert.True(reports.Count >= 3, $"{reports.Count} flush reports");
                Assert.Contains(reports, r => r > 0 && r < server.Data.Length);         // on the way…
                Assert.Equal(reports.OrderBy(r => r).ToList(), reports);                 // …never going backwards…
                Assert.False(ahead);                                                     // (each one the sum of its parts)
                Assert.Equal(server.Data.Length, lastBeforeFinish);                      // …and all of it before "finished"
            }
            Assert.Equal(server.Data, File.ReadAllBytes(part));
        }
        finally
        {
            SegmentedDownloader.FlushInterval = interval;
        }
    }

    [Fact]
    public async Task A_part_file_of_the_wrong_length_is_not_resumed_into()
    {
        using var server = new TestServer(4 * 1024 * 1024) { ChunkDelayMs = 60 };
        var rig = new StoreTests.Rig(s => s.SegmentCount = 4);
        var item = rig.Add(server.Url("/slow"));
        await Setup.Until(() => item.ReceivedBytes > 400_000, what: "progress");
        rig.On(s => s.Pause(item.Id));
        await Task.Delay(700);
        rig.Dispose();

        // What a power failure or a disk check can leave: the part file cut short, while the list still says how
        // much of each part had arrived. Going on from there would finish the file around a hole.
        using (var f = new FileStream(item.PartPath, FileMode.Open, FileAccess.Write, FileShare.ReadWrite))
            f.SetLength(1024 * 1024);
        server.ChunkDelayMs = 0;
        rig.Open();
        var restored = rig.On(s => s.Items.Single());
        Assert.True(restored.ReceivedBytes > 400_000);
        Assert.Equal(4, restored.Segments.Count);
        rig.On(s => s.Resume(restored.Id));
        await rig.Wait(restored, DownloadState.completed);
        Assert.Equal(server.Data, File.ReadAllBytes(restored.FinalPath!));
        Assert.Contains("downloaded again from the start", restored.Note);
        rig.Dispose();
    }

    // ---- Cookies ----

    [Fact]
    public async Task A_finished_download_forgets_the_cookies_it_was_fetched_with()
    {
        using var server = new TestServer(8 * 1024 * 1024) { ChunkDelayMs = 60 };       // about two seconds, unless hurried
        using var rig = new StoreTests.Rig(s => s.SegmentCount = 4);
        var item = rig.On(s => s.Add(new NewDownloadRequest(new Uri(server.Url("/slow")))
        {
            CookieHeader = "session=TOPSECRET",
            Referer = server.Url("/page"),
            ExtraHeaders = new(StringComparer.OrdinalIgnoreCase) { ["Authorization"] = "Bearer TOPSECRET" },
        }));
        await Setup.Until(() => item.ReceivedBytes > 0, what: "progress");
        // While it is needed (a resume has to sign in again) it is kept, in the list too.
        Assert.Equal("session=TOPSECRET", item.Headers["Cookie"]);
        rig.On(s => s.Save());
        Assert.Contains("TOPSECRET", File.ReadAllText(rig.StoreFile));

        server.ChunkDelayMs = 0;
        await rig.Wait(item, DownloadState.completed);
        Assert.Contains(server.Requests, q => q.Headers.GetValueOrDefault("Cookie") == "session=TOPSECRET");
        Assert.False(item.Headers.ContainsKey("Cookie"));
        Assert.False(item.Headers.ContainsKey("Authorization"));
        Assert.Equal(server.Url("/page"), item.Referer);    // where it came from is no sign-in, and stays
        rig.On(s => s.Save());
        Assert.DoesNotContain("TOPSECRET", File.ReadAllText(rig.StoreFile));
        Assert.DoesNotContain("TOPSECRET", File.ReadAllText(rig.StoreFile + ".bak"));     // nor in the list from before
    }

    [Fact]
    public async Task A_finished_video_takes_its_cookie_file_with_it()
    {
        if (OperatingSystem.IsWindows()) return;        // the stand-in yt-dlp is a shell script
        var dir = Setup.TempDir();
        var fake = Path.Combine(dir, "yt-dlp");
        File.WriteAllText(fake, $$"""
            #!/bin/sh
            for a in "$@"; do case "$a" in *merged-*) grep -q TOPSECRET "$a" && touch '{{dir}}/saw-cookies';; esac; done
            out='{{dir}}/dl/clip.mp4'
            mkdir -p '{{dir}}/dl'
            echo "[download] Destination: $out"
            printf 'video' > "$out"
            echo "$out"
            """.Replace("\r\n", "\n"));
        File.SetUnixFileMode(fake, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        using var rig = new StoreTests.Rig(s => { s.YtdlpPath = fake; s.AskVideoQuality = false; });
        var item = rig.On(s => s.Add(new NewDownloadRequest(new Uri("https://video.example/watch/1"))
        {
            Kind = DownloadKind.video,
            Cookies = [new BrowserCookie("SID", "TOPSECRET", ".video.example", "/", true, 1893456000)],
        }));
        var cookies = Path.Combine(AppPaths.CookiesDir, item.Id + ".txt");
        await rig.Wait(item, DownloadState.completed);
        Assert.True(File.Exists(Path.Combine(dir, "saw-cookies")));     // yt-dlp got them while it ran
        Assert.Null(item.CookieFile);
        Assert.False(File.Exists(cookies));
    }

    [Fact]
    public async Task A_list_from_an_earlier_version_loses_the_cookies_of_its_finished_downloads_when_it_is_read()
    {
        var dir = Setup.TempDir();
        Directory.CreateDirectory(AppPaths.CookiesDir);
        var ofFinished = Path.Combine(AppPaths.CookiesDir, Guid.NewGuid() + ".txt");
        var ofUnfinished = Path.Combine(AppPaths.CookiesDir, Guid.NewGuid() + ".txt");
        var elsewhere = Path.Combine(dir, "something-else.txt");
        foreach (var f in new[] { ofFinished, ofUnfinished, elsewhere }) File.WriteAllText(f, "x");
        DownloadItem[] items =
        [
            new()
            {
                Url = "https://a.example/done.mp4", FileName = "done.mp4", Directory = dir, Kind = DownloadKind.video, State = DownloadState.completed,
                CookieFile = ofFinished, Headers = new() { ["Cookie"] = "s=SECRET1", ["Referer"] = "https://a.example/" },
            },
            new()
            {
                Url = "https://a.example/half.zip", FileName = "half.zip", Directory = dir, State = DownloadState.paused,
                CookieFile = ofUnfinished, Headers = new() { ["Cookie"] = "s=SECRET2" },
            },
            new() { Url = "https://a.example/other.mp4", FileName = "other.mp4", Directory = dir, State = DownloadState.completed, CookieFile = elsewhere },
        ];
        var file = Path.Combine(dir, "downloads.json");
        File.WriteAllText(file, JsonSerializer.Serialize(items));
        var settings = AppSettings.Load(Path.Combine(dir, "settings.json"));
        settings.DownloadDirectory = Path.Combine(dir, "dl");
        var store = await MainThread.Run(() => new DownloadStore(settings, file));
        try
        {
            var (finished, unfinished, other) = (store.Items[0], store.Items[1], store.Items[2]);
            Assert.False(finished.Headers.ContainsKey("Cookie"));
            Assert.Equal("https://a.example/", finished.Referer);
            Assert.Null(finished.CookieFile);
            Assert.False(File.Exists(ofFinished));
            // An unfinished one still needs them.
            Assert.Equal("s=SECRET2", unfinished.Headers["Cookie"]);
            Assert.Equal(ofUnfinished, unfinished.CookieFile);
            Assert.True(File.Exists(ofUnfinished));
            // A path in the list that does not lead into the app's cookies folder is forgotten, never deleted.
            Assert.Null(other.CookieFile);
            Assert.True(File.Exists(elsewhere));
            await MainThread.Run(store.Save);
            Assert.DoesNotContain("SECRET1", File.ReadAllText(file));
            Assert.DoesNotContain("SECRET1", File.ReadAllText(file + ".bak"));
            Assert.Contains("SECRET2", File.ReadAllText(file));
        }
        finally
        {
            await MainThread.Run(store.Shutdown);
            File.Delete(ofUnfinished);
        }
    }

    // ---- Windows ending the session ----

    [Fact]
    public async Task When_Windows_asks_to_end_the_session_the_list_is_saved_paused_and_a_cancelled_shutdown_resumes_it()
    {
        using var server = new TestServer(3 * 1024 * 1024) { ChunkDelayMs = 30 };
        using var rig = new StoreTests.Rig(s => s.SegmentCount = 1);
        var mine = rig.Add(server.Url("/slow?mine"));
        await Setup.Until(() => mine.ReceivedBytes > 0, what: "progress");
        rig.On(s => s.Pause(mine.Id));                      // paused by the user before: stays paused
        var running = rig.Add(server.Url("/slow?running"));
        await Setup.Until(() => running.ReceivedBytes > 0, what: "progress");

        rig.On(s => s.SuspendForSessionEnd());
        Assert.Equal(DownloadState.paused, running.State);
        await Settled(rig, running);                        // what the list says is on the disk
        Assert.Equal("paused", Saved(rig, running.Id).GetProperty("State").GetString());

        server.ChunkDelayMs = 0;
        rig.On(s => s.ResumeAfterSessionEnd());             // another app stopped the shutdown
        await rig.Wait(running, DownloadState.completed);
        Assert.Equal(server.Data, File.ReadAllBytes(running.FinalPath!));
        Assert.Equal(DownloadState.paused, mine.State);
    }
}
