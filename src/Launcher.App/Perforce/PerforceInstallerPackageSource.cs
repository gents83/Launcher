using System.IO;
using System.Net.Http;
using System.Text.Json;

namespace Launcher.App.Perforce;

internal sealed record PerforceInstallerPackage(Uri DownloadUri, string Sha256);

internal sealed class PerforceInstallerPackageSource : IPerforceInstallerPackageSource
{
    private const string PackagePath = "repos/microsoft/winget-pkgs/contents/manifests/p/Perforce/P4V";
    private const string RawManifestPath = "microsoft/winget-pkgs/master/manifests/p/Perforce/P4V";
    private readonly HttpClient _httpClient;
    private readonly Uri _apiBaseUri;
    private readonly Uri _rawBaseUri;

    public PerforceInstallerPackageSource()
        : this(
            CreateHttpClient(),
            new Uri("https://api.github.com/"),
            new Uri("https://raw.githubusercontent.com/"))
    {
    }

    internal PerforceInstallerPackageSource(HttpClient httpClient, Uri apiBaseUri, Uri rawBaseUri)
    {
        _httpClient = httpClient ?? throw new ArgumentNullException(nameof(httpClient));
        ArgumentNullException.ThrowIfNull(apiBaseUri);
        ArgumentNullException.ThrowIfNull(rawBaseUri);
        if (apiBaseUri.Scheme != Uri.UriSchemeHttps || rawBaseUri.Scheme != Uri.UriSchemeHttps)
            throw new ArgumentException("Perforce package metadata must use HTTPS.");

        _apiBaseUri = EnsureTrailingSlash(apiBaseUri);
        _rawBaseUri = EnsureTrailingSlash(rawBaseUri);
    }

    public async Task<PerforceInstallerPackage> GetLatestAsync(CancellationToken cancellationToken = default)
    {
        var listingUri = new Uri(_apiBaseUri, PackagePath);
        using var listingResponse = await _httpClient.GetAsync(listingUri, cancellationToken).ConfigureAwait(false);
        listingResponse.EnsureSuccessStatusCode();
        using var listing = JsonDocument.Parse(
            await listingResponse.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false));

        var latestVersion = listing.RootElement
            .EnumerateArray()
            .Where(item => string.Equals(
                item.TryGetProperty("type", out var type) ? type.GetString() : null,
                "dir",
                StringComparison.Ordinal))
            .Select(item => item.TryGetProperty("name", out var name) ? name.GetString() : null)
            .Where(name => Version.TryParse(name, out _))
            .Select(name => (Name: name!, Parsed: Version.Parse(name!)))
            .OrderByDescending(item => item.Parsed)
            .Select(item => item.Name)
            .FirstOrDefault()
            ?? throw new InvalidDataException("The latest Perforce P4V package version could not be determined.");

        var manifestUri = new Uri(
            _rawBaseUri,
            $"{RawManifestPath}/{Uri.EscapeDataString(latestVersion)}/Perforce.P4V.installer.yaml");
        using var manifestResponse = await _httpClient.GetAsync(manifestUri, cancellationToken).ConfigureAwait(false);
        manifestResponse.EnsureSuccessStatusCode();
        var manifest = await manifestResponse.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
        return ParseInstallerManifest(manifest, latestVersion);
    }

    internal static PerforceInstallerPackage ParseInstallerManifest(string manifest, string expectedVersion)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(manifest);
        ArgumentException.ThrowIfNullOrWhiteSpace(expectedVersion);

        var lines = manifest.Split('\n');
        var packageVersion = ReadScalar(lines, 0, lines.Length, "PackageVersion");
        if (!string.Equals(packageVersion, expectedVersion, StringComparison.Ordinal))
            throw new InvalidDataException("The Perforce installer manifest version does not match the latest package version.");

        for (var start = 0; start < lines.Length; start++)
        {
            var line = lines[start].Trim();
            if (!line.StartsWith("- Architecture:", StringComparison.Ordinal))
                continue;

            var end = start + 1;
            while (end < lines.Length && !lines[end].TrimStart().StartsWith("- Architecture:", StringComparison.Ordinal))
                end++;

            var architecture = ReadValue(line, "- Architecture:");
            var installerType = ReadScalar(lines, start, end, "InstallerType");
            if (!string.Equals(architecture, "x64", StringComparison.OrdinalIgnoreCase)
                || !string.Equals(installerType, "burn", StringComparison.OrdinalIgnoreCase))
            {
                start = end - 1;
                continue;
            }

            var urlValue = ReadScalar(lines, start, end, "InstallerUrl");
            var hash = ReadScalar(lines, start, end, "InstallerSha256");
            if (!Uri.TryCreate(urlValue, UriKind.Absolute, out var downloadUri)
                || downloadUri.Scheme != Uri.UriSchemeHttps
                || !string.Equals(downloadUri.Host, "filehost.perforce.com", StringComparison.OrdinalIgnoreCase)
                || !downloadUri.AbsolutePath.EndsWith("/bin.ntx64/p4vinst64.exe", StringComparison.OrdinalIgnoreCase)
                || !string.IsNullOrEmpty(downloadUri.UserInfo)
                || !string.IsNullOrEmpty(downloadUri.Query)
                || !string.IsNullOrEmpty(downloadUri.Fragment))
            {
                throw new InvalidDataException("The latest Perforce manifest contains an unsupported installer URL.");
            }

            if (hash is null || hash.Length != 64 || !hash.All(Uri.IsHexDigit))
                throw new InvalidDataException("The latest Perforce manifest contains an invalid installer hash.");

            return new PerforceInstallerPackage(downloadUri, hash.ToUpperInvariant());
        }

        throw new InvalidDataException("The latest Perforce manifest has no supported x64 installer.");
    }

    private static string? ReadScalar(string[] lines, int start, int end, string key)
    {
        var prefix = $"{key}:";
        for (var index = start; index < end; index++)
        {
            var line = lines[index].Trim();
            if (line.StartsWith(prefix, StringComparison.Ordinal))
                return line[prefix.Length..].Trim().Trim('"', '\'');
        }

        return null;
    }

    private static string ReadValue(string line, string prefix) => line[prefix.Length..].Trim().Trim('"', '\'');

    private static Uri EnsureTrailingSlash(Uri uri) =>
        uri.AbsoluteUri.EndsWith("/", StringComparison.Ordinal) ? uri : new Uri(uri.AbsoluteUri + "/");

    private static HttpClient CreateHttpClient()
    {
        var client = new HttpClient();
        client.DefaultRequestHeaders.UserAgent.ParseAdd("ProjectLauncher");
        client.DefaultRequestHeaders.Accept.ParseAdd("application/vnd.github+json");
        return client;
    }
}
