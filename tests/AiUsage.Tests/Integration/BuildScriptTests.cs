using Xunit;

namespace AiUsage.Tests;

/// <summary>Source checks on build.bat. The script runs a whole build, so it is not executed in a test;
/// what it must contain (and must not) is pinned here, and the run itself is checked on the test machine.</summary>
[Trait("Layer", "Integration")]
public class BuildScriptTests
{
    private static string Build() => File.ReadAllText(Path.Combine(RepoRoot.Find(), "build.bat"));

    [Fact]
    public void The_inner_locked_run_is_marked_by_an_argument_not_by_a_variable_that_outlives_the_run()
    {
        var script = Build();

        // A variable set for the inner run stays in the console after Ctrl+C and skips the lock next time.
        Assert.DoesNotContain("AIUSAGE_BUILD_LOCKED", script);
        Assert.Contains("if /i \"%~1\"==\"--inside-build-lock\" goto :locked_run", script);
        Assert.Contains("(call \"%~f0\" --inside-build-lock %*) 9>\"%~dp0build\\build.lock\"", script);
    }

    [Fact]
    public void A_build_without_installer_or_signature_records_no_freshness_stamp()
    {
        var script = Build();

        Assert.Contains("set \"NOSTAMP=no installer was built\"", script);
        Assert.Contains("set \"NOSTAMP=the build is unsigned\"", script);
        var save = script.IndexOf("-Save -Project", StringComparison.Ordinal);
        var guard = script.IndexOf("if defined NOSTAMP (", StringComparison.Ordinal);
        Assert.True(guard >= 0 && guard < save, "the stamp is saved only when no NOSTAMP reason was set");
    }

    [Fact]
    public void The_console_is_not_resized_to_a_line_count()
    {
        var script = Build();

        Assert.DoesNotMatch(@"mode con[^\r\n]*lines=", script);
    }

    [Fact]
    public void Folders_reach_the_PowerShell_steps_through_variables_not_inside_quoted_command_text()
    {
        var script = Build();

        // An apostrophe or a bracket in the checkout path would end the quoted string or act as a wildcard.
        Assert.DoesNotContain("'%ROOT%'", script);
        Assert.DoesNotContain("'%DIST%", script);
        Assert.Contains("set \"AIUSAGE_PS_ROOT=%ROOT%\"", script);
        Assert.Contains("StartsWith($env:AIUSAGE_PS_ROOT,", script);
        Assert.Contains("set \"AIUSAGE_PS_DIST=%DIST%\"", script);
        Assert.Contains("Get-ChildItem -LiteralPath $env:AIUSAGE_PS_DIST", script);
        Assert.Contains("Set-Content -LiteralPath (Join-Path $env:AIUSAGE_PS_DIST 'SHA256SUMS.txt')", script);
    }

    [Fact]
    public void The_up_to_date_message_names_the_first_recorded_artifact_the_exe()
    {
        var script = Build();

        Assert.Contains("do if not defined BSFRESH set \"BSFRESH=%%A\"", script);
        Assert.DoesNotContain("do set \"BSFRESH=%%A\"", script);
    }
}
