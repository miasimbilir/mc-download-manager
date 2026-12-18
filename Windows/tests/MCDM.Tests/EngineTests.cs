using System.Security.Cryptography;
using Xunit;

namespace MCDM.Tests;

internal sealed record Fetched(Exception? Error, ProbeResult? Probe, long Received, SegmentInfo[] Segments, string Part, int Restarts);

internal static class Engine
{
    /// Runs one download to its end. `resume`: the parts an earlier run left in `part`.
    public static async Task<Fetched> Download(string url, int connections = 1, string? part = null,
        SegmentInfo[]? resume = null, long resumeTotal = -1, ProbeResult? validators = null)
    {
        part ??= Path.Combine(Setup.TempDir(), "file.part");
        var done = new TaskCompletionSource<Exception?>();
        ProbeResult? probe = null;
        long received = 0;
        SegmentInfo[] segs = [];
        var restarts = 0;
        var dl = new SegmentedDownloader(new SegmentedDownloader.Configuration
        {
            Url = new Uri(url), PartPath = part, SegmentCount = connections, MinSegmentSize = 64 * 1024,
            ResumeSegments = [.. resume ?? []], ResumeTotal = resumeTotal,
            ResumeETag = validators?.ETag, ResumeLastModified = validators?.LastModified,
        })
        {
            OnProbe = p => probe = p,
            OnProgress = (r, s) => { received = r; segs = s; },
            OnRestart = () => Interlocked.Increment(ref restarts),
            OnFinish = e => done.TrySetResult(e),
        };
        dl.Start();
        var error = await done.Task.WaitAsync(TimeSpan.FromSeconds(60));
        return new Fetched(error, probe, received, segs, part, restarts);
    }

    /// Starts a download on one connection, stops it part-way and returns the state a later resume starts from.
    public static async Task<Fetched> Interrupted(TestServer server, string path)
    {
        var part = Path.Combine(Setup.TempDir(), "file.part");
        long received = 0;
        SegmentInfo[] segs = [];
        ProbeResult? probe = null;
        var dl = new SegmentedDownloader(new SegmentedDownloader.Configuration { Url = new Uri(server.Url(path)), PartPath = part, SegmentCount = 1, MinSegmentSize = 64 * 1024 })
        {
            OnProbe = p => probe = p,
            OnProgress = (r, s) => { segs = s; Volatile.Write(ref received, r); },
        };
        dl.Start();
        await Setup.Until(() => Volatile.Read(ref received) > 300_000, what: "some progress");
        dl.Stop();
        await Task.Delay(300);
        return new Fetched(null, probe, Volatile.Read(ref received), segs, part, 0);
    }

    public static void AssertSame(byte[] expected, string path) =>
        Assert.Equal(Convert.ToHexString(SHA256.HashData(expected)), Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(path))));

    /// Where each Range request began, in the order the server got them.
    public static List<long> RangeStarts(TestServer server) =>
        [.. server.Requests.Where(q => q.Headers.ContainsKey("Range")).Select(q => long.Parse(q.Headers["Range"][6..].Split('-')[0]))];
}

/// A download on one connection (the user's setting, or a site remembered as taking no more) is retried and resumed
/// like one on several, when the server serves ranges.
public class OneConnectionTests
{
    [Fact]
    public async Task A_broken_connection_is_tried_again_from_where_it_stopped()
    {
        using var server = new TestServer(2 * 1024 * 1024) { DropFirst = 2 };
        var r = await Engine.Download(server.Url("/flaky"));
        Assert.Null(r.Error);
        Engine.AssertSame(server.Data, r.Part);
        Assert.True(r.Probe!.SupportsRanges);
        Assert.True(Assert.Single(r.Segments).IsDone);
        Assert.Equal(server.Data.Length, r.Received);
        // The probe, the file from its start, and after each of the two breaks the rest: never the start again.
        var starts = Engine.RangeStarts(server);
        Assert.Equal(4, starts.Count);
        Assert.Equal(0, starts[1]);
        Assert.True(starts[2] > 0 && starts[3] > starts[2], string.Join(", ", starts));
        Assert.DoesNotContain(server.Requests, q => !q.Headers.ContainsKey("Range"));
    }

    [Fact]
    public async Task A_stopped_download_goes_on_from_where_it_was_and_asks_for_the_same_file()
    {
        using var server = new TestServer(4 * 1024 * 1024) { ChunkDelayMs = 60 };
        var first = await Engine.Interrupted(server, "/etag");
        Assert.True(first.Probe!.SupportsRanges);
        var at = Assert.Single(first.Segments).Received;
        Assert.InRange(at, 300_000, server.Data.Length - 1);
        Assert.Equal(at, first.Received);
        Assert.True(File.Exists(first.Part));

        server.ChunkDelayMs = 0;
        var before = server.Requests.Count;
        var r = await Engine.Download(server.Url("/etag"), part: first.Part, resume: first.Segments, resumeTotal: server.Data.Length, validators: first.Probe);
        Assert.Null(r.Error);
        Assert.Equal(0, r.Restarts);
        Engine.AssertSame(server.Data, r.Part);
        // One request, for the rest only, and only if the file is still the one the first part came from.
        var later = Assert.Single(server.Requests.Skip(before));
        Assert.Equal($"bytes={at}-{server.Data.Length - 1}", later.Headers["Range"]);
        Assert.Equal("\"v1\"", later.Headers["If-Range"]);
    }

    [Fact]
    public async Task A_stopped_download_starts_over_when_the_file_on_the_server_has_changed()
    {
        using var server = new TestServer(4 * 1024 * 1024) { ChunkDelayMs = 60 };
        var first = await Engine.Interrupted(server, "/etag");
        Assert.Single(first.Segments);
        // Same size, other content: the rest of it appended to the old beginning would be a file that never existed.
        var replaced = new byte[server.Data.Length];
        new Random(11).NextBytes(replaced);
        server.Data = replaced;
        server.Version = 2;
        server.ChunkDelayMs = 0;
        var r = await Engine.Download(server.Url("/etag"), part: first.Part, resume: first.Segments, resumeTotal: replaced.Length, validators: first.Probe);
        Assert.Null(r.Error);
        Assert.Equal(1, r.Restarts);
        Engine.AssertSame(replaced, r.Part);
    }

    [Fact]
    public async Task A_stopped_download_starts_over_as_one_stream_when_the_server_answers_with_the_whole_file()
    {
        using var server = new TestServer(4 * 1024 * 1024) { ChunkDelayMs = 60 };
        var first = await Engine.Interrupted(server, "/slow");            // no ETag, no Last-Modified
        Assert.Single(first.Segments);
        server.ChunkDelayMs = 0;
        // The same file, from a server that has stopped taking Range requests: 200 and all of it.
        var r = await Engine.Download(server.Url("/norange"), part: first.Part, resume: first.Segments, resumeTotal: server.Data.Length);
        Assert.Null(r.Error);
        Engine.AssertSame(server.Data, r.Part);
        Assert.False(r.Probe!.SupportsRanges);
        Assert.Empty(r.Segments);
        Assert.Equal(server.Data.Length, r.Received);
    }

    [Fact]
    public async Task A_part_that_does_not_tell_the_size_of_the_file_is_not_taken_for_the_file()
    {
        using var server = new TestServer(900_000);
        var r = await Engine.Download(server.Url("/unknown-size"), connections: 8);
        Assert.Null(r.Error);
        Engine.AssertSame(server.Data, r.Part);
        // "bytes 0-0/*": the one byte's Content-Length is not the size. The plain stream reports the real one.
        Assert.False(r.Probe!.SupportsRanges);
        Assert.Equal(server.Data.Length, r.Probe.TotalBytes);
        Assert.Empty(r.Segments);
        Assert.Equal(server.Data.Length, r.Received);
    }

    [Fact]
    public async Task Parts_that_are_promised_and_never_sent_are_given_up_after_a_number_of_attempts()
    {
        using var server = new TestServer(900_000);
        var r = await Engine.Download(server.Url("/empty-parts"));
        Assert.NotNull(r.Error);
        Assert.Equal(0, r.Received);
        // The probe, the first request and its twelve repeats; not one more.
        Assert.Equal(14, server.Requests.Count);
        await Task.Delay(300);
        Assert.Equal(14, server.Requests.Count);
    }

    [Fact]
    public async Task A_paused_download_on_one_connection_goes_on_from_where_it_stopped()
    {
        using var server = new TestServer(4 * 1024 * 1024) { ChunkDelayMs = 60 };
        using var rig = new StoreTests.Rig(s => s.SegmentCount = 1);
        var item = rig.Add(server.Url("/slow"));
        await Setup.Until(() => item.ReceivedBytes > 400_000, what: "progress");
        rig.On(s => s.Pause(item.Id));
        await Task.Delay(300);
        var pausedAt = item.ReceivedBytes;
        Assert.InRange(pausedAt, 400_000, server.Data.Length - 1);
        Assert.True(item.SupportsRanges);           // what the download window shows as "resumable"
        Assert.Single(item.Segments);

        server.ChunkDelayMs = 0;
        var seen = server.Requests.Count;
        rig.On(s => s.Resume(item.Id));
        await rig.Wait(item, DownloadState.completed);
        Assert.Equal(server.Data, File.ReadAllBytes(item.FinalPath!));
        // No new probe, and nothing fetched twice.
        var later = Assert.Single(server.Requests.Skip(seen));
        Assert.Equal($"bytes={pausedAt}-{server.Data.Length - 1}", later.Headers["Range"]);
    }
}

/// A download that was redirected to a signed link goes back to the address it was started with when that link runs
/// out; one that has no other address to ask stops and says why.
public class ExpiredLinkTests
{
    /// The link the server hands out is valid until a response is cut short; the next one is the valid one from then on.
    private static TestServer Expiring(int size = 2 * 1024 * 1024, int cuts = 1)
    {
        var server = new TestServer(size) { DropFirst = cuts };
        server.OnCut = () => Interlocked.CompareExchange(ref server.Token, 2, 1);
        return server;
    }

    [Fact]
    public async Task A_signed_link_that_runs_out_is_asked_for_again_at_the_first_address()
    {
        using var server = Expiring();
        var r = await Engine.Download(server.Url("/link"));
        Assert.Null(r.Error);
        Assert.Equal(0, r.Restarts);
        Engine.AssertSame(server.Data, r.Part);
        Assert.Equal(1, server.Refused);
        // The first address was asked twice: by the probe, and for the rest once the link it led to was refused.
        Assert.Equal(2, server.Requests.Count(q => q.Path == "/link"));
        var last = server.Requests.Last();
        Assert.Equal("/signed?t=2", last.Path);
        Assert.True(long.Parse(last.Headers["Range"][6..].Split('-')[0]) > 0, "the rest only, not the file from its start");
    }

    [Fact]
    public async Task Connections_refused_at_the_same_time_all_go_back_to_the_first_address()
    {
        using var server = Expiring(cuts: 2);
        var r = await Engine.Download(server.Url("/link"), connections: 4);
        Assert.Null(r.Error);
        Assert.Equal(0, r.Restarts);
        Engine.AssertSame(server.Data, r.Part);
        Assert.True(server.Refused >= 1);
        Assert.True(server.Requests.Count(q => q.Path == "/link") >= 2);
    }

    [Fact]
    public async Task A_web_page_in_place_of_a_part_sends_the_download_back_as_well()
    {
        using var server = Expiring();
        server.ExpiredPage = true;
        var r = await Engine.Download(server.Url("/link"));
        Assert.Null(r.Error);
        Engine.AssertSame(server.Data, r.Part);
        Assert.Equal(1, server.Refused);
        Assert.Equal(2, server.Requests.Count(q => q.Path == "/link"));
    }

    [Theory]
    [InlineData(403, true)]
    [InlineData(410, true)]
    [InlineData(404, false)]
    public async Task A_link_with_no_other_address_to_ask_stops_and_says_why(int status, bool saysExpired)
    {
        using var server = Expiring();
        server.ExpiredStatus = status;
        // The signed link itself is all the app was given.
        var r = await Engine.Download(server.Url("/signed?t=1"));
        var e = Assert.IsType<HttpStatusError>(r.Error);
        Assert.Equal(status, e.Status);
        Assert.Equal(saysExpired, e.Message.Contains("expired"));
        Assert.Contains(status.ToString(System.Globalization.CultureInfo.InvariantCulture), e.Message);
        // What had arrived is kept, and reported, for a later attempt.
        Assert.InRange(Assert.Single(r.Segments).Received, 1, server.Data.Length - 1);
        Assert.Equal(server.Data.Length, new FileInfo(r.Part).Length);
        // The probe, the part that broke, the refusal: no further attempts.
        Assert.Equal(3, server.Requests.Count);
        await Task.Delay(300);
        Assert.Equal(3, server.Requests.Count);
    }

    [Fact]
    public async Task Going_back_to_the_first_address_happens_once_not_for_ever()
    {
        using var server = Expiring();
        server.Issued = 1;              // the site keeps handing out the link that has run out
        var r = await Engine.Download(server.Url("/link"));
        var e = Assert.IsType<HttpStatusError>(r.Error);
        Assert.Equal(403, e.Status);
        Assert.Contains("expired", e.Message);
        Assert.InRange(Assert.Single(r.Segments).Received, 1, server.Data.Length - 1);
        Assert.Equal(2, server.Requests.Count(q => q.Path == "/link"));
        Assert.Equal(2, server.Refused);
        await Task.Delay(300);
        Assert.Equal(6, server.Requests.Count);
    }

    [Fact]
    public async Task A_download_that_starts_over_asks_at_the_first_address_again()
    {
        using var server = new TestServer(2 * 1024 * 1024) { DropFirst = 1 };
        var replaced = new byte[3 * 1024 * 1024];
        new Random(13).NextBytes(replaced);
        // The file is replaced by a longer one while the first is coming in; the link stays valid.
        server.OnCut = () => server.Data = replaced;
        var r = await Engine.Download(server.Url("/link"));
        Assert.Null(r.Error);
        Assert.Equal(1, r.Restarts);
        Engine.AssertSame(replaced, r.Part);
        Assert.Equal(0, server.Refused);
        Assert.Equal(2, server.Requests.Count(q => q.Path == "/link"));
    }

    [Fact]
    public async Task The_list_gets_a_download_from_a_lasting_address_through_a_link_that_runs_out()
    {
        using var server = Expiring();
        using var rig = new StoreTests.Rig(s => s.SegmentCount = 1);
        var item = rig.Add(server.Url("/link"));
        await rig.Wait(item, DownloadState.completed);
        Assert.Equal(server.Data, File.ReadAllBytes(item.FinalPath!));
        Assert.Equal(1, server.Refused);
        Assert.Null(item.Note);                     // nothing was downloaded twice
    }

    [Fact]
    public async Task The_list_says_that_the_link_has_expired_and_keeps_what_was_downloaded()
    {
        using var server = Expiring();
        using var rig = new StoreTests.Rig(s => s.SegmentCount = 1);
        var item = rig.Add(server.Url("/signed?t=1"));
        await rig.Wait(item, DownloadState.failed);
        Assert.Equal(403, item.LastHttpStatus);
        Assert.Contains("expired", item.ErrorMessage);
        Assert.InRange(item.ReceivedBytes, 1, server.Data.Length - 1);
        Assert.Single(item.Segments);
        Assert.True(File.Exists(item.PartPath));
        // It is not tried again by itself.
        await Task.Delay(300);
        Assert.Equal(1, server.Refused);
    }
}

public class PartAnswerTests
{
    [Theory]
    [InlineData(1, "/wrong-start")]
    [InlineData(4, "/wrong-start")]
    public async Task A_part_that_begins_elsewhere_than_asked_is_not_written_and_is_asked_for_again(int connections, string path)
    {
        using var server = new TestServer(900_000);
        var r = await Engine.Download(server.Url(path), connections);
        Assert.Null(r.Error);
        Assert.True(server.WrongStartOnce < 0);       // the wrong part was really sent
        Engine.AssertSame(server.Data, r.Part);
    }

    [Fact]
    public async Task A_file_made_on_request_with_another_size_each_time_is_fetched_the_plain_way()
    {
        using var server = new TestServer(300_000);
        var r = await Engine.Download(server.Url("/changing"));
        Assert.Null(r.Error);
        Engine.AssertSame(server.Data, r.Part);
    }
}
