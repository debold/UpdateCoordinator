using System.Security.Cryptography;
using System.Text.Json.Nodes;

using SUSyphos.Server.Software;
using SUSyphos.TestSupport;
using SUSyphos.WinGet.Catalog;
using SUSyphos.WinGet.Catalog.RestSource;

namespace SUSyphos.Server.Tests;
/// <summary>The community source with a test index and canned manifests; Vendor.Shared1 has no readable manifest.</summary>
internal sealed class FakeSoftwareSource(string directory) : ISoftwareSource, IDisposable
{
    public CommunityIndex? Index { get; private set; }

    public void SetIndex(params TestIndexPackage[] packages) =>
        Index = CommunityIndex.Open(TestCommunityIndex.Create(Path.Combine(directory, Guid.NewGuid().ToString("N") + ".db"), packages));

    public void ClearIndex() => Index = null;

    /// <summary>Package dependencies the fake manifests declare, by package id.</summary>
    public Dictionary<string, string[]> DeclaredDependencies { get; } = new(StringComparer.OrdinalIgnoreCase);

    public Task<CommunityIndex> RefreshIndexAsync(CancellationToken cancellationToken) => Task.FromResult(Index!);

    /// <summary>The versions <see cref="ListVersionsAsync"/> names per package (none when missing).</summary>
    public Dictionary<string, string[]> Versions { get; } = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>The installer type of a version, when not msi (for example msix).</summary>
    public Dictionary<string, string> InstallerTypes { get; } = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>How many manifests were read.</summary>
    public int ManifestReads { get; private set; }

    public Task<IReadOnlyList<string>> ListVersionsAsync(string packageId, CancellationToken cancellationToken) =>
        Task.FromResult<IReadOnlyList<string>>(Versions.GetValueOrDefault(packageId) ?? []);

    public Task<CachedVersion> ReadManifestAsync(string packageId, string version, CancellationToken cancellationToken)
    {
        ManifestReads++;
        if (packageId == "Vendor.Shared1")
        {
            throw new HttpRequestException("404");
        }

        var locale = new JsonObject
        {
            ["PackageLocale"] = "en-US",
            ["PackageName"] = packageId == "7zip.7zip" ? "7-Zip" : "Licensed Tool",
            ["Publisher"] = packageId == "7zip.7zip" ? "Igor Pavlov" : "Vendor",
            ["PackageUrl"] = "https://www.7-zip.org/",
            ["LicenseUrl"] = "http://insecure.example/license",
            ["ShortDescription"] = "File archiver",
        };
        if (packageId == "Vendor.Licensed")
        {
            locale["Agreements"] = new JsonArray(new JsonObject { ["AgreementLabel"] = "EULA", ["Agreement"] = "terms" });
        }

        JsonObject[] installers = [new JsonObject { ["Architecture"] = "x64", ["InstallerType"] = InstallerTypes.GetValueOrDefault(version, "msi"), ["InstallerUrl"] = "https://example.com/setup.msi", ["InstallerSha256"] = new string('A', 64), ["ReleaseDate"] = "2026-11-01" }];
        if (DeclaredDependencies.TryGetValue(packageId, out var needs))
        {
            installers[0]["Dependencies"] = new JsonObject { ["PackageDependencies"] = new JsonArray([.. needs.Select(n => (JsonNode)new JsonObject { ["PackageIdentifier"] = n, ["MinimumVersion"] = "14.0" })]) };
        }
        return Task.FromResult(new CachedVersion(packageId, version, locale, installers));
    }

    public void Dispose()
    {
        if (Directory.Exists(directory))
        {
            Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
            Directory.Delete(directory, recursive: true);
        }
    }

    /// <summary>Content of the installer <see cref="CacheInstallersAsync"/> "downloads".</summary>
    public byte[] InstallerContent { get; set; } = "harmless installer"u8.ToArray();

    /// <summary>When set, the download fails with this exception.</summary>
    public Exception? DownloadFailure { get; set; }

    public int Downloads { get; private set; }

    /// <summary>Whether each download asked for the x86 installers too.</summary>
    public List<bool> KeepX86 { get; } = [];

    public async Task<CachedVersion> CacheInstallersAsync(PackageCache cache, string packageId, string version, bool keepX86, CancellationToken cancellationToken, Action<long, long?>? progress = null)
    {
        Downloads++;
        KeepX86.Add(keepX86);
        if (DownloadFailure is not null)
        {
            throw DownloadFailure;
        }

        var manifest = await ReadManifestAsync(packageId, version, cancellationToken);
        var sha256 = Convert.ToHexStringLower(SHA256.HashData(InstallerContent));
        var file = PackageCache.FileName(sha256, new Uri("https://example.com/setup.msi"));
        Directory.CreateDirectory(cache.FilesFolder);
        await File.WriteAllBytesAsync(Path.Combine(cache.FilesFolder, file), InstallerContent, cancellationToken);
        var installer = (JsonObject)manifest.Installers[0].DeepClone();
        installer["InstallerSha256"] = sha256;
        installer["CachedFile"] = file;
        var cached = manifest with { Installers = [installer] };
        cache.Put(cached);
        return cached;
    }}
