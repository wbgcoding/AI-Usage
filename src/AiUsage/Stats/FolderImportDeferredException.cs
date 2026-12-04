namespace AiUsage.Stats;

/// <summary>The one-time folder import did not start because a one-time statistics pass still waits for
/// a session file it could not read. Nothing was read; the import can be started again later.</summary>
public sealed class FolderImportDeferredException : InvalidOperationException
{
    public FolderImportDeferredException()
        : base("The folder import waits for a running statistics correction.")
    {
    }
}
