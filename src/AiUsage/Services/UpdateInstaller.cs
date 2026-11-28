using System.Runtime.InteropServices;
using AiUsage.Io;

namespace AiUsage.Services;

public enum UpdateOutcome
{
    /// <summary>The verified update was handed over; the running copy is about to end.</summary>
    Started,

    /// <summary>The signature was missing or did not check out, or the file carries no readable version; nothing was run.</summary>
    NotVerified,

    /// <summary>The file is genuine but not newer than the running version; nothing was run.</summary>
    NotNewer,

    /// <summary>The release carries no file for this copy (installed or portable, this processor).</summary>
    NoMatchingFile,

    /// <summary>A file could not be loaded.</summary>
    DownloadFailed,

    /// <summary>The verified update replaced the program file, but the new copy could not be started;
    /// the user starts it by hand.</summary>
    InstalledRestartNeeded,

    /// <summary>The swap of the program file failed and the previous program could not be put back:
    /// it sits beside the exe under the <c>.old</c> name and the user has to rename it back.</summary>
    SwapFailedRestoreNeeded,

    /// <summary>The verified file was downloaded, but the running exe could not be replaced (for example
    /// its folder is not writable); nothing changed and the previous program is still in place.</summary>
    SwapFailed,

    /// <summary>The setup was verified but did not start (for example the administrator prompt was
    /// declined); nothing was installed and the running copy stays up.</summary>
    NotStarted,

    /// <summary>The newest release turned out not to be newer than the running version when it was
    /// read again for the install; nothing was loaded.</summary>
    AlreadyCurrent,
}

/// <summary>Everything the installer needs from the machine, so the whole flow runs in a test
/// without a network, a second process or a real exit.</summary>
public interface IUpdateHost
{
    bool IsInstalled { get; }

    Architecture Architecture { get; }

    /// <summary>The folder the per-run download folders are created in. Never a run's own folder: the
    /// installer makes a new, empty subfolder here for every run.</summary>
    string WorkFolder { get; }

    string PublicKey { get; }

    /// <summary>The version of the running app.</summary>
    Version RunningVersion { get; }

    /// <summary>The file version a downloaded program carries in its version resource; null when it has none.</summary>
    Version? ReadFileVersion(string path);

    /// <summary>The original file name in a program's version resource; null when it has none.</summary>
    string? ReadOriginalFilename(string path);

    /// <summary>The file description in a program's version resource; null when it has none.</summary>
    string? ReadFileDescription(string path);

    /// <summary>The processor a program is built for, from its PE header (<c>IMAGE_FILE_HEADER.Machine</c>);
    /// null when the file is not a readable PE file.</summary>
    ushort? ReadPeMachine(string path);

    /// <summary>Loads <paramref name="url"/> into <paramref name="destination"/>; false on any failure,
    /// a body larger than <paramref name="maxBytes"/> included.</summary>
    Task<bool> DownloadAsync(string url, string destination, long maxBytes, CancellationToken ct);

    /// <summary>Runs the verified setup silently and ends the running copy. The installer holds the file
    /// open without write or delete sharing for the whole call, so what starts is what was verified.</summary>
    void StartSetupAndExit(string setupPath);

    /// <summary>Puts the verified exe bytes in place of the running exe and starts it, ending the running
    /// copy. Throws <see cref="UpdateSwapFailedException"/> (or another <see cref="IOException"/>) when
    /// the exe could not be replaced (the previous program is then still in place) and
    /// <see cref="UpdateRestoreNeededException"/> when it could not be put back either. Returns false
    /// when the exe was replaced but the new copy could not be started: the running copy then stays
    /// alive.</summary>
    bool ReplaceRunningAndRestart(byte[] verifiedExe);
}

/// <summary>The swap of a portable update failed after the running exe was moved aside, and moving it
/// back failed too: the previous program is only at <see cref="OldPath"/>.</summary>
public sealed class UpdateRestoreNeededException(string oldPath)
    : IOException("The previous program file could not be put back; it is at " + oldPath + ".")
{
    public string OldPath { get; } = oldPath;
}

/// <summary>The running exe of a portable update could not be replaced and nothing changed: the
/// previous program is still in place. <see cref="Cause"/> names the kind of failure, never a path.</summary>
public sealed class UpdateSwapFailedException(string cause) : IOException("The program file could not be replaced.")
{
    public string Cause { get; } = cause;
}

/// <summary>
/// Downloads the release file that fits this copy together with its detached signature and runs it
/// only when the signature verifies. A failed check deletes both files and runs nothing.
/// </summary>
public sealed class UpdateInstaller(IUpdateHost host, Action<string>? log = null)
{
    /// <summary>Where the previous program is after <see cref="UpdateOutcome.SwapFailedRestoreNeeded"/>,
    /// as the swap reported it; null for every other outcome.</summary>
    public string? RestoreNeededPath { get; private set; }

    /// <summary>The only hosts a release file or its signature may come from. A release asset URL on
    /// GitHub answers with a redirect to the content host, so each hop is checked against this list
    /// as well (see <see cref="UpdateHost"/>).</summary>
    public static readonly IReadOnlyList<string> AllowedHosts =
    [
        "api.github.com", "github.com", "objects.githubusercontent.com", "release-assets.githubusercontent.com",
    ];

    /// <summary>An update is a few megabytes, but a release must never become too large for older
    /// copies to fetch, so the cap stays generous.</summary>
    internal const long MaxAssetBytes = 600L * 1024 * 1024;

    /// <summary>A detached signature is one short Base64 line; anything larger is refused unread.</summary>
    internal const long MaxSignatureBytes = 16 * 1024;

    private const string PortableX64Name = "AI-Usage.exe";
    private const string PortableArm64Name = "AI-Usage-arm64.exe";
    private const string SetupPrefix = "Setup-AI-Usage-";
    private const string SetupFileDescription = "AI-Usage Setup";
    private const string PortableOriginalFilename = "AI-Usage.dll";
    private const ushort MachineX64 = 0x8664;
    private const ushort MachineArm64 = 0xAA64;

    public static bool IsAllowedUrl(string? url) =>
        Uri.TryCreate(url, UriKind.Absolute, out var uri)
        && uri.Scheme == Uri.UriSchemeHttps
        && AllowedHosts.Any(h => string.Equals(h, uri.Host, StringComparison.OrdinalIgnoreCase));

    /// <summary>The release file for this copy: the setup for an installed copy, the exe of its own
    /// processor for a portable one. Null when the release has none.</summary>
    public static UpdateCheck.ReleaseAsset? PickAsset(
        IReadOnlyList<UpdateCheck.ReleaseAsset> assets, bool installed, Architecture architecture)
    {
        if (installed)
        {
            return assets.FirstOrDefault(a =>
                a.Name.StartsWith(SetupPrefix, StringComparison.OrdinalIgnoreCase)
                && a.Name.EndsWith(".exe", StringComparison.OrdinalIgnoreCase)
                && IsPlainFileName(a.Name));
        }

        var portableName = architecture == Architecture.Arm64 ? PortableArm64Name : PortableX64Name;
        return assets.FirstOrDefault(a => string.Equals(a.Name, portableName, StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>An asset name becomes a path on disk, so only a bare file name qualifies: no folder
    /// parts, no drive or stream separator, no parent-folder step.</summary>
    private static bool IsPlainFileName(string name) =>
        name.Length > 0 && Path.GetFileName(name) == name && !name.Contains(':') && !name.Contains("..");

    public async Task<UpdateOutcome> InstallAsync(UpdateCheck.Release release, CancellationToken ct)
    {
        RestoreNeededPath = null;
        var assets = release.Assets ?? [];
        var asset = PickAsset(assets, host.IsInstalled, host.Architecture);
        if (asset is null)
            return UpdateOutcome.NoMatchingFile;

        var signatureAsset = assets.FirstOrDefault(a => string.Equals(a.Name, asset.Name + ".sig", StringComparison.OrdinalIgnoreCase));
        if (!IsAllowedUrl(asset.DownloadUrl))
            return UpdateOutcome.DownloadFailed;

        // A release without a signature file is not one this program may run; nothing is loaded.
        if (signatureAsset is null || !IsAllowedUrl(signatureAsset.DownloadUrl))
            return UpdateOutcome.NotVerified;

        // Every run downloads into a folder nobody else can have prepared: new name, still empty.
        var runFolder = FreshRunFolder.TryCreate(host.WorkFolder);
        if (runFolder is null)
        {
            log?.Invoke("Update refused: the download folder cannot be trusted.");
            return UpdateOutcome.DownloadFailed;
        }

        var filePath = Path.Combine(runFolder, Path.GetFileName(asset.Name));
        var signaturePath = filePath + ".sig";
        FileStream? lease = null;
        byte[] verifiedBytes;
        try
        {
            if (!await host.DownloadAsync(asset.DownloadUrl, filePath, MaxAssetBytes, ct)
                || !await host.DownloadAsync(signatureAsset.DownloadUrl, signaturePath, MaxSignatureBytes, ct))
            {
                CleanUpRun(runFolder, filePath, signaturePath);
                return UpdateOutcome.DownloadFailed;
            }

            if (GuardedRead.IsLink(filePath))
            {
                log?.Invoke("Update refused: the downloaded file is a link.");
                CleanUpRun(runFolder, filePath, signaturePath);
                return UpdateOutcome.DownloadFailed;
            }

            // The handle denies writing and deleting from here on, and the bytes are read once from it:
            // only those bytes are verified and only they (or this locked file) are ever run.
            lease = new FileStream(filePath, FileMode.Open, FileAccess.Read, FileShare.Read);
            // Opening follows a link: a file swapped for one between the check above and here would be
            // read, verified and locked at its target while the path still names the link.
            if (!FreshRunFolder.LeaseIsAt(lease, filePath))
            {
                log?.Invoke("Update refused: the downloaded file is not the file that was opened.");
                lease.Dispose();
                CleanUpRun(runFolder, filePath, signaturePath);
                return UpdateOutcome.DownloadFailed;
            }

            verifiedBytes = new byte[lease.Length];
            await lease.ReadExactlyAsync(verifiedBytes, ct);
            // The signature covers the file bytes only, so the version is read from the verified file
            // itself: an older, genuinely signed build must not pass for an update.
            if (!UpdateSignature.Verify(verifiedBytes, await File.ReadAllTextAsync(signaturePath, ct), host.PublicKey))
            {
                lease.Dispose();
                CleanUpRun(runFolder, filePath, signaturePath);
                return UpdateOutcome.NotVerified;
            }

            var offered = host.ReadFileVersion(filePath);
            if (!IsNewerThanRunning(offered, host.RunningVersion))
            {
                lease.Dispose();
                CleanUpRun(runFolder, filePath, signaturePath);
                if (offered is null)
                    return UpdateOutcome.NotVerified;

                log?.Invoke($"Update refused: the downloaded file is version {offered}, the running version is {host.RunningVersion}.");
                return UpdateOutcome.NotNewer;
            }

            // A genuinely signed file can still be the wrong kind (a setup for a portable copy, the other
            // processor's build): it is read from the same held file whose bytes were just verified.
            if (!MatchesRole(filePath))
            {
                lease.Dispose();
                CleanUpRun(runFolder, filePath, signaturePath);
                log?.Invoke("Update refused: the downloaded file is not the kind this copy installs.");
                return UpdateOutcome.DownloadFailed;
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            lease?.Dispose();
            CleanUpRun(runFolder, filePath, signaturePath);
            return UpdateOutcome.DownloadFailed;
        }
        catch (OperationCanceledException)
        {
            lease?.Dispose();
            CleanUpRun(runFolder, filePath, signaturePath);
            throw;
        }

        // The signature file has done its job.
        QuietDelete.Delete(signaturePath);
        var held = lease!;
        try
        {
            if (host.IsInstalled)
            {
                // The setup runs with elevated rights from this folder, and a program loads libraries
                // from its own folder: it is sealed against additions first, and anything beside the
                // verified file means the folder was tampered with.
                if (!FreshRunFolder.TrySeal(runFolder))
                {
                    log?.Invoke("Update refused: the download folder could not be locked.");
                    held.Dispose();
                    CleanUpRun(runFolder, filePath);
                    return UpdateOutcome.DownloadFailed;
                }

                if (!FreshRunFolder.HoldsOnly(runFolder, filePath))
                {
                    log?.Invoke("Update refused: the download folder holds more than the downloaded file.");
                    held.Dispose();
                    CleanUpRun(runFolder, filePath);
                    return UpdateOutcome.DownloadFailed;
                }

                // The process start can show an administrator prompt and the swap writes a whole exe:
                // neither runs on the UI thread. The host ends the program on that thread itself.
                await Task.Run(() => host.StartSetupAndExit(filePath), CancellationToken.None);
            }
            else
            {
                // The swap writes the verified bytes itself; the downloaded file is not needed any more.
                held.Dispose();
                CleanUpRun(runFolder, filePath);
                if (!await Task.Run(() => host.ReplaceRunningAndRestart(verifiedBytes), CancellationToken.None))
                    return UpdateOutcome.InstalledRestartNeeded;
            }
        }
        catch (UpdateRestoreNeededException ex)
        {
            held.Dispose();
            CleanUpRun(runFolder, filePath);
            RestoreNeededPath = ex.OldPath;
            log?.Invoke($"Update swap failed and the previous program could not be put back: it is at {ex.OldPath}.");
            return UpdateOutcome.SwapFailedRestoreNeeded;
        }
        catch (Exception ex) when (!host.IsInstalled && ex is IOException or UnauthorizedAccessException)
        {
            // The download and the signature were fine; only the program file stayed as it was.
            held.Dispose();
            CleanUpRun(runFolder, filePath);
            var cause = ex is UpdateSwapFailedException swap ? swap.Cause : ex.GetType().Name;
            log?.Invoke($"Update: the program file could not be replaced ({cause}).");
            return UpdateOutcome.SwapFailed;
        }
        catch (System.ComponentModel.Win32Exception ex)
        {
            // The setup itself did not start (a declined administrator prompt is code 1223): not a failed download.
            held.Dispose();
            CleanUpRun(runFolder, filePath);
            log?.Invoke($"Update setup did not start (error code {ex.NativeErrorCode}).");
            return UpdateOutcome.NotStarted;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            held.Dispose();
            CleanUpRun(runFolder, filePath);
            return UpdateOutcome.DownloadFailed;
        }
        catch (Exception)
        {
            // Anything else is not this method's to turn into an outcome, but the file lock goes first.
            held.Dispose();
            CleanUpRun(runFolder, filePath);
            throw;
        }

        held.Dispose();
        return UpdateOutcome.Started;
    }

    /// <summary>An installed copy takes only a setup; a portable copy only the portable program built for
    /// its own processor.</summary>
    private bool MatchesRole(string path)
    {
        if (host.IsInstalled)
            return string.Equals(host.ReadFileDescription(path), SetupFileDescription, StringComparison.Ordinal);

        ushort? expectedMachine = host.Architecture switch
        {
            Architecture.X64 => MachineX64,
            Architecture.Arm64 => MachineArm64,
            _ => null,
        };
        return expectedMachine is not null
            && string.Equals(host.ReadOriginalFilename(path), PortableOriginalFilename, StringComparison.Ordinal)
            && host.ReadPeMachine(path) == expectedMachine;
    }

    /// <summary>Removes the run's files and, when nothing else is left, its folder.</summary>
    private static void CleanUpRun(string runFolder, params string[] files)
    {
        QuietDelete.Delete(files);
        // Not empty or still in use: the next start's cleanup of the work folder removes it.
        FreshRunFolder.TryRemoveEmpty(runFolder);
    }

    private static bool IsNewerThanRunning(Version? offered, Version running) =>
        offered is not null && UpdateCheck.IsNewerVersion(offered, running);

}

/// <summary>How a portable swap ended.</summary>
public enum SwapResult
{
    /// <summary>The new program is in place; the previous one sits beside it under the <c>.old</c> name.</summary>
    Replaced,

    /// <summary>Nothing changed: the running exe is still in place.</summary>
    Unchanged,

    /// <summary>The running exe was moved aside and could not be moved back: it is at the <c>.old</c> name.</summary>
    RestoreNeeded,
}

/// <summary>The file moves of a portable update, kept apart from the process handling so they run in a test.</summary>
public static class PortableSwap
{
    private const string OldSuffix = ".old";
    private const string StagedSuffix = ".new";

    /// <summary>Writes the verified bytes beside the running exe, checks the written copy against them,
    /// renames the running exe aside and the new copy into its place. A running exe can be renamed but
    /// not deleted; the leftover goes once the new copy has shown its window. <see cref="SwapResult.Unchanged"/>,
    /// with everything back as it was, when the new file could not be put in place - the running exe
    /// is only touched once a complete, identical copy of the new one exists.
    /// <see cref="SwapResult.RestoreNeeded"/> when even moving the previous program back failed.</summary>
    public static SwapResult Replace(string runningExePath, byte[] newExe) =>
        Replace(runningExePath, newExe, out _);

    /// <summary>As <see cref="Replace(string, byte[])"/>; <paramref name="failure"/> names what kept the
    /// exe from being replaced (an exception type, or a short reason), never a path; null on success.</summary>
    public static SwapResult Replace(string runningExePath, byte[] newExe, out string? failure) =>
        Replace(runningExePath, newExe, (from, to, overwrite) => File.Move(from, to, overwrite), out failure);

    /// <summary>The name the previous program is parked under during a swap.</summary>
    public static string OldPathFor(string runningExePath) => runningExePath + OldSuffix;

    private static readonly object SwapGate = new();
    private static int _swapsRunning;

    /// <summary>Waits, bounded, until no swap is between its two renames. A quit during the swap
    /// would leave only the <c>.old</c> file at the program path, so the shutdown asks this first.
    /// True when no swap is running (or none was left running within the time).</summary>
    public static bool WaitForSwapEnd(TimeSpan timeout)
    {
        var deadline = DateTime.UtcNow + timeout;
        lock (SwapGate)
        {
            while (_swapsRunning > 0)
            {
                var left = deadline - DateTime.UtcNow;
                if (left <= TimeSpan.Zero || !Monitor.Wait(SwapGate, left))
                    return _swapsRunning == 0;
            }
            return true;
        }
    }

    /// <summary>The move is a parameter so a test can fail one of the renames.</summary>
    internal static SwapResult Replace(string runningExePath, byte[] newExe, Action<string, string, bool> move) =>
        Replace(runningExePath, newExe, move, out _);

    internal static SwapResult Replace(string runningExePath, byte[] newExe, Action<string, string, bool> move, out string? failure)
    {
        lock (SwapGate)
            _swapsRunning++;
        try
        {
            return ReplaceCore(runningExePath, newExe, move, out failure);
        }
        finally
        {
            lock (SwapGate)
            {
                _swapsRunning--;
                Monitor.PulseAll(SwapGate);
            }
        }
    }

    private static SwapResult ReplaceCore(string runningExePath, byte[] newExe, Action<string, string, bool> move, out string? failure)
    {
        failure = null;
        if (!File.Exists(runningExePath))
        {
            failure = "program file missing";
            return SwapResult.Unchanged;
        }

        var oldPath = runningExePath + OldSuffix;
        var stagedPath = runningExePath + StagedSuffix;
        FileStream? staged = null;
        try
        {
            // Whatever sits at the staging name (a stale copy, a link) is removed, never written through.
            File.Delete(stagedPath);
            using (var writer = new FileStream(stagedPath, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                writer.Write(newExe);
                writer.Flush(flushToDisk: true);
            }

            // Held until the rename is done: nobody can change the copy between the comparison and the
            // move (writing is denied), while this process can still rename it.
            staged = new FileStream(stagedPath, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
            if (!HasContent(staged, newExe))
            {
                DiscardStaged(ref staged, stagedPath);
                failure = "written copy differs";
                return SwapResult.Unchanged;
            }

            if (File.Exists(oldPath))
                File.Delete(oldPath);
            move(runningExePath, oldPath, false);
            try
            {
                move(stagedPath, runningExePath, false);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // The previous program goes back where it was; if even that fails, only the .old file holds it.
                failure = ex.GetType().Name;
                var restored = true;
                try
                {
                    move(oldPath, runningExePath, true);
                }
                catch (Exception restore) when (restore is IOException or UnauthorizedAccessException)
                {
                    restored = false;
                }

                DiscardStaged(ref staged, stagedPath);
                return restored ? SwapResult.Unchanged : SwapResult.RestoreNeeded;
            }

            return SwapResult.Replaced;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            DiscardStaged(ref staged, stagedPath);
            failure = ex.GetType().Name;
            return SwapResult.Unchanged;
        }
        finally
        {
            staged?.Dispose();
        }
    }

    private static bool HasContent(Stream stream, byte[] expected)
    {
        if (stream.Length != expected.Length)
            return false;

        var buffer = new byte[81920];
        var offset = 0;
        int read;
        while ((read = stream.Read(buffer, 0, buffer.Length)) > 0)
        {
            if (!buffer.AsSpan(0, read).SequenceEqual(expected.AsSpan(offset, read)))
                return false;
            offset += read;
        }

        return offset == expected.Length;
    }

    private static void DiscardStaged(ref FileStream? staged, string stagedPath)
    {
        staged?.Dispose();
        staged = null;
        try
        {
            File.Delete(stagedPath);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // A leftover staging file is replaced by the next update.
        }
    }

    /// <summary>Deletes the previous program a portable update left beside the exe. Never while the
    /// exe itself is missing: the <c>.old</c> file is then the only copy of the program.</summary>
    public static void DeleteLeftover(string runningExePath)
    {
        if (!File.Exists(runningExePath))
            return;

        QuietDelete.Delete(runningExePath + OldSuffix);
        QuietDelete.Delete(runningExePath + StagedSuffix);
    }
}
