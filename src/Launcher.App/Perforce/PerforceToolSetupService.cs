namespace Launcher.App.Perforce;

public sealed class PerforceToolSetupService(
    IPerforceToolLocator toolLocator,
    IPerforceClientInstaller installer)
{
    private readonly IPerforceToolLocator _toolLocator = toolLocator ?? throw new ArgumentNullException(nameof(toolLocator));
    private readonly IPerforceClientInstaller _installer = installer ?? throw new ArgumentNullException(nameof(installer));

    public PerforceToolAvailability Locate(string? configuredP4vPath = null) =>
        ResolveAvailability(configuredP4vPath);

    public async Task<PerforceToolAvailability> EnsureAvailableAsync(
        bool installApproved,
        CancellationToken cancellationToken = default,
        string? configuredP4vPath = null,
        IProgress<PerforceInstallProgress>? progress = null)
    {
        var availability = ResolveAvailability(configuredP4vPath);
        if (availability.IsComplete || !installApproved)
            return availability;

        await _installer.InstallLatestAsync(cancellationToken, progress).ConfigureAwait(false);
        availability = ResolveAvailability(configuredP4vPath);
        if (!availability.IsComplete)
        {
            var missingTools = new List<string>(2);
            if (string.IsNullOrWhiteSpace(availability.P4Executable))
                missingTools.Add("the p4.exe command-line client");
            if (string.IsNullOrWhiteSpace(availability.P4vExecutable))
                missingTools.Add("P4V");

            throw new InvalidOperationException(
                $"Perforce installation completed, but {string.Join(" and ", missingTools)} could not be located.");
        }

        return availability;
    }

    private PerforceToolAvailability ResolveAvailability(string? configuredP4vPath)
    {
        var availability = _toolLocator.Locate();
        var p4vExecutable = string.IsNullOrWhiteSpace(configuredP4vPath)
            ? availability.P4vExecutable
            : _toolLocator.ResolveP4vExecutable(configuredP4vPath) ?? availability.P4vExecutable;
        return availability with { P4vExecutable = p4vExecutable };
    }
}
