using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net;
using System.Net.Security;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using NetVid;

Console.OutputEncoding = Encoding.UTF8;
const string sample = "https://www.youtube.com/watch?v=BaW_jenozKc";
Console.WriteLine("NetVid Diagnostics 1.0");
Console.WriteLine("Checks Google, connection and certificates, component downloads, and YouTube metadata.");
Console.WriteLine("No media, account data, or report is uploaded. Components are checked in temporary storage.");
var interactive = !Console.IsInputRedirected && !args.Contains("--auto", StringComparer.Ordinal);
Uri video = new(sample);
var sampleUsed = true;
if (interactive)
{
    while (true)
    {
        Console.Write("Paste a YouTube video link that opens in your browser, or press Enter to use the sample: ");
        var raw = Console.ReadLine()?.Trim();
        if (string.IsNullOrEmpty(raw)) break;
        var parsed = Search.Link(raw);
        if (parsed is not null && (parsed.Host == "youtu.be" || parsed.AbsolutePath == "/watch" ||
            parsed.AbsolutePath.StartsWith("/shorts/", StringComparison.Ordinal)))
        {
            video = parsed;
            sampleUsed = false;
            break;
        }
        Console.WriteLine("Enter an HTTPS link to a single YouTube video.");
    }
}

var lines = new ConcurrentQueue<string>();
void Log(string entry) => lines.Enqueue(entry);
Log("NetVid Diagnostics 1.0 | " + DateTimeOffset.UtcNow.ToString("u"));
Log($"OS: {RuntimeInformation.OSDescription.Trim()} | architecture: {RuntimeInformation.OSArchitecture}");
Log($"Test video: {(sampleUsed ? "built-in sample (may be filtered)" : "user-selected (URL omitted)")}");
Log("The report excludes typed URLs, video titles, HTTP bodies, addresses, and personal file paths.");
InspectInstallation(Log);

using var http = Client("NetVid/0.1", Log);
using var google = Client("Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 Chrome/131.0.0.0 Safari/537.36", Log);
google.DefaultRequestHeaders.Accept.ParseAdd("text/html");
google.DefaultRequestHeaders.AcceptLanguage.ParseAdd("he,en;q=0.8");
google.MaxResponseContentBufferSize = 8 * 1024 * 1024;
var googleUrl = Search.Google("שיעורי תורה");
try { Log($"Google system proxy selected: {!HttpClient.DefaultProxy.IsBypassed(googleUrl)}"); }
catch (Exception error) { Log($"Google proxy check: {ErrorName(error)}"); }

Console.WriteLine("[1/3] Google and YouTube reachability...");
await Task.WhenAll(CheckGoogle(google, googleUrl, Log), CheckYouTube(http, video, Log));
Console.WriteLine("[2/3] Downloading and verifying the official components (may take a few minutes)...");
var scratch = Path.Combine(Path.GetTempPath(), $"NetVid-Diagnostics-{Guid.NewGuid():N}");
try
{
    using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(5));
    try
    {
        var prepared = await new EngineSetup(http, scratch).Prepare(timeout.Token);
        var engine = prepared.Engine;
        Log("Component setup: success (verified release SHA-256 and extracted helpers).");
        Console.WriteLine("[3/3] Checking the component processes and YouTube format extraction...");
        await Task.WhenAll(
            Run("yt-dlp version", engine.Yt, ["--ignore-config", "--version"], Log, true),
            Run("FFmpeg version", Path.Combine(engine.Ffmpeg, "ffmpeg.exe"), ["-version"], Log, true),
            Run("FFprobe version", Path.Combine(engine.Ffmpeg, "ffprobe.exe"), ["-version"], Log, true),
            Run("Deno version", engine.Deno, ["--version"], Log, true));
        await Run("yt-dlp extraction", engine.Yt, ["--ignore-config", "--compat-options", "no-certifi", "--no-cache-dir",
            "--no-remote-components", "--no-colors", "--no-playlist", "--socket-timeout", "15", "--retries", "0",
            "--extractor-retries", "0", "--ffmpeg-location", engine.Ffmpeg, "--js-runtimes", "deno:" + engine.Deno,
            "--simulate", "--print", "NETVID_FORMAT|%(format_id)s", "--", video.AbsoluteUri], Log);
    }
    catch (Exception error)
    {
        Log($"Component setup: {ErrorName(error)}. See GitHub request stages above.");
        Log("yt-dlp extraction: skipped because verified components could not be prepared.");
    }
}
finally
{
    try { if (Directory.Exists(scratch)) Directory.Delete(scratch, true); }
    catch (Exception error) when (error is IOException or UnauthorizedAccessException) { Log("Temporary component files could not all be deleted."); }
}

var name = $"NetVid-Diagnostics-{DateTime.Now:yyyyMMdd-HHmmss}.txt";
var report = SaveReport(lines, name);
Console.WriteLine(report is null ? "The report could not be saved. Copy the report printed above." : $"Report saved to: {report}");
if (interactive)
{
    if (report is not null && OperatingSystem.IsWindows())
    {
        try { Process.Start(new ProcessStartInfo("notepad.exe") { UseShellExecute = false, ArgumentList = { report } }); }
        catch (Exception error) when (error is System.ComponentModel.Win32Exception or InvalidOperationException) { }
    }
    Console.WriteLine("Review the report before sharing it. Press Enter to close.");
    Console.ReadLine();
}

static HttpClient Client(string agent, Action<string> log)
{
    var handler = new HttpClientHandler();
    handler.ServerCertificateCustomValidationCallback = (request, certificate, _, errors) =>
    {
        var issuer = certificate is null ? "unavailable" : certificate.Issuer.Contains("NetFree", StringComparison.OrdinalIgnoreCase) ? "NetFree" : "other";
        log($"{TraceHandler.Host(request.RequestUri)} TLS: certificate issuer category={issuer}; policy={errors}");
        return errors == SslPolicyErrors.None;
    };
    var client = new HttpClient(new TraceHandler(handler, log)) { Timeout = TimeSpan.FromSeconds(45) };
    client.DefaultRequestHeaders.UserAgent.ParseAdd(agent);
    return client;
}

static async Task CheckGoogle(HttpClient client, Uri url, Action<string> log)
{
    try
    {
        using var response = await client.GetAsync(url);
        var html = await response.Content.ReadAsStringAsync();
        var signals = new List<string>();
        if (response.RequestMessage?.RequestUri?.AbsolutePath.StartsWith("/sorry", StringComparison.Ordinal) == true ||
            Regex.IsMatch(html, @"recaptcha|id=[""']captcha|/sorry/index", RegexOptions.IgnoreCase))
            signals.Add("CAPTCHA or Google traffic restriction");
        if (html.Contains("enablejs", StringComparison.OrdinalIgnoreCase)) signals.Add("JavaScript interstitial marker");
        if (html.Contains("netfree.link", StringComparison.OrdinalIgnoreCase)) signals.Add("NetFree reference in response");
        log($"Google response: {html.Length} characters; markers: {(signals.Count == 0 ? "none" : string.Join(", ", signals))}");
        if (!response.IsSuccessStatusCode) return;
        var found = Search.Parse(html);
        log($"NetVid parser: {found.Count} unique YouTube results");
    }
    catch (InvalidDataException) { log("NetVid parser: no supported results or CAPTCHA."); }
    catch (Exception error) { log($"Google test: {ErrorName(error)}"); }
}

static async Task CheckYouTube(HttpClient http, Uri video, Action<string> log)
{
    try
    {
        using var response = await http.GetAsync(video, HttpCompletionOption.ResponseHeadersRead);
        log($"Direct YouTube test: HTTP {(int)response.StatusCode}. This checks the page only.");
    }
    catch (Exception error) { log($"Direct YouTube test: {ErrorName(error)}"); }
}

static async Task Run(string label, string file, string[] arguments, Action<string> log, bool version = false)
{
    var findings = new ConcurrentDictionary<string, byte>();
    try
    {
        var start = new ProcessStartInfo(file) { RedirectStandardOutput = true, RedirectStandardError = true,
            UseShellExecute = false, CreateNoWindow = true, StandardOutputEncoding = Encoding.UTF8, StandardErrorEncoding = Encoding.UTF8 };
        start.Environment["PYTHONIOENCODING"] = "utf-8";
        foreach (var argument in arguments) start.ArgumentList.Add(argument);
        using var process = Process.Start(start) ?? throw new InvalidOperationException();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(65));
        using var stop = timeout.Token.Register(() =>
        {
            try { if (!process.HasExited) process.Kill(true); }
            catch (Exception error) when (error is InvalidOperationException or System.ComponentModel.Win32Exception) { }
        });
        async Task Read(StreamReader reader)
        {
            while (await reader.ReadLineAsync(timeout.Token) is { } line)
            {
                foreach (var finding in SafeOutput(line, version)) findings.TryAdd(finding, 0);
            }
        }
        await Task.WhenAll(Read(process.StandardOutput), Read(process.StandardError), process.WaitForExitAsync(timeout.Token));
        log($"{label}: exit {process.ExitCode}; {string.Join(", ", findings.Keys.Order())}");
    }
    catch (Exception error) { log($"{label}: {ErrorName(error)}; {string.Join(", ", findings.Keys.Order())}"); }
}

static IEnumerable<string> SafeOutput(string line, bool version)
{
    if (version)
    {
        var number = Regex.Match(line, @"^(?:(?:ffmpeg|ffprobe) version (?:n)?|deno )?(\d{1,4}\.\d{1,3}(?:\.\d{1,3})?)\b");
        if (number.Success) yield return "version " + number.Groups[1].Value;
        yield break;
    }
    if (line.StartsWith("NETVID_FORMAT|", StringComparison.Ordinal)) yield return "format selected (metadata extraction succeeded)";
    foreach (Match code in Regex.Matches(line, @"\bHTTP(?: Error)?\s+([1-5][0-9]{2})\b", RegexOptions.IgnoreCase))
        yield return "HTTP " + code.Groups[1].Value;
    var patterns = new (string Pattern, string Label)[]
    {
        ("certificate|ssl|tls", "certificate/TLS signal"), ("sign in|not a bot|captcha", "sign-in or bot check"),
        ("challenge|ejs|javascript", "JavaScript challenge signal"), ("DRM", "DRM signal"),
        ("unavailable|private video|has been removed", "video unavailable/private"), ("proxy", "proxy signal"),
        ("timed out|timeout|connection reset|unable to connect", "network timeout/connection signal"),
        ("no suitable formats|requested format is not available|no video formats", "no usable formats"),
        ("forbidden|blocked", "access denied signal"), (@"\bERROR:", "yt-dlp reported an error")
    };
    foreach (var (pattern, label) in patterns)
        if (Regex.IsMatch(line, pattern, RegexOptions.IgnoreCase)) yield return label;
}

static string ErrorName(Exception error) => error switch
{
    HttpRequestException request => $"HTTP request error ({request.HttpRequestError})" +
        (request.StatusCode is { } code ? $"; HTTP {(int)code}" : ""),
    OperationCanceledException => "timed out",
    InvalidDataException => "verification failed or unsupported response",
    System.ComponentModel.Win32Exception win => $"Win32 process error {win.NativeErrorCode}",
    _ => error.GetType().Name
};

static void InspectInstallation(Action<string> log)
{
    var directory = Path.GetDirectoryName(Environment.ProcessPath)!;
    var app = Path.Combine(directory, "NetVid.exe");
    if (File.Exists(app))
    {
        var version = FileVersionInfo.GetVersionInfo(app).ProductVersion?.Split('+')[0];
        if (version is not null && Regex.IsMatch(version, @"^\d+\.\d+\.\d+(?:-beta\.\d+)?$"))
            log($"NetVid version next to tool: {version}");
    }
    else log("NetVid.exe is not beside the diagnostic tool.");
    var home = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "NetVid");
    var components = Path.Combine(home, "components");
    var settings = Path.Combine(home, "settings.json");
    string folder = directory;
    try
    {
        if (Directory.Exists(components))
        {
            log($"Existing NetVid component cache: yt-dlp receipt={File.Exists(Path.Combine(components, "yt-dlp.sha256"))}; " +
                $"FFmpeg folders={Directory.EnumerateDirectories(components, "FFmpeg-Builds-*").Count()}; " +
                $"Deno folders={Directory.EnumerateDirectories(components, "deno-*").Count()}");
        }
        else log("Existing NetVid component cache: absent.");
        if (File.Exists(settings))
        {
            using var json = JsonDocument.Parse(File.ReadAllText(settings));
            if (json.RootElement.TryGetProperty("Download", out var download) && download.TryGetProperty("Folder", out var entry) &&
                entry.ValueKind == JsonValueKind.String && entry.GetString() is { } saved && Path.IsPathFullyQualified(saved))
            {
                folder = saved;
                log("Download folder: configured in NetVid settings (path omitted).");
            }
        }
        if (ReferenceEquals(folder, directory))
        {
            log(File.Exists(app) ? "Download folder: using the NetVid executable directory." :
                "Download folder check: skipped without settings or a neighboring NetVid.exe.");
            if (!File.Exists(app)) return;
        }
        using var probe = new FileStream(Path.Combine(folder, $".NetVid-Diagnostics-{Guid.NewGuid():N}"), FileMode.CreateNew,
            FileAccess.Write, FileShare.None, 1, FileOptions.DeleteOnClose);
        probe.WriteByte(1);
        log("Download folder write: success.");
    }
    catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException or ArgumentException)
    {
        log($"Local cache/settings/folder check: {ErrorName(error)}");
    }
}

static string? SaveReport(IEnumerable<string> lines, string name)
{
    var directories = new[] { Path.GetDirectoryName(Environment.ProcessPath)!, Path.GetTempPath() };
    foreach (var directory in directories.Distinct())
    {
        try
        {
            var path = Path.Combine(directory, name);
            using var file = new FileStream(path, FileMode.CreateNew, FileAccess.Write);
            using var writer = new StreamWriter(file, new UTF8Encoding(true));
            foreach (var line in lines) writer.WriteLine(line);
            return path;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
    }
    foreach (var line in lines) Console.WriteLine(line);
    return null;
}

sealed class TraceHandler(HttpMessageHandler inner, Action<string> log) : DelegatingHandler(inner)
{
    public static string Host(Uri? uri) => uri?.Host switch
    {
        "api.github.com" => "GitHub API", "github.com" => "GitHub",
        "release-assets.githubusercontent.com" or "objects.githubusercontent.com" => "GitHub release CDN",
        "www.google.com" or "google.com" => "Google", "www.youtube.com" or "youtube.com" or "youtu.be" => "YouTube",
        _ => "other redirect host"
    };

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
    {
        var path = request.RequestUri?.AbsolutePath ?? "";
        var step = path switch
        {
            "/repos/yt-dlp/yt-dlp/releases/latest" => "yt-dlp release lookup",
            "/repos/yt-dlp/FFmpeg-Builds/releases/latest" => "FFmpeg release lookup",
            "/repos/denoland/deno/releases/latest" => "Deno release lookup",
            _ when path.EndsWith("/yt-dlp.exe", StringComparison.Ordinal) => "yt-dlp asset",
            _ when path.EndsWith("/SHA2-256SUMS", StringComparison.Ordinal) => "yt-dlp checksums",
            _ when path.EndsWith("/ffmpeg-master-latest-win64-gpl.zip", StringComparison.Ordinal) => "FFmpeg asset",
            _ when path.EndsWith("/deno-x86_64-pc-windows-msvc.zip", StringComparison.Ordinal) => "Deno asset",
            _ => Host(request.RequestUri)
        };
        var clock = Stopwatch.StartNew();
        try
        {
            var response = await base.SendAsync(request, token);
            log($"{step}: HTTP {(int)response.StatusCode}; final host class={Host(response.RequestMessage?.RequestUri)}; headers={clock.ElapsedMilliseconds} ms");
            return response;
        }
        catch (HttpRequestException error)
        {
            log($"{step}: {error.HttpRequestError}" + (error.StatusCode is { } code ? $"; HTTP {(int)code}" : ""));
            throw;
        }
        catch (OperationCanceledException)
        {
            log($"{step}: timeout or cancellation");
            throw;
        }
    }
}
