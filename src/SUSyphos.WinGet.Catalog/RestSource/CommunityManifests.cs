using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace SUSyphos.WinGet.Catalog.RestSource;

/// <summary>
/// Fills a <see cref="PackageCache"/> from the WinGet community repository (github.com/microsoft/winget-pkgs): reads
/// the manifests of one package version and downloads its installers, keeping only files whose SHA-256 matches the
/// manifest.
/// </summary>
public sealed partial class CommunityManifests(HttpClient http)
{
    /// <summary>Raw files of the community repository.</summary>
    public static readonly Uri Repository = new("https://raw.githubusercontent.com/microsoft/winget-pkgs/master/");

    /// <summary>
    /// Folder of a package version in the repository: <c>manifests/{first letter}/{id with / for .}/{version}/</c>,
    /// e.g. manifests/7/7zip/7zip/26.06/.
    /// </summary>
    /// <exception cref="ArgumentException">Id or version are not of the form WinGet uses.</exception>
    public static string Folder(string id, string version)
    {
        if (!PackageId().IsMatch(id ?? string.Empty))
        {
            throw new ArgumentException($"'{id}' is not a WinGet package id.", nameof(id));
        }

        if (!VersionText().IsMatch(version ?? string.Empty))
        {
            throw new ArgumentException($"'{version}' is not a package version.", nameof(version));
        }

        return $"manifests/{char.ToLowerInvariant(id![0])}/{id.Replace('.', '/')}/{version}/";
    }

    /// <summary>Caches one package version: manifests, then every installer for a server architecture.</summary>
    /// <param name="cache">Cache to fill.</param>
    /// <param name="id">WinGet package id.</param>
    /// <param name="version">Package version.</param>
    /// <param name="log">Receives one line per step.</param>
    /// <param name="cancellationToken">Stops downloads.</param>
    /// <param name="keepX86">Also cache the x86 installers where x64 ones exist (servers with the 32-bit program).</param>
    public async Task<CachedVersion> CacheAsync(PackageCache cache, string id, string version, Action<string> log, bool keepX86 = false, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(cache);
        ArgumentNullException.ThrowIfNull(log);
        var manifest = await ReadAsync(id, version, keepX86, cancellationToken);

        Directory.CreateDirectory(cache.FilesFolder);
        var installers = new List<JsonObject>();
        foreach (var installer in manifest.Installers)
        {
            var url = installer["InstallerUrl"]?.GetValue<string>();
            var sha256 = installer["InstallerSha256"]?.GetValue<string>();
            if (!Uri.TryCreate(url, UriKind.Absolute, out var source) || source.Scheme != Uri.UriSchemeHttps || sha256 is null)
            {
                throw new InvalidDataException($"An installer of {id} {version} has no https address or SHA-256.");
            }

            var file = PackageCache.FileName(sha256, source);
            var path = Path.Combine(cache.FilesFolder, file);
            if (File.Exists(path) && string.Equals(PackageCache.Hash(path), sha256, StringComparison.OrdinalIgnoreCase))
            {
                log($"{source} already cached as {file}");
            }
            else
            {
                await DownloadAsync(source, path, sha256, log, cancellationToken);
            }

            installer["CachedFile"] = file;
            installers.Add(installer);
        }

        if (installers.Count == 0)
        {
            throw new InvalidDataException($"{id} {version} has no installer for x64, x86 or neutral.");
        }

        var cached = manifest with { Installers = installers };
        cache.Put(cached);
        return cached;
    }

    /// <summary>
    /// Reads the manifests of one package version without downloading an installer: the default locale (names, links,
    /// licence, agreements) and the installers for a server architecture as the REST source serves them.
    /// </summary>
    /// <exception cref="HttpRequestException">The repository does not have the version.</exception>
    /// <exception cref="InvalidDataException">The manifests are not usable.</exception>
    public async Task<CachedVersion> ReadAsync(string id, string version, bool keepX86 = false, CancellationToken cancellationToken = default)
    {
        var folder = Folder(id, version);
        var versionManifest = ManifestConverter.Parse(await GetTextAsync(folder + $"{id}.yaml", cancellationToken));
        var locale = versionManifest["DefaultLocale"]?.GetValue<string>() ?? "en-US";
        if (!LocaleText().IsMatch(locale))
        {
            throw new InvalidDataException($"The manifest names an invalid locale '{locale}'.");
        }

        var installerManifest = ManifestConverter.Parse(await GetTextAsync(folder + $"{id}.installer.yaml", cancellationToken));
        var localeManifest = ManifestConverter.Parse(await GetTextAsync(folder + $"{id}.locale.{locale}.yaml", cancellationToken));
        var defaultLocale = ManifestConverter.Locale(localeManifest);
        defaultLocale["PackageLocale"] ??= locale;
        return new CachedVersion(id, version, defaultLocale, ManifestConverter.Installers(installerManifest, keepX86))
        {
            ManifestVersion = installerManifest["ManifestVersion"] is JsonValue manifestVersion && manifestVersion.TryGetValue<string>(out var schema) ? schema : null,
        };
    }

    /// <summary>Folder listings of the community repository (GitHub contents API).</summary>
    public static readonly Uri Contents = new("https://api.github.com/repos/microsoft/winget-pkgs/contents/");

    /// <summary>
    /// The versions of a package the community repository holds: the folders of the package that start with a digit (the
    /// folder of a package also holds the folders of packages whose id extends it, such as Microsoft.PowerShell.Preview).
    /// The index names only the newest version; older ones are listed here (Marc, 2026-12-11: PowerShell 7.6 LTS for
    /// servers that cannot install 7.7).
    /// </summary>
    /// <exception cref="HttpRequestException">GitHub does not answer or limits the reads.</exception>
    public async Task<IReadOnlyList<string>> ListVersionsAsync(string id, CancellationToken cancellationToken = default)
    {
        if (!PackageId().IsMatch(id ?? string.Empty))
        {
            throw new ArgumentException($"'{id}' is not a WinGet package id.", nameof(id));
        }

        var folder = new Uri(Contents, $"manifests/{char.ToLowerInvariant(id![0])}/{id.Replace('.', '/')}");
        using var response = await http.GetAsync(folder, cancellationToken);
        if (!response.IsSuccessStatusCode)
        {
            throw new HttpRequestException($"{folder} answered {(int)response.StatusCode}.", null, response.StatusCode);
        }

        var entries = JsonNode.Parse(await response.Content.ReadAsStringAsync(cancellationToken)) as JsonArray ?? [];
        static string? Text(JsonObject entry, string key) => entry[key] is JsonValue value && value.TryGetValue<string>(out var text) ? text : null;
        return [.. entries.OfType<JsonObject>()
            .Where(e => Text(e, "type") == "dir")
            .Select(e => Text(e, "name"))
            .OfType<string>()
            .Where(name => name.Length > 0 && char.IsAsciiDigit(name[0]) && VersionText().IsMatch(name))];
    }

    /// <summary>Longest wait for a manifest that GitHub throttles (429) or cannot serve right now (503).</summary>
    public TimeSpan MaxThrottleWait { get; init; } = TimeSpan.FromSeconds(10);

    /// <summary>
    /// Reads one manifest file. GitHub answers 429 when many manifests are read in a short time (lab, 2026-11-13, adding
    /// packages): the read is tried again after the wait GitHub names (at most <see cref="MaxThrottleWait"/>), up to
    /// <see cref="Attempts"/> times, so a single add no longer fails on it.
    /// </summary>
    private async Task<string> GetTextAsync(string path, CancellationToken cancellationToken)
    {
        var address = new Uri(Repository, path);
        for (var attempt = 1; ; attempt++)
        {
            using var response = await http.GetAsync(address, cancellationToken);
            if (response.IsSuccessStatusCode)
            {
                return await response.Content.ReadAsStringAsync(cancellationToken);
            }

            var throttled = response.StatusCode is System.Net.HttpStatusCode.TooManyRequests or System.Net.HttpStatusCode.ServiceUnavailable;
            if (!throttled || attempt >= Attempts)
            {
                throw new HttpRequestException(throttled
                    ? $"GitHub limits the reads of the WinGet manifests right now ({(int)response.StatusCode}); try again in a minute."
                    : $"{address} answered {(int)response.StatusCode}.", null, response.StatusCode);
            }

            var wait = response.Headers.RetryAfter?.Delta ?? (response.Headers.RetryAfter?.Date is { } date ? date - DateTimeOffset.UtcNow : RetryDelay * attempt);
            await Task.Delay(wait < TimeSpan.Zero ? TimeSpan.Zero : wait > MaxThrottleWait ? MaxThrottleWait : wait, cancellationToken);
        }
    }

    /// <summary>A download that receives nothing for this long is broken off and tried again.</summary>
    public TimeSpan StallTimeout { get; init; } = TimeSpan.FromSeconds(60);

    /// <summary>How often a download is tried before the command fails.</summary>
    public int Attempts { get; init; } = 3;

    /// <summary>Wait before the second attempt; doubled before each further one.</summary>
    public TimeSpan RetryDelay { get; init; } = TimeSpan.FromSeconds(5);

    /// <summary>Interval of the progress lines.</summary>
    public TimeSpan ProgressInterval { get; init; } = TimeSpan.FromSeconds(10);

    /// <summary>Receives the bytes received and the size, when the server names it, of the installer being downloaded, every few seconds.</summary>
    public Action<long, long?>? Progress { get; init; }

    /// <summary>Interval of <see cref="Progress"/>.</summary>
    public TimeSpan ProgressReportInterval { get; init; } = TimeSpan.FromSeconds(2);

    /// <summary>
    /// Downloads one installer: retries a connection that stalls or a server error (mirrors of download sites hang now
    /// and then), not a refusal (4xx) and not a file with another SHA-256.
    /// </summary>
    private async Task DownloadAsync(Uri source, string path, string sha256, Action<string> log, CancellationToken cancellationToken)
    {
        var delay = RetryDelay;
        for (var attempt = 1; ; attempt++)
        {
            log(attempt == 1 ? $"Downloading {source}" : $"Downloading {source} (attempt {attempt} of {Attempts})");
            try
            {
                await DownloadOnceAsync(source, path, sha256, log, cancellationToken);
                return;
            }
            catch (Exception exception) when (attempt < Attempts && !cancellationToken.IsCancellationRequested && Retryable(exception))
            {
                log($"Download failed: {exception.Message}; trying again in {delay.TotalSeconds:0} s");
                await Task.Delay(delay, cancellationToken);
                delay *= 2;
            }
        }
    }

    private static bool Retryable(Exception exception) => exception switch
    {
        HttpRequestException { StatusCode: { } status } => (int)status >= 500,
        HttpRequestException or IOException or TimeoutException => true,
        _ => false,
    };

    private async Task DownloadOnceAsync(Uri source, string path, string sha256, Action<string> log, CancellationToken cancellationToken)
    {
        var partial = path + ".part";
        try
        {
            using var stall = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            stall.CancelAfter(StallTimeout);
            try
            {
                using var response = await http.GetAsync(source, HttpCompletionOption.ResponseHeadersRead, stall.Token);
                if (!response.IsSuccessStatusCode)
                {
                    throw new HttpRequestException($"{source} answered {(int)response.StatusCode}.", null, response.StatusCode);
                }

                var total = response.Content.Headers.ContentLength;
                await using var body = await response.Content.ReadAsStreamAsync(stall.Token);
                await using var target = File.Create(partial);
                var buffer = new byte[81920];
                long received = 0;
                var lastProgress = DateTime.UtcNow;
                var lastReport = DateTime.UtcNow;
                Progress?.Invoke(0, total);
                int read;
                while ((read = await body.ReadAsync(buffer, stall.Token)) > 0)
                {
                    stall.CancelAfter(StallTimeout);
                    await target.WriteAsync(buffer.AsMemory(0, read), cancellationToken);
                    received += read;
                    if (Progress is not null && DateTime.UtcNow - lastReport >= ProgressReportInterval)
                    {
                        lastReport = DateTime.UtcNow;
                        Progress(received, total);
                    }

                    if (DateTime.UtcNow - lastProgress >= ProgressInterval)
                    {
                        lastProgress = DateTime.UtcNow;
                        log(total is > 0 ? $"  {received / 1048576.0:0.0} of {total.Value / 1048576.0:0.0} MB" : $"  {received / 1048576.0:0.0} MB");
                    }
                }
            }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
            {
                throw new TimeoutException($"{source} sent nothing for {StallTimeout.TotalSeconds:0} s.");
            }

            var actual = PackageCache.Hash(partial);
            if (!string.Equals(actual, sha256, StringComparison.OrdinalIgnoreCase))
            {
                throw new InvalidDataException($"{source} has SHA-256 {actual}, the manifest says {sha256.ToLowerInvariant()}.");
            }

            File.Move(partial, path, overwrite: true);
        }
        finally
        {
            File.Delete(partial);
        }
    }

    [GeneratedRegex(@"^[A-Za-z0-9][A-Za-z0-9.+_-]{0,127}$")]
    private static partial Regex PackageId();

    [GeneratedRegex(@"^[A-Za-z0-9][A-Za-z0-9.+_-]{0,63}$")]
    private static partial Regex VersionText();

    [GeneratedRegex(@"^[A-Za-z]{2,3}(-[A-Za-z0-9]{2,8})*$")]
    private static partial Regex LocaleText();
}
