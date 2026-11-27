using System.IO;
using Launcher.Update;
using Launcher.Update.Manifest;
using Launcher.Update.Packages;
using Launcher.Update.Sources;

namespace Launcher.Bootstrapper;

public interface ISeedReleaseProvisioner
{
    Task<StagedRelease?> ProvisionIfNewerAsync(
        string seedFeedRoot,
        string cacheRoot,
        string activeVersion,
        CancellationToken cancellationToken);
}

public sealed class SeedReleaseProvisioner : ISeedReleaseProvisioner
{
    private const string SeedChannel = "stable";
    private readonly PackageLimits _packageLimits;

    public SeedReleaseProvisioner(PackageLimits? packageLimits = null)
    {
        _packageLimits = packageLimits ?? new PackageLimits();
    }

    public async Task<StagedRelease?> ProvisionIfNewerAsync(
        string seedFeedRoot,
        string cacheRoot,
        string activeVersion,
        CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(seedFeedRoot);
        ArgumentException.ThrowIfNullOrWhiteSpace(cacheRoot);
        ArgumentException.ThrowIfNullOrWhiteSpace(activeVersion);
        cancellationToken.ThrowIfCancellationRequested();

        var canonicalCacheRoot = Path.GetFullPath(cacheRoot);
        var seedSource = new FileShareUpdateSource(new UpdateSourceSettings(
            UpdateSourceProvider.FileShare,
            Path.GetFullPath(seedFeedRoot),
            SeedChannel));
        var manifest = await seedSource.ReadLatestAsync(SeedChannel, cancellationToken)
            .ConfigureAwait(false);
        ReleaseManifestValidator.ValidateMetadata(
            manifest,
            SeedChannel,
            System.Runtime.InteropServices.RuntimeInformation.RuntimeIdentifier);
        if (ReleaseManifestValidator.CompareSemVerVersions(manifest.Version, activeVersion) <= 0)
        {
            return null;
        }

        var versionDirectory = Path.GetFullPath(Path.Combine(canonicalCacheRoot, "versions", manifest.Version));
        var appExecutablePath = Path.Combine(versionDirectory, "Launcher.App.exe");
        if (Directory.Exists(versionDirectory))
        {
            if (IsReparsePoint(versionDirectory)
                || !File.Exists(appExecutablePath)
                || IsReparsePoint(appExecutablePath))
            {
                throw new InvalidDataException("An existing seed version is incomplete or unsafe.");
            }

            return new StagedRelease(manifest.Version, versionDirectory, appExecutablePath);
        }

        if (File.Exists(versionDirectory))
        {
            throw new InvalidDataException("An existing seed version path is not a directory.");
        }

        var stager = new UpdatePackageStager(seedSource, _packageLimits);
        return await stager.StageAsync(
            manifest,
            canonicalCacheRoot,
            activeVersion,
            cancellationToken).ConfigureAwait(false);
    }

    private static bool IsReparsePoint(string path)
    {
        try
        {
            return (File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0;
        }
        catch (FileNotFoundException)
        {
            return false;
        }
        catch (DirectoryNotFoundException)
        {
            return false;
        }
    }
}
