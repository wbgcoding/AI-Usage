using System.Diagnostics;
using System.Text;
using AiUsage.Models;
using AiUsage.Services;
using AiUsage.Storage;

namespace AiUsage.Tests;

/// <summary>The built program answers <c>--status</c> from its own entry point, before the WPF application
/// exists, and prints exactly what the command prints in process.</summary>
[Trait("Layer", "Integration")]
public sealed class StatusEntryPointTests : IDisposable
{
    private readonly DisposableTestDirectory _home = TestPaths.CreateDisposableDirectory("ai-usage-status-exe");

    public StatusEntryPointTests() => RemoveEmptyDataFolderBesideTheExe();

    public void Dispose() => _home.Dispose();

    /// <summary>A "data" folder beside the exe makes a portable copy keep its data there instead of
    /// below the profile folder this test points it at. An empty one in the test output folder is only
    /// a leftover (an older test build created it and never removed it), so it is cleared before the
    /// exe starts; one that holds files is somebody's data and stays, and the test then fails.</summary>
    private static void RemoveEmptyDataFolderBesideTheExe()
    {
        var folder = Path.Combine(AppContext.BaseDirectory, AppPaths.PortableFolderName);
        try
        {
            if (Directory.Exists(folder) && !Directory.EnumerateFileSystemEntries(folder).Any())
                Directory.Delete(folder);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Left in place; the test then reports what the exe did with it.
        }
    }

    private string DataDirectory => Path.Combine(_home.Path, "AppData", "Roaming", "AI-Usage");

    private static string ExePath() => Path.Combine(AppContext.BaseDirectory, "AI-Usage.exe");

    private void WriteStatus()
    {
        Directory.CreateDirectory(DataDirectory);
        var now = DateTimeOffset.UtcNow;
        StatusEntry[] entries =
        [
            new("claude", "Claude", "Work", ProviderStatus.Ok,
            [
                new UsageWindow("Window_FiveHour", WindowKind.FiveHour, 42, now.AddHours(2).AddMinutes(14), 300, new TokenUsage(1823457)),
                new UsageWindow("Window_Weekly", WindowKind.Weekly, 63, now.AddDays(3).AddHours(4), 10080),
            ]),
            new("codex", "Codex", null, ProviderStatus.Ok,
                [new UsageWindow("Window_FiveHour", WindowKind.FiveHour, 7, now.AddMinutes(45), 300)]),
        ];
        File.WriteAllText(StatusFileWriter.PathIn(DataDirectory), StatusFileWriter.BuildJson(entries, now));
    }

    /// <summary>The built exe, started with a home folder of its own so it reads the status file written here.</summary>
    private (int ExitCode, byte[] Output) RunExe(params string[] args)
    {
        var info = new ProcessStartInfo(ExePath())
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardOutputEncoding = Encoding.UTF8,
        };
        foreach (var arg in args)
            info.ArgumentList.Add(arg);
        info.Environment["USERPROFILE"] = _home.Path;
        info.Environment["APPDATA"] = Path.Combine(_home.Path, "AppData", "Roaming");
        info.Environment["LOCALAPPDATA"] = Path.Combine(_home.Path, "AppData", "Local");

        using var process = Process.Start(info)!;
        using var buffer = new MemoryStream();
        var copy = process.StandardOutput.BaseStream.CopyToAsync(buffer);
        process.StandardError.ReadToEndAsync();
        Assert.True(process.WaitForExit(TimeSpan.FromSeconds(60)), "--status did not finish");
        Assert.True(copy.Wait(TimeSpan.FromSeconds(10)));
        return (process.ExitCode, buffer.ToArray());
    }

    private const uint GenericWrite = 0x40000000;
    private const uint OpenExisting = 3;
    private const uint FileFlagOverlapped = 0x40000000;

    [System.Runtime.InteropServices.DllImport("kernel32.dll", CharSet = System.Runtime.InteropServices.CharSet.Unicode, SetLastError = true)]
    private static extern Microsoft.Win32.SafeHandles.SafeFileHandle CreateFileW(string name, uint access, uint share, IntPtr security, uint creation, uint flags, IntPtr template);

    private (int ExitCode, byte[] Output) RunInProcess(params string[] args)
    {
        using var writer = new StringWriter();
        var exitCode = StatusCommand.Run(args, DataDirectory, DateTimeOffset.UtcNow, writer);
        return (exitCode, new UTF8Encoding(false).GetBytes(writer.ToString()));
    }

    [Fact]
    public void Exe_status_matches_the_command_run_in_process()
    {
        WriteStatus();

        var exe = RunExe("--status");
        var expected = RunInProcess("--status");

        Assert.Equal(0, exe.ExitCode);
        Assert.Equal(expected.ExitCode, exe.ExitCode);
        Assert.NotEmpty(exe.Output);
        Assert.Equal(expected.Output, exe.Output);
    }

    /// <summary>Git Bash and other MSYS shells hand over a pipe opened for overlapped I/O; the
    /// writer must print through it instead of throwing before the first line.</summary>
    [Fact]
    public void An_overlapped_pipe_receives_the_output()
    {
        var name = "ai-usage-status-" + Guid.NewGuid().ToString("N");
        using var server = new System.IO.Pipes.NamedPipeServerStream(name, System.IO.Pipes.PipeDirection.In, 1,
            System.IO.Pipes.PipeTransmissionMode.Byte, System.IO.Pipes.PipeOptions.Asynchronous);
        var accepted = server.WaitForConnectionAsync();
        // Opened like an MSYS shell opens it: raw, overlapped, not bound to this process's thread pool.
        using var client = CreateFileW($@"\\.\pipe\{name}", GenericWrite, 0, IntPtr.Zero, OpenExisting, FileFlagOverlapped, IntPtr.Zero);
        Assert.False(client.IsInvalid);
        Assert.True(accepted.Wait(TimeSpan.FromSeconds(10)));

        var read = Task.Run(() => new StreamReader(server, Encoding.UTF8).ReadLine());
        var write = Task.Run(() =>
        {
            using var writer = StatusCommand.PipeWriter(client.DangerousGetHandle());
            writer.WriteLine("Claude 42% 5h");
        });

        Assert.True(write.Wait(TimeSpan.FromSeconds(10)), "the write did not finish");
        Assert.True(read.Wait(TimeSpan.FromSeconds(10)), "nothing arrived");
        Assert.Equal("Claude 42% 5h", read.Result);
    }

    [Fact]
    public void Exe_status_json_matches_the_command_run_in_process()
    {
        WriteStatus();

        var exe = RunExe("--status", "--json");
        var expected = RunInProcess("--status", "--json");

        Assert.Equal(0, exe.ExitCode);
        Assert.Equal(expected.Output, exe.Output);
    }

    [Fact]
    public void Exe_status_without_a_status_file_says_so_and_exits_with_one()
    {
        Directory.CreateDirectory(DataDirectory);

        var exe = RunExe("--status");

        Assert.Equal(1, exe.ExitCode);
        Assert.Equal(RunInProcess("--status").Output, exe.Output);
    }

    [Fact]
    public void The_entry_point_answers_status_before_the_application_is_created()
    {
        var program = File.ReadAllText(Path.Combine(RepoRoot.Find(), "src", "AiUsage", "Program.cs"));
        var app = File.ReadAllText(Path.Combine(RepoRoot.Find(), "src", "AiUsage", "App.xaml.cs"));

        var statusAt = program.IndexOf("StatusCommand.IsRequested", StringComparison.Ordinal);
        var appAt = program.IndexOf("new App()", StringComparison.Ordinal);

        Assert.True(statusAt >= 0, "Program.cs no longer asks StatusCommand.IsRequested");
        Assert.True(appAt >= 0, "Program.cs no longer creates the application");
        Assert.True(statusAt < appAt);
        Assert.DoesNotContain("StatusCommand", app);
    }
}
