using System.Diagnostics;
using System.Text;
using System.Text.RegularExpressions;
using AiUsage.Services;

namespace AiUsage.Providers.LocalLogin;

/// <summary>How a GitHub CLI usage read ended.</summary>
internal enum GitHubCliOutcome
{
    Ok,
    NotSignedIn,
    ToolMissing,
    Failed,
}

internal sealed record CopilotFetch(GitHubCliOutcome Outcome, string Json)
{
    public static readonly CopilotFetch NotSignedIn = new(GitHubCliOutcome.NotSignedIn, "");
    public static readonly CopilotFetch ToolMissing = new(GitHubCliOutcome.ToolMissing, "");
    public static readonly CopilotFetch Failed = new(GitHubCliOutcome.Failed, "");
}

/// <summary>One GitHub CLI account <c>gh auth status</c> lists - which host, which login, and
/// whether it is the CLI's own currently active one for that host (the login a plain <c>gh api</c>
/// call without an explicit token reads as).</summary>
internal sealed record GitHubAccount(string Host, string Login, bool Active);

/// <summary>
/// Reads GitHub Copilot's quota through the GitHub CLI the user has already signed in on this
/// machine: <c>gh api copilot_internal/user</c>, which reads usage numbers only. The primary account
/// asks <c>gh</c> as its own active user, so the app never sees that account's token. A further
/// account takes its token from <c>gh auth token --user</c>, held in memory for the one request only
/// and handed to the child process as <c>GH_TOKEN</c>, never in its arguments; it is never logged
/// and never written to a file. Never throws, except an <see cref="OperationCanceledException"/>
/// for the caller's own cancellation.
/// </summary>
internal static partial class GitHubCliUsage
{
    /// <summary>The CLI's own download page, offered when it is missing.</summary>
    public const string DownloadUrl = "https://cli.github.com/";

    public static Task<CopilotFetch> FetchAsync(CancellationToken ct) => FetchAsync(login: null, ct);

    /// <summary>Whether <c>gh.exe</c> is on PATH at all - the same check <see cref="FetchAsync"/>
    /// itself makes before ever running the tool, exposed separately so the sign-in button can offer
    /// the install page instead of trying (and failing) a read first.</summary>
    public static bool IsCliInstalled() => FindOnPath("gh.exe") is not null;

    /// <summary>The primary account's own read (<paramref name="login"/> null) asks <c>gh</c> as its
    /// own currently active user. A further account's read
    /// (<paramref name="login"/> set, from <see cref="ListSignedInUsersAsync"/>'s own list) first
    /// asks <c>gh auth token --user &lt;login&gt;</c> for that specific user's token, kept only in
    /// memory for the one request below, then reads the same endpoint with it - never logged, never
    /// written to a file, and never the currently active user's own credential.</summary>
    public static async Task<CopilotFetch> FetchAsync(string? login, CancellationToken ct)
    {
        if (FindOnPath("gh.exe") is not { } ghPath)
            return CopilotFetch.ToolMissing;

        string[] arguments = ApiArguments;
        Dictionary<string, string>? environment = null;
        if (login is not null)
        {
            var (tokenOutcome, token) = await RunGhAsync(ghPath, TokenArguments(login), ct);
            if (tokenOutcome != GitHubCliOutcome.Ok || string.IsNullOrWhiteSpace(token))
                return tokenOutcome switch
                {
                    GitHubCliOutcome.ToolMissing => CopilotFetch.ToolMissing,
                    GitHubCliOutcome.Failed => CopilotFetch.Failed,
                    _ => CopilotFetch.NotSignedIn,
                };

            environment = TokenEnvironment(token);
        }

        NoteContact();
        var (outcome, output) = await RunGhAsync(ghPath, arguments, ct, environment: environment);
        return outcome == GitHubCliOutcome.Ok ? new CopilotFetch(GitHubCliOutcome.Ok, output) : new CopilotFetch(outcome, "");
    }

    /// <summary>The CLI talks to GitHub's API itself (the usage read, and the token check of its status
    /// report), outside the app's own HTTP stack, so the contact is noted here under Copilot.</summary>
    private static void NoteContact() => NetworkActivityLog.Shared.Record(ApiHost, CopilotGroup);

    internal const string ApiHost = "api.github.com";

    internal const string CopilotGroup = "copilot";

    /// <summary>The token request for one listed account. The host is named, since only github.com
    /// accounts are listed and a CLI signed in to further hosts cannot tell which one a bare user means.</summary>
    internal static string[] TokenArguments(string login) => ["auth", "token", "--hostname", GitHubHost, "--user", login];

    internal const string GitHubHost = "github.com";

    /// <summary>The argument list of the usage read itself; a further account's token is never part of it.</summary>
    internal static readonly string[] ApiArguments = ["api", "copilot_internal/user"];

    /// <summary>The child process environment that carries a further account's token. It travels as
    /// <c>GH_TOKEN</c>, never in the argument list, where any process listing could read it.</summary>
    internal static Dictionary<string, string> TokenEnvironment(string token) =>
        new() { ["GH_TOKEN"] = token.Trim() };

    /// <summary>Every GitHub account the CLI is currently signed into, across every host, parsed from
    /// <c>gh auth status</c>'s own human-readable text (see <see cref="ParseAuthStatus"/> - there is
    /// no <c>--json</c> form of this particular command). Empty, never a thrown exception, when the
    /// tool is missing or nothing is signed in.</summary>
    public static async Task<IReadOnlyList<GitHubAccount>> ListSignedInUsersAsync(CancellationToken ct)
    {
        if (FindOnPath("gh.exe") is not { } ghPath)
            return [];

        NoteContact();
        var (outcome, output) = await RunGhAsync(ghPath, ["auth", "status"], ct, combineStreams: true);
        return outcome is GitHubCliOutcome.Ok or GitHubCliOutcome.NotSignedIn ? OnlyGitHubDotCom(ParseAuthStatus(output)) : [];
    }

    /// <summary>Copilot's quota lives on github.com; an account on any other host (an enterprise
    /// server) has none to read and is not offered.</summary>
    internal static IReadOnlyList<GitHubAccount> OnlyGitHubDotCom(IReadOnlyList<GitHubAccount> accounts) =>
        accounts.Where(account => string.Equals(account.Host, GitHubHost, StringComparison.OrdinalIgnoreCase)).ToList();

    [GeneratedRegex(@"Logged in to (?<host>\S+) account (?<login>\S+)", RegexOptions.CultureInvariant)]
    private static partial Regex LoginLine();

    /// <summary>Pure parsing of <c>gh auth status</c>'s own text - one line per account, shaped
    /// "&#160;&#160;✓ Logged in to github.com account octocat (keyring)" (spelled with a leading
    /// checkmark and worded slightly differently across CLI versions, hence the loose match), with the
    /// active one for its host carrying a further "Active account: true" line right after it. Never
    /// throws: an unrecognised line is simply not an account.</summary>
    internal static IReadOnlyList<GitHubAccount> ParseAuthStatus(string text)
    {
        var accounts = new List<GitHubAccount>();
        var lines = text.Replace("\r\n", "\n").Split('\n');
        var loginPattern = LoginLine();

        for (var i = 0; i < lines.Length; i++)
        {
            var match = loginPattern.Match(lines[i]);
            if (!match.Success)
                continue;

            var host = match.Groups["host"].Value;
            var login = match.Groups["login"].Value;
            // The active-account marker is one of the next couple of lines, indented further under
            // this same account block - never on the account's own line.
            var active = false;
            for (var j = i + 1; j < lines.Length && j < i + 4; j++)
            {
                if (loginPattern.IsMatch(lines[j]))
                    break;
                if (lines[j].Contains("Active account: true", StringComparison.OrdinalIgnoreCase))
                {
                    active = true;
                    break;
                }
            }

            accounts.Add(new GitHubAccount(host, login, active));
        }

        return accounts;
    }

    private static readonly string[] InheritedTokenVariables =
        ["GH_TOKEN", "GITHUB_TOKEN", "GH_ENTERPRISE_TOKEN", "GITHUB_ENTERPRISE_TOKEN"];

    internal static async Task<(GitHubCliOutcome Outcome, string Output)> RunGhAsync(
        string ghPath, string[] arguments, CancellationToken ct, bool combineStreams = false,
        IReadOnlyDictionary<string, string>? environment = null)
    {
        var startInfo = new ProcessStartInfo(ghPath)
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
        };
        foreach (var argument in arguments)
            startInfo.ArgumentList.Add(argument);

        // gh prefers these over its stored login, so an inherited one would answer for the wrong account.
        foreach (var name in InheritedTokenVariables)
            startInfo.Environment.Remove(name);
        if (environment is not null)
        {
            foreach (var (name, value) in environment)
                startInfo.Environment[name] = value;
        }

        Process process;
        try
        {
            process = Process.Start(startInfo) ?? throw new InvalidOperationException("Process.Start returned null.");
        }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or InvalidOperationException)
        {
            // gh is not installed or not on PATH.
            return (GitHubCliOutcome.ToolMissing, "");
        }

        try
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(TimeSpan.FromSeconds(20));

            var stdoutTask = ReadBoundedAsync(process.StandardOutput, process, timeout.Token);
            var stderrTask = ReadBoundedAsync(process.StandardError, process, timeout.Token);
            await process.WaitForExitAsync(timeout.Token);
            // Both reads are awaited before either result is looked at: the capped stream makes one of
            // them null, and the other must not be left running when the process is disposed below.
            await Task.WhenAll(stdoutTask, stderrTask);
            if (stdoutTask.Result is not { } stdout || stderrTask.Result is not { } stderr)
                return (GitHubCliOutcome.Failed, "");

            // gh auth status writes its whole report to stderr, not stdout - the caller asks for both
            // combined rather than guessing which stream a given CLI version chose.
            if (combineStreams)
                return (GitHubCliOutcome.Ok, stdout + "\n" + stderr);

            if (process.ExitCode == 0)
                return (GitHubCliOutcome.Ok, stdout.Trim());

            return (ClassifyFailure(stdout + "\n" + stderr), "");
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            return (GitHubCliOutcome.Failed, "");
        }
        finally
        {
            // Also on the caller's own cancellation (shutdown, sign-out): gh must not outlive the fetch.
            TryKill(process);
            process.Dispose();
        }
    }

    /// <summary>Largest output accepted from gh; anything bigger is a failed read.</summary>
    private const int MaxOutputChars = 1024 * 1024;

    /// <summary>Reads at most <see cref="MaxOutputChars"/> characters; null when gh writes
    /// more, after killing it so it does not sit blocked on a full pipe.</summary>
    private static async Task<string?> ReadBoundedAsync(StreamReader reader, Process process, CancellationToken ct)
    {
        var text = new StringBuilder();
        var chunk = new char[16 * 1024];
        int read;
        while ((read = await reader.ReadAsync(chunk.AsMemory(), ct)) > 0)
        {
            if (text.Length + read > MaxOutputChars)
            {
                TryKill(process);
                return null;
            }

            text.Append(chunk, 0, read);
        }

        return text.ToString();
    }

    /// <summary>gh prints an auth hint when the user is not logged in, and the API answers 401 for a
    /// dead token; anything else that fails (a rate limit, a network error, a message that merely
    /// mentions authentication) is a transient failure, not a sign-in problem.</summary>
    internal static GitHubCliOutcome ClassifyFailure(string output) =>
        output.Contains("gh auth login", StringComparison.OrdinalIgnoreCase)
        || output.Contains("HTTP 401", StringComparison.OrdinalIgnoreCase)
            ? GitHubCliOutcome.NotSignedIn
            : GitHubCliOutcome.Failed;

    private static string? FindOnPath(string fileName)
    {
        var path = Environment.GetEnvironmentVariable("PATH") ?? "";
        foreach (var entry in path.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            var directory = entry.Trim('"');
            if (!Path.IsPathFullyQualified(directory))
                continue;
            try
            {
                var candidate = Path.Combine(directory, fileName);
                if (File.Exists(candidate))
                    return candidate;
            }
            catch (ArgumentException)
            {
                // A malformed PATH entry - skip it.
            }
        }

        return null;
    }

    private static void TryKill(Process process)
    {
        try
        {
            if (!process.HasExited)
                process.Kill(entireProcessTree: true);
        }
        catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception or NotSupportedException)
        {
        }
    }
}
