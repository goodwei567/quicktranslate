using System.IO.Compression;
using System.Security.Cryptography;
using System.Text.Json;
using QuickTranslate.Launcher;

var root = Directory.CreateTempSubdirectory("QuickTranslate-ReleaseTest-").FullName;
try
{
    var github = new MockGitHub();
    using var client = new HttpClient(github);
    var store = new ReleaseStore(root, client);
    var errors = new List<Exception>();
    var previous = new InstalledRelease(new Version(2, 9, 0), "previous.exe");
    foreach (var tag in new[] { "v2.9.0", "v2.8.1", "v3.0.0-preview.1", "v3.0.0/../bad" })
    {
        github.Tag = tag;
        Check(await store.SelectAsync(previous, errors.Add) == previous && github.Downloads == 0,
            $"Ignore {tag} without downloading");
    }

    github.Tag = "v2.11.0";
    github.Prerelease = true;
    Check(await store.SelectAsync(previous, errors.Add) == previous && github.Downloads == 0, "Ignore prereleases");
    github.Prerelease = false;
    github.Zip = Package(invalidPath: true);
    Check(await store.SelectAsync(previous, errors.Add) == previous &&
          errors.Last() is InvalidDataException && store.FindInstalled() == null, "Reject parent paths");
    github.Zip = Package();
    github.Corrupt = true;
    Check(await store.SelectAsync(previous, errors.Add) == previous &&
          errors.Last().Message.Contains("SHA-256") && store.FindInstalled() == null, "Bad hash keeps installed release");
    github.Corrupt = false;
    github.Tag = "v2.12.0";
    Check(await store.SelectAsync(previous, errors.Add) == previous &&
          errors.Last().Message.Contains("version mismatch") && store.FindInstalled() == null, "Reject mismatched executable");
    github.Tag = "v2.11.0";
    var release = await store.SelectAsync(previous, errors.Add);
    Check(release.Version == new Version(2, 11, 0) && File.Exists(release.Executable) &&
          store.FindInstalled() == release, "Install verified release using numeric version order");
    var downloads = github.Downloads;
    Check(await store.SelectAsync(store.FindInstalled(), errors.Add) == release && github.Downloads == downloads,
        "No repeat download for current release");
    Directory.CreateDirectory(Path.Combine(root, "versions", "9.0.0"));
    github.Offline = true;
    Check(await store.SelectAsync(store.FindInstalled(), errors.Add) == release &&
          errors.Last() is HttpRequestException, "Offline startup ignores incomplete releases");
    Check(!Directory.EnumerateDirectories(Path.Combine(root, "versions"), ".download-*").Any(),
        "Clean up staging directories");
}
finally
{
    Directory.Delete(root, recursive: true);
}

static byte[] Package(bool invalidPath = false)
{
    using var data = new MemoryStream();
    using (var archive = new ZipArchive(data, ZipArchiveMode.Create, leaveOpen: true))
    {
        archive.CreateEntryFromFile(Environment.ProcessPath!, "QuickTranslate.exe");
        foreach (var file in new[] { "QuickTranslate.pri", "QuickTranslate.dll", "QuickTranslate.runtimeconfig.json",
                     "QuickAskWindow.xbf", "libSkiaSharp.dll", "Microsoft.WindowsAppRuntime.Bootstrap.dll" })
            archive.CreateEntry(file);
        if (invalidPath) archive.CreateEntry("../invalid");
    }
    return data.ToArray();
}

static void Check(bool ok, string name)
{
    if (!ok) throw new InvalidOperationException(name);
    Console.WriteLine($"PASS {name}");
}

sealed class MockGitHub : HttpMessageHandler
{
    public byte[] Zip = [];
    public string Tag = "";
    public bool Offline, Corrupt, Prerelease;
    public int Downloads;
    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
    {
        if (Offline) throw new HttpRequestException("offline");
        var name = $"QuickTranslate-{Tag}-win-x64-lite.zip";
        var uri = request.RequestUri!.AbsoluteUri;
        if (uri == "https://api.github.com/repos/goodwei567/quicktranslate/releases/latest")
        {
            var digest = "sha256:" + Convert.ToHexString(SHA256.HashData(Zip));
            var metadata = new { tag_name = Tag, draft = false, prerelease = Prerelease,
                assets = new[] { new { name, size = Zip.Length, digest } } };
            return Task.FromResult(new HttpResponseMessage { Content = new StringContent(JsonSerializer.Serialize(metadata)) });
        }
        if (uri != $"https://github.com/goodwei567/quicktranslate/releases/download/{Tag}/{name}")
            throw new InvalidOperationException(uri);
        Downloads++;
        return Task.FromResult(new HttpResponseMessage { Content = new ByteArrayContent(Corrupt ? new byte[Zip.Length] : Zip) });
    }
}
