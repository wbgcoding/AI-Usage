using System.Runtime.InteropServices;
using System.Security.Cryptography;
using AiUsage.Models;
using AiUsage.Services;
using AiUsage.Storage;
using AiUsage.ViewModels;
using Xunit;

namespace AiUsage.Tests;

/// <summary>
/// The automatic install on a locked screen: it runs the same signed-file gate as a click, so an
/// unsigned or wrongly signed release is never started, and it stays away while the user said no, a
/// backup runs or the setup would need an administrator prompt.
/// </summary>
[Trait("Layer", "Logic")]
public class AutoUpdateOnLockTests
{
    private const string Page = "https://github.com/wbgcoding/AI-Usage/releases/tag/v9.0.0";
    private const string ExeUrl = "https://github.com/wbgcoding/AI-Usage/releases/download/v9.0.0/AI-Usage.exe";

    private sealed class RecordingHost(string publicKey, byte[] exe, string signature) : IUpdateHost
    {
        public bool IsInstalled => false;

        public Architecture Architecture => Architecture.X64;

        public string WorkFolder { get; } = TestPaths.CreateDirectory("lock-update-work");

        public string PublicKey => publicKey;

        public Version RunningVersion => new(1, 0, 0);

        public Version? ReadFileVersion(string path) => new(9, 0, 0, 0);

        public string? ReadOriginalFilename(string path) => "AI-Usage.dll";

        public string? ReadFileDescription(string path) => "AI-Usage Setup";

        public ushort? ReadPeMachine(string path) => 0x8664;

        public List<string> Ran { get; } = [];

        public Task<bool> DownloadAsync(string url, string destination, long maxBytes, CancellationToken ct)
        {
            File.WriteAllBytes(destination, url.EndsWith(".sig", StringComparison.Ordinal) ? System.Text.Encoding.ASCII.GetBytes(signature) : exe);
            return Task.FromResult(true);
        }

        public void StartSetupAndExit(string setupPath) => Ran.Add("setup");

        public bool ReplaceRunningAndRestart(byte[] verifiedExe)
        {
            Ran.Add("replace");
            return true;
        }
    }

    private static readonly byte[] Exe = [1, 2, 3];

    private static UpdateCheck.Release Signed() => new("v9.0.0", Page,
        [new("AI-Usage.exe", ExeUrl), new("AI-Usage.exe.sig", ExeUrl + ".sig")]);

    private static UpdateCheck.Release Unsigned() => new("v9.0.0", Page, [new("AI-Usage.exe", ExeUrl)]);

    private static string Sign(ECDsa key, byte[] data) =>
        Convert.ToBase64String(key.SignData(data, HashAlgorithmName.SHA256, DSASignatureFormat.IeeeP1363FixedFieldConcatenation));

    private sealed record Rig(UpdateNoticeViewModel Update, RecordingHost Host, Func<int> Fetches);

    /// <summary>A view model that already knows of v9.0.0, with a host the given key verifies against.</summary>
    private static Rig Build(ECDsa trusted, string signature, UpdateCheck.Release release, AppSettings? settings = null)
    {
        settings ??= new AppSettings();
        settings.KnownLatestTag = "v9.0.0";
        settings.KnownLatestUrl = Page;
        var host = new RecordingHost(Convert.ToBase64String(trusted.ExportSubjectPublicKeyInfo()), Exe, signature);
        var fetches = 0;
        var update = new UpdateNoticeViewModel(settings, _ => { }, () => host)
        {
            FetchLatestRelease = _ =>
            {
                fetches++;
                return Task.FromResult<UpdateCheck.Release?>(release);
            },
            // Explicit, so a backup running in a parallel test cannot hold this one back.
            InstallBlocked = () => false,
            NeedsAdminPrompt = () => false,
        };
        return new Rig(update, host, () => fetches);
    }

    [Fact]
    public async Task A_lock_installs_a_signed_newer_release_once()
    {
        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var rig = Build(key, Sign(key, Exe), Signed());

        var first = await rig.Update.InstallOnLockAsync(CancellationToken.None);
        var second = await rig.Update.InstallOnLockAsync(CancellationToken.None);

        Assert.Equal(UpdateOutcome.Started, first?.Outcome);
        Assert.Null(second);
        Assert.Equal(["replace"], rig.Host.Ran);
    }

    [Fact]
    public async Task A_release_without_a_signature_file_is_never_installed_on_lock()
    {
        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var rig = Build(key, Sign(key, Exe), Unsigned());

        var result = await rig.Update.InstallOnLockAsync(CancellationToken.None);

        Assert.Equal(UpdateOutcome.NotVerified, result?.Outcome);
        Assert.Empty(rig.Host.Ran);
        Assert.True(rig.Update.HasUpdate);
    }

    [Fact]
    public async Task A_signature_from_another_key_is_never_installed_on_lock_and_not_retried()
    {
        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        using var stranger = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var rig = Build(key, Sign(stranger, Exe), Signed());

        var first = await rig.Update.InstallOnLockAsync(CancellationToken.None);
        var second = await rig.Update.InstallOnLockAsync(CancellationToken.None);

        Assert.Equal(UpdateOutcome.NotVerified, first?.Outcome);
        Assert.Null(second);
        Assert.Empty(rig.Host.Ran);
        Assert.Equal(1, rig.Fetches());
        Assert.True(rig.Update.HasUpdate);
    }

    [Fact]
    public async Task A_signature_over_other_bytes_is_never_installed_on_lock()
    {
        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var rig = Build(key, Sign(key, [9, 9, 9]), Signed());

        var result = await rig.Update.InstallOnLockAsync(CancellationToken.None);

        Assert.Equal(UpdateOutcome.NotVerified, result?.Outcome);
        Assert.Empty(rig.Host.Ran);
    }

    [Fact]
    public async Task Nothing_happens_when_automatic_installs_are_off()
    {
        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var rig = Build(key, Sign(key, Exe), Signed(), new AppSettings { AutoInstallUpdates = false });

        Assert.Null(await rig.Update.InstallOnLockAsync(CancellationToken.None));
        Assert.Equal(0, rig.Fetches());
        Assert.Empty(rig.Host.Ran);
    }

    [Fact]
    public async Task Nothing_happens_when_the_update_check_is_off()
    {
        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var rig = Build(key, Sign(key, Exe), Signed(), new AppSettings { CheckForUpdates = false });

        Assert.Null(await rig.Update.InstallOnLockAsync(CancellationToken.None));
        Assert.Equal(0, rig.Fetches());
    }

    [Fact]
    public async Task Switching_the_update_check_off_mid_session_stops_the_next_lock_install()
    {
        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var settings = new AppSettings { CheckForUpdates = true, AutoInstallUpdates = true };
        var rig = Build(key, Sign(key, Exe), Signed(), settings);
        Assert.True(rig.Update.HasUpdate);

        // Only the stored value changes, the notice is not refreshed: the lock gate alone must hold.
        settings.CheckForUpdates = false;

        Assert.Null(await rig.Update.InstallOnLockAsync(CancellationToken.None));
        Assert.Equal(0, rig.Fetches());
        Assert.Empty(rig.Host.Ran);
    }

    [Fact]
    public void Switching_the_update_check_off_clears_the_notice_and_on_brings_it_back()
    {
        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var settings = new AppSettings { CheckForUpdates = true };
        var rig = Build(key, Sign(key, Exe), Signed(), settings);

        settings.CheckForUpdates = false;
        rig.Update.SettingsChanged();
        Assert.False(rig.Update.HasUpdate);
        Assert.False(rig.Update.ShowNotice);

        settings.CheckForUpdates = true;
        rig.Update.SettingsChanged();
        Assert.True(rig.Update.HasUpdate);
    }

    [Fact]
    public async Task Nothing_happens_without_a_known_newer_release()
    {
        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var rig = Build(key, Sign(key, Exe), Signed());
        var update = new UpdateNoticeViewModel(new AppSettings(), _ => { }, () => rig.Host)
        {
            FetchLatestRelease = _ => Task.FromResult<UpdateCheck.Release?>(Signed()),
            InstallBlocked = () => false,
            NeedsAdminPrompt = () => false,
        };

        Assert.Null(await update.InstallOnLockAsync(CancellationToken.None));
        Assert.Empty(rig.Host.Ran);
    }

    [Fact]
    public async Task Nothing_happens_while_the_network_is_held_back_or_an_admin_prompt_would_come()
    {
        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var paused = Build(key, Sign(key, Exe), Signed());
        paused.Update.NetworkAllowed = () => false;
        var admin = Build(key, Sign(key, Exe), Signed());
        admin.Update.NeedsAdminPrompt = () => true;

        Assert.Null(await paused.Update.InstallOnLockAsync(CancellationToken.None));
        Assert.Null(await admin.Update.InstallOnLockAsync(CancellationToken.None));
        Assert.Equal(0, paused.Fetches() + admin.Fetches());
    }

    [Fact]
    public async Task A_running_backup_holds_the_install_back_until_the_next_lock()
    {
        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var rig = Build(key, Sign(key, Exe), Signed());
        var busy = true;
        rig.Update.InstallBlocked = () => busy;

        Assert.Null(await rig.Update.InstallOnLockAsync(CancellationToken.None));
        Assert.Empty(rig.Host.Ran);

        busy = false;
        var later = await rig.Update.InstallOnLockAsync(CancellationToken.None);

        Assert.Equal(UpdateOutcome.Started, later?.Outcome);
        Assert.Equal(["replace"], rig.Host.Ran);
    }

    [Fact]
    public async Task The_default_gate_sees_a_backup_in_progress()
    {
        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var settings = new AppSettings { KnownLatestTag = "v9.0.0", KnownLatestUrl = Page };
        var host = new RecordingHost(Convert.ToBase64String(key.ExportSubjectPublicKeyInfo()), Exe, Sign(key, Exe));
        var fetched = false;
        var update = new UpdateNoticeViewModel(settings, _ => { }, () => host)
        {
            FetchLatestRelease = _ =>
            {
                fetched = true;
                return Task.FromResult<UpdateCheck.Release?>(Signed());
            },
            NeedsAdminPrompt = () => false,
        };

        using (BackupActivity.Begin())
        {
            Assert.True(BackupActivity.IsBusy);
            Assert.Null(await update.InstallOnLockAsync(CancellationToken.None));
        }

        Assert.False(fetched);
        Assert.Empty(host.Ran);
    }

    [Fact]
    public void A_backup_scope_counts_once_however_often_it_is_disposed()
    {
        var outer = BackupActivity.Begin();
        var inner = BackupActivity.Begin();
        inner.Dispose();
        inner.Dispose();

        Assert.True(BackupActivity.IsBusy);
        outer.Dispose();
    }

    [Fact]
    public void The_setting_is_on_by_default()
    {
        Assert.True(new AppSettings().AutoInstallUpdates);
    }
}
