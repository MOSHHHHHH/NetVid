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
        if (!Uri.TryCreate(asset.Url, UriKind.Absolute, out var url) || url.Host != "github.com" || url.Scheme != "https")
            throw new InvalidDataException("Unexpected GitHub download URL.");
        var digest = Digest(asset);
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
                if (!actual.Equals(digest, StringComparison.OrdinalIgnoreCase))
                    throw new InvalidDataException("Unexpected SHA-256.");
            }
            File.Move(temporary, target, true);
        }
        finally { File.Delete(temporary); }
    }

    public sealed record Prepared(Engine Engine, bool PreviousYt);

    public async Task<Prepared> Prepare(CancellationToken token)
    {
        Directory.CreateDirectory(cache);
        var yt = DownloadYt(token);
        var ffmpeg = Helpers("yt-dlp/FFmpeg-Builds", "ffmpeg-master-latest-win64-gpl.zip", ["ffmpeg.exe", "ffprobe.exe"], token);
        var deno = Helpers("denoland/deno", "deno-x86_64-pc-windows-msvc.zip", ["deno.exe"], token);
        await Task.WhenAll(yt, ffmpeg, deno);
        var (path, previous) = await yt;
        return new(new(path, await ffmpeg, Path.Combine(await deno, "deno.exe")), previous);
    }

    private async Task<(string Path, bool Previous)> DownloadYt(CancellationToken token)
    {
        var receipt = Path.Combine(cache, "yt-dlp.sha256");
        try
        {
            var release = await Latest("yt-dlp/yt-dlp", token);
            var asset = release.Assets.Single(a => a.Name == "yt-dlp.exe");
            var digest = Digest(asset);
            var checksum = Path.Combine(cache, "yt-checksums.txt");
            await Fetch(release.Assets.Single(a => a.Name == "SHA2-256SUMS"), checksum, token);
            var official = (await File.ReadAllLinesAsync(checksum, token)).Single(line =>
                line.Split(' ', StringSplitOptions.RemoveEmptyEntries).LastOrDefault()?.TrimStart('*') == "yt-dlp.exe")
                .Split(' ')[0];
            if (!digest.Equals(official, StringComparison.OrdinalIgnoreCase)) throw new InvalidDataException();
            var target = Path.Combine(cache, $"yt-dlp-{digest}.exe");
            await Fetch(asset, target, token);
            await File.WriteAllTextAsync(receipt + ".tmp", digest, token);
            File.Move(receipt + ".tmp", receipt, true);
            return (target, false);
        }
        catch (Exception error) when (error is not OperationCanceledException && !token.IsCancellationRequested)
        {
            if (!File.Exists(receipt)) throw;
            var digest = await File.ReadAllTextAsync(receipt, token);
            if (digest.Length != 64 || !digest.All(Uri.IsHexDigit)) throw;
            var old = Path.Combine(cache, $"yt-dlp-{digest}.exe");
            if (!File.Exists(old) || !digest.Equals(await Hash(old, token), StringComparison.OrdinalIgnoreCase)) throw;
            return (old, true);
        }
    }

    private async Task<string> Helpers(string repository, string zipName, string[] names, CancellationToken token)
    {
        var release = await Latest(repository, token);
        var asset = release.Assets.Single(a => a.Name == zipName);
        var folder = Path.Combine(cache, repository.Split('/')[1] + "-" + Digest(asset));
        var hashes = Path.Combine(folder, "sha256.txt");
        if (await IsCached(folder, hashes, names, token)) return folder;

        Directory.CreateDirectory(folder);
        var zipPath = Path.Combine(folder, "source.zip");
        await Fetch(asset, zipPath, token);
        var verified = new List<string>();
        try
        {
            using var archive = ZipFile.OpenRead(zipPath);
            foreach (var name in names)
            {
                var entry = archive.Entries.Single(e => e.Name == name);
                var target = Path.Combine(folder, name);
                await using (var input = entry.Open())
                await using (var output = File.Create(target + ".tmp"))
                    await input.CopyToAsync(output, token);
                verified.Add(await Hash(target + ".tmp", token));
                File.Move(target + ".tmp", target, true);
            }
            await File.WriteAllLinesAsync(hashes + ".tmp", verified, token);
            File.Move(hashes + ".tmp", hashes, true);
        }
        finally { File.Delete(zipPath); }
        return folder;
    }

    private static async Task<bool> IsCached(string folder, string hashes, string[] names, CancellationToken token)
    {
        if (!File.Exists(hashes)) return false;
        var expected = await File.ReadAllLinesAsync(hashes, token);
        if (names.Length != expected.Length) return false;
        for (var i = 0; i < names.Length; i++)
        {
            var target = Path.Combine(folder, names[i]);
            if (!File.Exists(target) || !expected[i].Equals(await Hash(target, token), StringComparison.OrdinalIgnoreCase))
                return false;
        }
        return true;
    }

    private static string Digest(Asset asset)
    {
        if (asset.Digest is not { Length: 71 } hash || !hash.StartsWith("sha256:", StringComparison.Ordinal) ||
            !hash[7..].All(Uri.IsHexDigit)) throw new InvalidDataException("GitHub SHA-256 metadata unavailable.");
        return hash[7..];
    }

    private static async Task<string> Hash(string path, CancellationToken token)
    {
        await using var file = File.OpenRead(path);
        return Convert.ToHexString(await SHA256.HashDataAsync(file, token));
    }
}
