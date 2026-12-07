using System.Diagnostics;
using System.Text.RegularExpressions;

namespace NetVid;

public sealed class Report
{
    public int Completed { get; private set; }
    public int Blocked { get; private set; }
    public int Failed { get; private set; }
    public string Problem { get; private set; } = "";
    public void Read(string line)
    {
        if (line.StartsWith("DONE|")) Completed++;
        if (!line.Contains("ERROR:", StringComparison.OrdinalIgnoreCase)) return;
        if (Regex.IsMatch(line, @"\bHTTP(?: Error)? 418\b", RegexOptions.IgnoreCase))
        {
            Blocked++;
            return;
        }
        Failed++;
        Problem = Regex.IsMatch(line, @"certificate|\bTLS\b|\bSSL\b", RegexOptions.IgnoreCase) ? "שגיאת תעודת אבטחה" :
            Regex.IsMatch(line, @"timed out|network|connection|HTTP Error", RegexOptions.IgnoreCase) ? "תקלת רשת" : "שגיאת הורדה";
    }
}

public static class Download
{
    public static async Task<Report> Run(Engine engine, Job job, string archive, Action<string> progress, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        var o = job.Options;
        var start = new ProcessStartInfo(engine.Yt)
        {
            UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true,
            StandardOutputEncoding = System.Text.Encoding.UTF8, StandardErrorEncoding = System.Text.Encoding.UTF8
        };
        start.Environment["PYTHONIOENCODING"] = "utf-8";
        void Add(params string[] args)
        {
            foreach (var arg in args) start.ArgumentList.Add(arg);
        }
        var nameTemplate = o.Audio ? "%(title).130B [%(id)s] (audio).%(ext)s" : "%(title).130B [%(id)s].%(ext)s";
        Add("--ignore-config", "--compat-options", "no-certifi", "--no-cache-dir", "--no-remote-components", "--newline", "--progress",
            "--no-colors", "--ignore-errors", "--no-abort-on-error", "--no-overwrites", "--windows-filenames",
            "--retries", "0", "--extractor-retries", "0", "--fragment-retries", "0", "--socket-timeout", "20",
            "--ffmpeg-location", engine.Ffmpeg, "--js-runtimes", "deno:" + engine.Deno,
            "--paths", o.Folder, "-o", (o.Subfolder ? "%(playlist_title,channel|YouTube).70B/" : "") + nameTemplate,
            "--progress-template", "download:PROGRESS|%(info.title)s|%(progress._percent_str)s|%(progress._speed_str)s|%(progress._eta_str)s|%(info.playlist_index)s|%(info.playlist_count)s",
            "--print", "after_move:DONE|%(id)s",
            o.Collection ? "--yes-playlist" : "--no-playlist");
        if (o.Audio) Add("-f", "bestaudio/best", "-x", "--audio-format", o.Sound, "--audio-quality", o.AudioQuality);
        else
        {
            var height = o.Quality.Length > 0 ? "[height<=" + o.Quality + "]" : "";
            Add("-f", $"bv*{height}+ba/b{height}", "--merge-output-format", o.Video, "--remux-video", o.Video);
        }
        if (o.Archive) Add("--download-archive", archive);
        if (o.Subs) Add("--write-subs");
        if (o.Thumbnail) Add("--write-thumbnail");
        if (o.Collection && o.Items.Length > 0) Add("--playlist-items", o.Items);
        if (o.Rate.Length > 0) Add("--limit-rate", o.Rate + "K");
        Add("--", job.Url.AbsoluteUri);
        using var process = Process.Start(start) ?? throw new InvalidOperationException();
        using var registration = token.Register(() =>
        {
            try { if (!process.HasExited) process.Kill(true); }
            catch (InvalidOperationException) { }
            catch (System.ComponentModel.Win32Exception) { }
        });
        var report = new Report();
        var gate = new object();
        async Task Read(StreamReader reader)
        {
            while (await reader.ReadLineAsync() is { } line)
            {
                lock (gate) report.Read(line);
                if (line.StartsWith("PROGRESS|")) progress(line);
            }
        }
        await Task.WhenAll(Read(process.StandardOutput), Read(process.StandardError), process.WaitForExitAsync());
        token.ThrowIfCancellationRequested();
        if (process.ExitCode != 0 && report.Blocked + report.Failed == 0) report.Read("ERROR: process exited");
        return report;
    }
}
