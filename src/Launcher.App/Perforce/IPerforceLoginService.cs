using Launcher.App.Settings;

namespace Launcher.App.Perforce;

public interface IPerforceLoginService
{
    Task<PerforceLoginResult> LoginAsync(
        TeaBoxPerforceCredentials credentials,
        CancellationToken cancellationToken = default);

    Task<PerforceLoginResult> LoginAsync(
        TeaBoxPerforceCredentials credentials,
        bool includeWorkspaceContext,
        CancellationToken cancellationToken = default);
}

public sealed record PerforceLoginResult(bool Succeeded, string StatusMessage);
