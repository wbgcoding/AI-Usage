using System.Collections.Concurrent;
using System.Text;
using System.Text.Json;
using AiUsage.Io;
using AiUsage.Providers;
using AiUsage.Services;

namespace AiUsage.Providers.Parsing;

/// <summary>An already-triggered local rate limit read out of a session transcript;
/// <paramref name="LoggedAt"/> is when Claude Code wrote it, null when the line carried no time.</summary>
public sealed record ClaudeQuotaLimit(DateTimeOffset ResetsAt, string RateLimitType, DateTimeOffset? LoggedAt = null);

/// <summary>
/// Reads the most recent already-triggered rate limit out of Claude's local session transcripts.
/// There is no running percentage locally - "rateLimits" is almost always
/// null; only a rejection leaves behind a "quotaLimits" object with a reset time. Never throws, except an <see cref="OperationCanceledException"/> for the caller's own cancellation.
/// </summary>
public static class ClaudeLocalLimitReader
{
    private const int MaxFilesToCheck = 10;

    // Real project transcripts live one folder below the root (projects/<project>/); six levels leaves
    // headroom for nested folders and bounds the walk regardless of what is actually there.
    private const int MaxDepth = 6;

    /// <summary>
    /// Null when there is no local sign of an active limit. A snapshot can carry more than one kind
    /// of rejection (a five-hour one and a weekly one), each resetting on its own schedule, so an
    /// expired record of one kind must not hide a still-active record of another - every line within
    /// the existing file/line bounds is looked at, the newest record per <see
    /// cref="ClaudeQuotaLimit.RateLimitType"/> is kept (files and lines are walked newest-first, so
    /// the first record seen for a given type is already its newest one), and the one logged last
    /// of those that are still active wins (a fresh five-hour rejection over an older weekly one that
    /// resets later). <see cref="FindActiveLimits(string, DateTimeOffset, CancellationToken)"/> lists all of them.
    /// </summary>
    public static ClaudeQuotaLimit? FindActiveLimit(string projectsRoot, DateTimeOffset now, CancellationToken ct = default) =>
        FindActiveLimit(projectsRoot, now, out _, ct);

    /// <summary>Every kind of rejection still active, the one logged last first (a record without a
    /// time after those with one, ties by the later reset), so a caller whose live reading overrules
    /// the first can fall back to the next.</summary>
    public static IReadOnlyList<ClaudeQuotaLimit> FindActiveLimits(string projectsRoot, DateTimeOffset now, CancellationToken ct = default) =>
        FindActiveLimits(projectsRoot, now, out _, null, ct);

    /// <summary>Same lookup, plus the newest session file this scan already touched (null when none
    /// exists) - so a caller that also wants <see cref="SessionTurnReader"/>'s answer for "the file
    /// already found" gets it from this one directory walk, never a second one.</summary>
    public static ClaudeQuotaLimit? FindActiveLimit(
        string projectsRoot, DateTimeOffset now, out string? newestFilePath, CancellationToken ct = default) =>
        First(FindActiveLimits(projectsRoot, now, out newestFilePath, null, ct));

    /// <summary>Counts what a lookup actually read from disk, so a test can prove an unchanged file
    /// costs nothing.</summary>
    internal sealed class ReadStats
    {
        public int FilesRead;
        public long BytesRead;
    }

    /// <summary>What one transcript contributed: its newest rejection per limit type, with the line's
    /// own timestamp for the age bound, how far into the file complete lines were consumed, and the last
    /// bytes before that offset, which tell an appended file from a rewritten one.</summary>
    private sealed record FileState(
        long Length, DateTime LastWriteUtc, long ConsumedOffset, byte[] Tail,
        IReadOnlyDictionary<string, (ClaudeQuotaLimit Limit, DateTimeOffset? LineTime)> Newest);

    // Transcripts only ever grow by appending, so a file seen before is read again from where the
    // last complete line ended instead of from the start. Entries are immutable and replaced whole,
    // so concurrent lookups at worst repeat work. What a line contributed was judged plausible
    // against the caller's clock of the read that parsed it; a cached entry is not judged again, which
    // holds because a file is only read again when it changed and the age bound drops old lines.
    private static readonly ConcurrentDictionary<string, FileState> Cache = new(StringComparer.OrdinalIgnoreCase);

    // A line longer than this is none of the shapes this reader recognises.
    private const int MaxLineBytes = 4 * 1024 * 1024;

    // How many bytes before the resume point are compared to tell a rewrite from an append.
    private const int FingerprintBytes = 4096;

    internal static ClaudeQuotaLimit? FindActiveLimit(
        string projectsRoot, DateTimeOffset now, out string? newestFilePath, ReadStats? stats, CancellationToken ct = default) =>
        First(FindActiveLimits(projectsRoot, now, out newestFilePath, stats, ct));

    private static ClaudeQuotaLimit? First(IReadOnlyList<ClaudeQuotaLimit> limits) => limits.Count > 0 ? limits[0] : null;

    /// <summary>The active rejections, newest logged first, plus the newest session file as above.</summary>
    internal static IReadOnlyList<ClaudeQuotaLimit> FindActiveLimits(
        string projectsRoot, DateTimeOffset now, out string? newestFilePath, ReadStats? stats, CancellationToken ct = default)
    {
        newestFilePath = null;
        if (!Directory.Exists(projectsRoot))
            return [];

        try
        {
            var files = LocalFileScan.NewestFiles(projectsRoot, "*.jsonl", MaxDepth, MaxFilesToCheck);
            // A running subagent writes its own transcript next to the session's; the session is the
            // one the tile describes, so its token sum and waiting state never flip to the subagent's.
            newestFilePath = files.FirstOrDefault(f => !Stats.ClaudeUsageLogParser.IsSubagentFile(f.FullName))?.FullName;
            PruneCache(projectsRoot, files);

            var newestPerType = new Dictionary<string, ClaudeQuotaLimit>(StringComparer.Ordinal);
            var cutoff = now - SessionLineAge.MaxAge;

            foreach (var file in files)
            {
                ct.ThrowIfCancellationRequested();

                // Files are newest-first by write time: once one is past the age bound, so are the rest.
                if (file.LastWriteTimeUtc < cutoff.UtcDateTime)
                    break;

                var state = LoadState(file, now, stats, ct);
                if (state is null)
                    continue;

                // A file written to recently by plain chat can hold an older rejection than another
                // file, so the record's own time decides, not the order the files are walked in.
                foreach (var (type, (limit, lineTime)) in state.Newest)
                {
                    if (lineTime is { } at && at < cutoff)
                        continue; // older than any live window
                    var candidate = limit with { LoggedAt = lineTime };
                    if (!newestPerType.TryGetValue(type, out var held) || IsNewer(candidate, held))
                        newestPerType[type] = candidate;
                }
            }

            return OrderNewestFirst(newestPerType.Values.Where(limit => limit.ResetsAt > now));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return [];
        }
    }

    /// <summary>Newest logged first; a record without a time comes after those with one, and the later
    /// reset breaks a tie.</summary>
    internal static IReadOnlyList<ClaudeQuotaLimit> OrderNewestFirst(IEnumerable<ClaudeQuotaLimit> limits) =>
        [.. limits
            .OrderByDescending(limit => limit.LoggedAt.HasValue)
            .ThenByDescending(limit => limit.LoggedAt)
            .ThenByDescending(limit => limit.ResetsAt)];

    private static bool IsNewer(ClaudeQuotaLimit candidate, ClaudeQuotaLimit held) =>
        candidate.LoggedAt is { } candidateAt && held.LoggedAt is { } heldAt
            ? candidateAt > heldAt
            : candidate.ResetsAt > held.ResetsAt;

    private static void PruneCache(string root, IReadOnlyList<FileInfo> current)
    {
        var keep = new HashSet<string>(current.Select(f => f.FullName), StringComparer.OrdinalIgnoreCase);
        var prefix = Path.TrimEndingDirectorySeparator(root) + Path.DirectorySeparatorChar;
        foreach (var path in Cache.Keys)
            if (path.StartsWith(prefix, StringComparison.OrdinalIgnoreCase) && !keep.Contains(path))
                Cache.TryRemove(path, out _);
    }

    private static FileState? LoadState(FileInfo file, DateTimeOffset now, ReadStats? stats, CancellationToken ct)
    {
        var path = file.FullName;
        var length = file.Length;
        var writeUtc = file.LastWriteTimeUtc;
        Cache.TryGetValue(path, out var cached);

        if (cached is not null && cached.Length == length && cached.LastWriteUtc == writeUtc && cached.ConsumedOffset == length)
            return cached;

        try
        {
            using var stream = new FileStream(
                path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);

            // Only a grown file whose earlier bytes are still the ones read keeps them; a rewrite of
            // the same or a longer length is read from the start.
            var startOffset = 0L;
            var known = new Dictionary<string, (ClaudeQuotaLimit, DateTimeOffset?)>(StringComparer.Ordinal);
            if (cached is not null && length >= cached.Length && writeUtc >= cached.LastWriteUtc
                && TailMatches(stream, cached.ConsumedOffset, cached.Tail))
            {
                startOffset = cached.ConsumedOffset;
                foreach (var pair in cached.Newest)
                    known[pair.Key] = pair.Value;
            }

            var consumed = CompleteLineReader.Read(
                stream, startOffset, acceptTrailingLineWithoutNewline: false, MaxLineBytes, onOversized: () => { },
                line => Absorb(line, known, now), ct);
            var bytesRead = Math.Max(0, consumed - startOffset);

            var state = new FileState(length, writeUtc, consumed, ReadTail(stream, consumed),
                new Dictionary<string, (ClaudeQuotaLimit Limit, DateTimeOffset? LineTime)>(known));
            Cache[path] = state;

            // A final line without its newline may still be growing, so it is looked at for this
            // answer only and never cached.
            var result = state;
            var end = Math.Min(stream.Length, length);
            if (end > consumed && end - consumed <= MaxLineBytes)
            {
                var tail = new byte[end - consumed];
                stream.Seek(consumed, SeekOrigin.Begin);
                var got = stream.ReadAtLeast(tail, tail.Length, throwOnEndOfStream: false);
                bytesRead += got;
                Absorb(Encoding.UTF8.GetString(tail, 0, got).TrimEnd('\r'), known, now);
                result = state with
                {
                    Newest = new Dictionary<string, (ClaudeQuotaLimit Limit, DateTimeOffset? LineTime)>(known),
                };
            }

            if (stats is not null)
            {
                stats.FilesRead++;
                stats.BytesRead += bytesRead;
            }

            return result;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return null; // vanished or locked between the scan and the open
        }
    }

    private static byte[] ReadTail(FileStream stream, long offset)
    {
        var count = (int)Math.Min(FingerprintBytes, offset);
        if (count <= 0)
            return [];
        var buffer = new byte[count];
        stream.Seek(offset - count, SeekOrigin.Begin);
        var got = stream.ReadAtLeast(buffer, count, throwOnEndOfStream: false);
        return got == count ? buffer : [];
    }

    private static bool TailMatches(FileStream stream, long offset, byte[] expected)
    {
        if (offset == 0)
            return true;
        if (expected.Length == 0 || stream.Length < offset)
            return false;
        var buffer = new byte[expected.Length];
        stream.Seek(offset - expected.Length, SeekOrigin.Begin);
        var got = stream.ReadAtLeast(buffer, buffer.Length, throwOnEndOfStream: false);
        return got == buffer.Length && buffer.AsSpan().SequenceEqual(expected);
    }

    private static void Absorb(string line, Dictionary<string, (ClaudeQuotaLimit, DateTimeOffset?)> newest, DateTimeOffset now)
    {
        if (!line.Contains("quotaLimits", StringComparison.Ordinal))
            return;

        JsonDocument document;
        try
        {
            document = JsonDocument.Parse(line);
        }
        catch (JsonException)
        {
            return; // the substring matched but the line is no JSON
        }

        using (document)
        {
            foreach (var note in ChangeNotes(document.RootElement, now))
                ReadChangeLog.Report("Claude", note);
            if (TryParseQuotaLimit(document.RootElement, now, out var limit, out var lineTime) && limit is not null)
                newest[limit.RateLimitType] = (limit, lineTime); // later in the file = newer
        }
    }

    // The limit types this read maps onto a bar; any other type still shows, as a further window.
    private static readonly string[] KnownRateLimitTypes = ["five_hour", "seven_day", "weekly"];

    /// <summary>
    /// What in one transcript line no longer matches what this reader was written for: a rejected
    /// limit without a usable reset time (it would be skipped) or with a limit type it does not know
    /// (it falls back to a generic window). Empty for any line that is no top-level quotaLimits
    /// object, for the routine statuses other than a rejection, and for a rejection as expected.
    /// </summary>
    public static IReadOnlyList<string> ChangeNotes(string line, DateTimeOffset? now = null)
    {
        try
        {
            using var document = JsonDocument.Parse(line);
            return ChangeNotes(document.RootElement, now);
        }
        catch (JsonException)
        {
            return [];
        }
    }

    private static List<string> ChangeNotes(JsonElement root, DateTimeOffset? now)
    {
        var notes = new List<string>();
        try
        {
            if (root.ValueKind != JsonValueKind.Object
                || !root.TryGetProperty("quotaLimits", out var quotaLimits) || quotaLimits.ValueKind != JsonValueKind.Object
                || !quotaLimits.TryGetProperty("status", out var status) || status.ValueKind != JsonValueKind.String
                || status.GetString() != "rejected")
                return notes;

            var hasReset = quotaLimits.TryGetProperty("resetsAt", out var resetsAt) && resetsAt.ValueKind == JsonValueKind.Number
                && resetsAt.TryGetInt64(out var unix)
                && UnixTimeConversion.FromUnixSecondsOrNull(unix) is { } instant && UnixTimeConversion.PlausibleOrNull(instant, now) is not null;
            if (!hasReset)
                notes.Add("a rejected quota limit carries no usable resetsAt, so it is not shown.");

            if (!quotaLimits.TryGetProperty("rateLimitType", out var typeEl) || typeEl.ValueKind != JsonValueKind.String)
                notes.Add("a rejected quota limit names no rateLimitType; it is shown as a generic window.");
            else if (!KnownRateLimitTypes.Contains(typeEl.GetString()))
                notes.Add($"a rejected quota limit has the unknown rateLimitType '{ReadChangeLog.SafeName(typeEl.GetString())}'; it is shown as a generic window.");
        }
        catch (InvalidOperationException)
        {
        }

        return notes;
    }

    private static bool TryParseQuotaLimit(JsonElement root, DateTimeOffset? now, out ClaudeQuotaLimit? limit, out DateTimeOffset? lineTime)
    {
        limit = null;
        lineTime = null;
        try
        {
            if (root.ValueKind != JsonValueKind.Object || !root.TryGetProperty("quotaLimits", out var quotaLimits) ||
                quotaLimits.ValueKind != JsonValueKind.Object)
                return false;
            if (!quotaLimits.TryGetProperty("status", out var status) || status.ValueKind != JsonValueKind.String ||
                status.GetString() != "rejected")
                return false;
            if (!quotaLimits.TryGetProperty("resetsAt", out var resetsAtElement) ||
                resetsAtElement.ValueKind != JsonValueKind.Number || !resetsAtElement.TryGetInt64(out var resetsAtUnix))
                return false;

            var resetsAt = UnixTimeConversion.FromUnixSecondsOrNull(resetsAtUnix) is { } instant
                ? UnixTimeConversion.PlausibleOrNull(instant, now)
                : null;
            if (resetsAt is null)
                return false; // out of range, or implausibly far off - treat like any other unrecognised line

            var rateLimitType = quotaLimits.TryGetProperty("rateLimitType", out var typeElement) &&
                typeElement.ValueKind == JsonValueKind.String
                    ? typeElement.GetString() ?? "unknown"
                    : "unknown";

            if (root.TryGetProperty("timestamp", out var stamp) && stamp.ValueKind == JsonValueKind.String &&
                SessionLineAge.TryParse(stamp.GetString(), out var parsedTime))
                lineTime = parsedTime;

            limit = new ClaudeQuotaLimit(resetsAt.Value, rateLimitType);
            return true;
        }
        catch (InvalidOperationException)
        {
            return false;
        }
    }
}
