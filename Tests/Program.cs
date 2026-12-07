using System.Net;
using System.Security.Cryptography;
using NetVid;

static void Check(bool condition, string failure)
{
    if (!condition) throw new Exception(failure);
}

var video = Search.Link("https://www.youtube.com/watch?v=demo")!;
var other = Search.Link("https://youtu.be/other")!;
Check(video is not null, "video link");
Check(Search.Link("https://youtube.com.evil.test/watch?v=a") is null, "foreign host");
Check(Search.Link("https://www.youtube.com/redirect?q=https://example.com") is null, "open redirect");
Check(Uri.UnescapeDataString(Search.Google("שיעור").Query).Contains("שיעור site:youtube.com"), "Hebrew query");

const string html = """
    <a href="/url?q=https%3A%2F%2Fwww.youtube.com%2Fwatch%3Fv%3Ddemo"><h3>כותרת &amp; טקסט</h3></a>
    <div class="VwiC3b">תיאור</div>
    <a href="https://youtu.be/demo"><h3>כפילות</h3></a>
    <a href="https://www.youtube.com/playlist?list=demo"><h3>רשימה</h3></a>
    <a href="https://www.youtube.com/@demo"><h3>ערוץ</h3></a>
    """;
using var http = new HttpClient(new FakeHttp(html));
var calls = new List<Uri>();
var jobs = new Jobs((job, _) => { calls.Add(job.Url); return Task.CompletedTask; });
var context = new PumpContext();
SynchronizationContext.SetSynchronizationContext(context);
try
{
    var initial = jobs.Add(new(video!, new("תיקייה")));
    var cancelled = jobs.Add(new(other, new("תיקייה")));
    var search = Search.Find(http, "שיעור", 0, CancellationToken.None);
    context.Drain();
    Check(search.IsCompletedSuccessfully, "search must complete with engine still pending");
    var found = search.Result;
    Check(found.Count == 3 && found[0].Title == "כותרת & טקסט" && found[0].Description == "תיאור", "result extraction, playlist/channel and deduplication");
    Check(calls.Count == 0 && !initial.Started, "download waits");
    jobs.Cancel(cancelled);
    jobs.Ready();
    context.Drain();
    Check(calls.SequenceEqual([video]), "automatic start and cancelled job omitted");
    jobs.Ready();
    context.Drain();
    Check(calls.Count == 1, "readiness does not duplicate download");
    var failedEngineQueue = new Jobs((_, _) => throw new Exception("queue unexpectedly ran"));
    var waiting = failedEngineQueue.Add(new(video!, new("חדש")));
    var nextSearch = Search.Find(http, "another search", 20, CancellationToken.None);
    context.Drain();
    Check(nextSearch.IsCompletedSuccessfully && !waiting.Started, "search and queue remain usable without engine");
    failedEngineQueue.CancelAll();

    var running = new Jobs(async (_, token) =>
    {
        try { await Task.Delay(Timeout.Infinite, token); }
        catch (OperationCanceledException) { calls.Add(other); }
    });
    var active = running.Add(new(other, new("תיקייה")));
    running.Ready();
    context.Drain();
    running.Cancel(active);
    context.Drain();
    Check(calls.Last() == other, "cancellation reaches running job");
}
finally { SynchronizationContext.SetSynchronizationContext(null); }
try { Search.Parse("<form id='captcha'>"); throw new Exception("CAPTCHA accepted"); }
catch (InvalidDataException) { }
var report = new Report();
report.Read("ERROR: unable to download webpage: HTTP Error 418: I'm a teapot");
report.Read("DONE|demo");
report.Read("ERROR: SSL certificate verify failed");
Check(report.Blocked == 1 && report.Completed == 1 && report.Failed == 1 && report.Problem.Contains("תעודת"), "418 continuation and certificate diagnostic");

var path = Path.Combine(Path.GetTempPath(), "NetVid-tests-" + Guid.NewGuid().ToString("N"));
Directory.CreateDirectory(path);
try
{
    var engine = new EngineSetup(http, path);
    var target = Path.Combine(path, "רכיב.exe");
    var sha = Convert.ToHexString(SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(html)));
    var asset = new EngineSetup.Asset("fixture", "https://github.com/example/example/file", "sha256:" + sha);
    await engine.Fetch(asset, target, CancellationToken.None);
    Check(File.ReadAllText(target) == html, "verified asset committed");
    try
    {
        await engine.Fetch(asset with { Digest = "sha256:" + new string('0', 64) }, target, CancellationToken.None);
        throw new Exception("corrupt download accepted");
    }
    catch (InvalidDataException) { }
    Check(File.ReadAllText(target) == html && Directory.GetFiles(path).Length == 1, "existing asset survives bad update");
}
finally { Directory.Delete(path, true); }

Console.WriteLine("PASS: startup queue, search before engine readiness, cancellation, 418, and asset verification.");

sealed class FakeHttp(string html) : HttpMessageHandler
{
    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token) =>
        Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { RequestMessage = request, Content = new StringContent(html) });
}

sealed class PumpContext : SynchronizationContext
{
    private readonly Queue<(SendOrPostCallback Callback, object? State)> queue = new();
    public override void Post(SendOrPostCallback callback, object? state) => queue.Enqueue((callback, state));
    public void Drain()
    {
        while (queue.TryDequeue(out var next)) next.Callback(next.State);
    }
}
