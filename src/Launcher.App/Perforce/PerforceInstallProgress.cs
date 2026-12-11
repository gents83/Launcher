namespace Launcher.App.Perforce;

public enum PerforceInstallPhase
{
    CheckingLatest,
    Downloading,
    Verifying,
    Installing
}

public sealed record PerforceInstallProgress(
    PerforceInstallPhase Phase,
    long? BytesTransferred = null,
    long? TotalBytes = null);
