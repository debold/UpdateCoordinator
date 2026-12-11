using System.ComponentModel.DataAnnotations;

using Microsoft.Extensions.Options;

using SUSyphos.Common;
using SUSyphos.WinGet.Catalog;
using SUSyphos.WinGet.Catalog.RestSource;

namespace SUSyphos.Server.Software;

/// <summary>Settings of the software catalog (section <c>Software</c>).</summary>
internal sealed class SoftwareOptions
{
    public const string SectionName = "Software";

    /// <summary>Folder for the package index of the community source and, later, the installer cache.</summary>
    public string Directory { get; set; } = Path.Combine(DataPaths.Server, "Software");

    /// <summary>Whether the central server reads the community source; off for environments without internet.</summary>
    public bool CheckEnabled { get; set; } = true;

    /// <summary>How often the index is refreshed and the packages are checked for new versions.</summary>
    [Range(typeof(TimeSpan), "01:00:00", "7.00:00:00")]
    public TimeSpan CheckInterval { get; set; } = TimeSpan.FromDays(1);

    /// <summary>Address of the package index (source2.msix); the community source by default.</summary>
    public Uri IndexAddress { get; set; } = CommunityIndex.SourceAddress;

    /// <summary>How often versions with a started rollout are downloaded into the installer cache.</summary>
    [Range(typeof(TimeSpan), "00:01:00", "1.00:00:00")]
    public TimeSpan CacheInterval { get; set; } = TimeSpan.FromMinutes(5);

    /// <summary>Virus scan of the installers (Marc, 2026-11-08: Enforce by default).</summary>
    public ScanMode ScanMode { get; set; } = ScanMode.Enforce;

    /// <summary>Installers up to this size are scanned through AMSI as a whole (memory-mapped, no copy in memory); larger ones count as not scanned (Enforce keeps them out).</summary>
    [Range(1, 4095)]
    public int MaxScanMegabytes { get; set; } = 2048;

    /// <summary>Fetch the logos of the packages (manifest icon or website symbol); off keeps the central server off vendor sites.</summary>
    public bool Logos { get; set; } = true;
}

/// <summary>
/// The WinGet community source as the central server uses it: the package index (refreshed with
/// <see cref="RefreshIndexAsync"/>) and the manifests of single versions. Separate so tests decide what the source holds.
/// </summary>
internal interface ISoftwareSource
{
    /// <summary>The last index that was loaded, or null when none is there yet.</summary>
    CommunityIndex? Index { get; }

    /// <summary>Downloads the index anew; the previous one stays when the download fails.</summary>
    Task<CommunityIndex> RefreshIndexAsync(CancellationToken cancellationToken);

    /// <summary>The manifests of one version (names, links, licence, agreements, installers), without an installer.</summary>
    Task<CachedVersion> ReadManifestAsync(string packageId, string version, CancellationToken cancellationToken);

    /// <summary>The versions of a package the community repository holds (the index names only the newest).</summary>
    Task<IReadOnlyList<string>> ListVersionsAsync(string packageId, CancellationToken cancellationToken);

    /// <summary>Downloads the installers of one version into a cache, each checked against the SHA-256 of the manifest.</summary>
    /// <param name="cache">Cache to fill (the staging cache before the scan).</param>
    /// <param name="packageId">WinGet package id.</param>
    /// <param name="version">Package version.</param>
    /// <param name="keepX86">Also the x86 installers where x64 ones exist, for servers with the 32-bit program.</param>
    /// <param name="cancellationToken">Stops downloads.</param>
    /// <param name="progress">Receives the bytes received and the size of the installer being downloaded.</param>
    Task<CachedVersion> CacheInstallersAsync(PackageCache cache, string packageId, string version, bool keepX86, CancellationToken cancellationToken, Action<long, long?>? progress = null);
}

/// <summary>
/// Reads the community source over HTTPS: the index from the Microsoft CDN, the manifests from github.com/microsoft/winget-pkgs.
/// The index lives as a file in <see cref="SoftwareOptions.Directory"/>, so it survives a restart.
/// </summary>
internal sealed partial class CommunitySoftwareSource(HttpClient http, IOptions<SoftwareOptions> options, ILogger<CommunitySoftwareSource> logger) : ISoftwareSource
{
    private const string PackageFileName = "source2.msix";
    private const string DatabaseFileName = "index.db";

    private readonly Lock _gate = new();
    private CommunityIndex? _index;
    private bool _opened;

    public CommunityIndex? Index
    {
        get
        {
            lock (_gate)
            {
                if (!_opened)
                {
                    _opened = true;
                    var path = Path.Combine(options.Value.Directory, DatabaseFileName);
                    if (File.Exists(path))
                    {
                        try
                        {
                            _index = CommunityIndex.Open(path);
                        }
                        catch (InvalidDataException exception)
                        {
                            LogIndexUnreadable(exception.Message);
                        }
                    }
                }

                return _index;
            }
        }
    }

    public async Task<CommunityIndex> RefreshIndexAsync(CancellationToken cancellationToken)
    {
        var directory = options.Value.Directory;
        Directory.CreateDirectory(directory);
        var package = Path.Combine(directory, PackageFileName);
        using (var response = await http.GetAsync(options.Value.IndexAddress, HttpCompletionOption.ResponseHeadersRead, cancellationToken).ConfigureAwait(false))
        {
            response.EnsureSuccessStatusCode();
            if (response.Content.Headers.ContentLength > CommunityIndex.MaxPackageBytes)
            {
                throw new InvalidDataException("The package index is larger than expected.");
            }

            await using var source = await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
            await using var target = File.Create(package);
            var buffer = new byte[81920];
            long total = 0;
            int read;
            while ((read = await source.ReadAsync(buffer, cancellationToken).ConfigureAwait(false)) > 0)
            {
                total += read;
                if (total > CommunityIndex.MaxPackageBytes)
                {
                    throw new InvalidDataException("The package index is larger than expected.");
                }

                await target.WriteAsync(buffer.AsMemory(0, read), cancellationToken).ConfigureAwait(false);
            }
        }

        CommunityIndex index;
        lock (_gate)
        {
            index = CommunityIndex.Extract(package, Path.Combine(directory, DatabaseFileName));
            _index = index;
            _opened = true;
        }

        File.Delete(package);
        LogIndexRefreshed(index.Count, index.LastWrite);
        return index;
    }

    public Task<CachedVersion> ReadManifestAsync(string packageId, string version, CancellationToken cancellationToken) =>
        new CommunityManifests(http).ReadAsync(packageId, version, cancellationToken: cancellationToken);

    public Task<IReadOnlyList<string>> ListVersionsAsync(string packageId, CancellationToken cancellationToken) =>
        new CommunityManifests(http).ListVersionsAsync(packageId, cancellationToken);

    public Task<CachedVersion> CacheInstallersAsync(PackageCache cache, string packageId, string version, bool keepX86, CancellationToken cancellationToken, Action<long, long?>? progress = null) =>
        new CommunityManifests(http) { Progress = progress }.CacheAsync(cache, packageId, version, line => LogDownload(line), keepX86, cancellationToken);

    [LoggerMessage(Level = LogLevel.Debug, Message = "WinGet source: {Line}")]
    private partial void LogDownload(string line);

    [LoggerMessage(Level = LogLevel.Information, Message = "WinGet package index refreshed: {Count} packages, written by Microsoft {LastWrite}.")]
    private partial void LogIndexRefreshed(int count, DateTimeOffset? lastWrite);

    [LoggerMessage(Level = LogLevel.Warning, Message = "The stored WinGet package index cannot be read ({Reason}); it is downloaded again with the next check.")]
    private partial void LogIndexUnreadable(string reason);
}
