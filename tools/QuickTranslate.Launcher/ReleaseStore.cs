using System.Diagnostics;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text.Json;

namespace QuickTranslate.Launcher;

internal sealed record InstalledRelease(Version Version, string Executable);

internal sealed class ReleaseStore(string root, HttpClient client)
{
    private const string Repository = "goodwei567/quicktranslate";
    private const string Latest = $"https://api.github.com/repos/{Repository}/releases/latest";
    private const long MaxArchiveSize = 100 * 1024 * 1024;
    private const string Verified = "verified.sha256";
    private readonly string _versions = Path.Combine(root, "versions");

    internal InstalledRelease? FindInstalled()
    {
        if (!Directory.Exists(_versions)) return null;
        return Directory.EnumerateDirectories(_versions)
            .Select(path => (Path: path, Version: ParseVersion(Path.GetFileName(path))))
            .Where(item => item.Version != null && File.Exists(Path.Combine(item.Path, Verified)))
            .OrderByDescending(item => item.Version)
            .Select(item => Validate(item.Path, item.Version!))
            .FirstOrDefault(item => item != null);
    }

    private static Version? ParseVersion(string text) =>
        Version.TryParse(text, out var version) && version.Build >= 0 && version.Revision < 0 &&
        version.ToString() == text ? version : null;

    private static InstalledRelease? Validate(string directory, Version version)
    {
        var exe = Path.Combine(directory, "QuickTranslate.exe");
        foreach (var file in new[] { "QuickTranslate.exe", "QuickTranslate.dll", "QuickTranslate.pri",
                     "QuickTranslate.runtimeconfig.json", "QuickAskWindow.xbf", "libSkiaSharp.dll",
                     "Microsoft.WindowsAppRuntime.Bootstrap.dll" })
        {
            if (!File.Exists(Path.Combine(directory, file))) return null;
        }
        var product = FileVersionInfo.GetVersionInfo(exe).ProductVersion?.Split('+')[0];
        return product == version.ToString() ? new(version, exe) : null;
    }

    public async Task<InstalledRelease> SelectAsync(InstalledRelease? installed, Action<Exception> report)
    {
        try
        {
            return await CheckAsync(installed) ?? throw new InvalidOperationException("没有可用的正式版，请联网后重试。");
        }
        catch (Exception ex) when (installed != null)
        {
            report(ex);
            return installed;
        }
    }

    private async Task<InstalledRelease?> CheckAsync(InstalledRelease? installed)
    {
        using var check = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var json = await client.GetByteArrayAsync(Latest, check.Token);
        using var document = JsonDocument.Parse(json);
        var release = document.RootElement;
        var tag = release.GetProperty("tag_name").GetString();
        if (release.GetProperty("draft").GetBoolean() || release.GetProperty("prerelease").GetBoolean() ||
            tag is not ['v', ..] || ParseVersion(tag[1..]) is not { } version ||
            (installed != null && version <= installed.Version))
        {
            return installed;
        }

        var name = $"QuickTranslate-{tag}-win-x64-lite.zip";
        var asset = release.GetProperty("assets").EnumerateArray()
            .Single(item => item.GetProperty("name").GetString() == name);
        var size = asset.GetProperty("size").GetInt64();
        var digest = asset.GetProperty("digest").GetString();
        if (size is <= 0 or > MaxArchiveSize || digest is not { Length: 71 } ||
            !digest.StartsWith("sha256:", StringComparison.Ordinal))
            throw new InvalidDataException("Missing GitHub asset size or SHA-256 digest.");

        var expected = Convert.FromHexString(digest[7..]);
        // Build the URL from the fixed repository and validated numeric tag.
        var url = $"https://github.com/{Repository}/releases/download/{tag}/{name}";
        Directory.CreateDirectory(_versions);
        var temporary = Path.Combine(_versions, ".download-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(temporary);
        try
        {
            var archive = Path.Combine(temporary, "package.zip");
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(90));
            await DownloadAsync(url, archive, size, expected, timeout.Token);
            var staging = Path.Combine(temporary, "app");
            using (var zip = ZipFile.OpenRead(archive))
            {
                if (zip.Entries.Count > 2048 || zip.Entries.Sum(entry => entry.Length) > 400L * 1024 * 1024 ||
                    zip.Entries.Any(e => e.FullName.Contains(':') ||
                        e.FullName.Split('/', '\\').Any(part => part == "..")))
                    throw new InvalidDataException("Invalid package layout.");
                zip.ExtractToDirectory(staging);
            }
            if (Validate(staging, version) is null)
                throw new InvalidDataException("Incomplete package or version mismatch.");

            // Only complete, verified releases become discoverable, even after a power loss.
            File.WriteAllText(Path.Combine(staging, Verified), digest);
            var final = Path.Combine(_versions, version.ToString());
            Directory.Move(staging, final);
            return new(version, Path.Combine(final, "QuickTranslate.exe"));
        }
        finally
        {
            try { Directory.Delete(temporary, recursive: true); }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }
    }

    private async Task DownloadAsync(string url, string path, long size, byte[] expected, CancellationToken token)
    {
        using var response = await client.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, token);
        response.EnsureSuccessStatusCode();
        await using var input = await response.Content.ReadAsStreamAsync(token);
        await using var output = File.Create(path);
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        var buffer = new byte[81920];
        int read;
        while ((read = await input.ReadAsync(buffer, token)) != 0)
        {
            if ((size -= read) < 0) throw new InvalidDataException("Package too large.");
            hash.AppendData(buffer, 0, read);
            await output.WriteAsync(buffer.AsMemory(0, read), token);
        }
        if (size != 0 || !hash.GetHashAndReset().SequenceEqual(expected))
            throw new InvalidDataException("Package size or SHA-256 mismatch.");
    }
}
