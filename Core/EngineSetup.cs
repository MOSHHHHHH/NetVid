using System.IO.Compression;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text.Json.Serialization;

namespace NetVid;

public sealed class EngineSetup(HttpClient http, string cache)
{
    public sealed record Asset(string Name, [property: JsonPropertyName("browser_download_url")] string Url, string? Digest);
    public sealed record Release([property: JsonPropertyName("tag_name")] string Tag, Asset[] Assets);

    public async Task<Release> Latest(string repository, CancellationToken token, bool includeBeta = false)
    {
        var endpoint = $"https://api.github.com/repos/{repository}/releases";
        if (includeBeta)
            return (await http.GetFromJsonAsync<Release[]>(endpoint + "?per_page=10", token))!.First();
        return (await http.GetFromJsonAsync<Release>(endpoint + "/latest", token))!;
    }

    public async Task Fetch(Asset asset, string target, CancellationToken token)
    {
        if (!Uri.TryCreate(asset.Url, UriKind.Absolute, out var url) || url.Host != "github.com" || url.Scheme != "https" ||
            asset.Digest is not { Length: 71 } digest || !digest.StartsWith("sha256:", StringComparison.Ordinal))
            throw new InvalidDataException("GitHub SHA-256 metadata unavailable.");
        var temporary = target + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            using var response = await http.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, token);
            response.EnsureSuccessStatusCode();
            await using (var file = File.Create(temporary))
                await response.Content.CopyToAsync(file, token);
            await using (var file = File.OpenRead(temporary))
            {
                var actual = Convert.ToHexString(await SHA256.HashDataAsync(file, token));
                if (!actual.Equals(digest[7..], StringComparison.OrdinalIgnoreCase))
                    throw new InvalidDataException("Unexpected SHA-256.");
            }
            File.Move(temporary, target, true);
        }
        finally { File.Delete(temporary); }
    }

    public async Task<Engine> Prepare(CancellationToken token)
    {
        Directory.CreateDirectory(cache);
        var yt = Latest("yt-dlp/yt-dlp", token);
        var ffmpeg = Helpers("yt-dlp/FFmpeg-Builds", "ffmpeg-master-latest-win64-gpl.zip", ["ffmpeg.exe", "ffprobe.exe"], token);
        var deno = Helpers("denoland/deno", "deno-x86_64-pc-windows-msvc.zip", ["deno.exe"], token);
        var ytPath = Path.Combine(cache, $"yt-dlp-{Guid.NewGuid():N}.exe");
        await Task.WhenAll(DownloadYt(yt, ytPath, token), ffmpeg, deno);
        return new(ytPath, await ffmpeg, Path.Combine(await deno, "deno.exe"));
    }

    private async Task DownloadYt(Task<Release> release, string target, CancellationToken token)
    {
        var entry = (await release).Assets.Single(a => a.Name == "yt-dlp.exe");
        await Fetch(entry, target, token);
    }

    private async Task<string> Helpers(string repository, string zipName, string[] names, CancellationToken token)
    {
        var release = await Latest(repository, token);
        var asset = release.Assets.Single(a => a.Name == zipName);
        var version = asset.Digest?.Replace("sha256:", "") ?? "";
        if (version.Length != 64 || !version.All(Uri.IsHexDigit)) throw new InvalidDataException();
        var folder = Path.Combine(cache, repository.Split('/')[1] + "-" + version);
        if (names.All(name => File.Exists(Path.Combine(folder, name)))) return folder;
        Directory.CreateDirectory(folder);
        var zipPath = Path.Combine(folder, "source.zip");
        await Fetch(asset, zipPath, token);
        using (var archive = ZipFile.OpenRead(zipPath))
            foreach (var name in names)
            {
                var entry = archive.Entries.Single(e => e.Name == name);
                var target = Path.Combine(folder, name);
                entry.ExtractToFile(target + ".tmp", true);
                File.Move(target + ".tmp", target, true);
            }
        File.Delete(zipPath);
        return folder;
    }
}
