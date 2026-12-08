namespace AiUsage.Services;

/// <summary>One address the app talked to today on behalf of one <paramref name="Group"/> (a provider id,
/// or <see cref="NetworkActivityLog.AppGroup"/> for the app's own traffic): how often and when last
/// (local time).</summary>
public sealed record ContactEntry(string Host, int Count, DateTime LastLocal, string Group = NetworkActivityLog.AppGroup);

/// <summary>
/// What the app contacted today, shown in the About card so a user can see it never talks to anyone
/// unexpected. Only the host (lower case, no scheme, port, path or query) with a count and the local
/// time of the last contact is kept, filed under the provider the contact was made for: never a URL,
/// header, body or token. In memory only, never written to a file or a log, and cleared at the first
/// contact after local midnight.
/// </summary>
public sealed class NetworkActivityLog
{
    /// <summary>More distinct (group, host) pairs than this are not recorded; the ones already listed keep counting.</summary>
    public const int MaxHosts = 200;

    /// <summary>The group of everything that is no provider's own read: the update check, the price lists, the exchange rate.</summary>
    public const string AppGroup = "app";

    /// <summary>The one list the whole app records into.</summary>
    public static NetworkActivityLog Shared { get; } = new();

    private readonly TimeProvider _time;
    private readonly object _gate = new();
    private readonly Dictionary<(string Group, string Host), (int Count, DateTime LastLocal)> _hosts = [];
    private DateOnly _day;

    public NetworkActivityLog(TimeProvider? time = null)
    {
        _time = time ?? TimeProvider.System;
        _day = DateOnly.FromDateTime(_time.GetLocalNow().DateTime);
    }

    /// <summary>Notes one contact with <paramref name="host"/> for <paramref name="group"/> (a provider id or
    /// account key; none means the app's own traffic). Anything beyond the host (a scheme, port, user info,
    /// path, query) is dropped before it is stored; an unreadable value is ignored.</summary>
    public void Record(string? host, string? group = null)
    {
        var normalized = NormalizeHost(host);
        if (normalized is null)
            return;

        var key = (NormalizeGroup(group), normalized);
        var now = _time.GetLocalNow().DateTime;
        lock (_gate)
        {
            RollOver(now);
            if (_hosts.TryGetValue(key, out var known))
                _hosts[key] = (known.Count + 1, now);
            else if (_hosts.Count < MaxHosts)
                _hosts[key] = (1, now);
        }
    }

    /// <summary>Notes one contact with the host of <paramref name="uri"/>.</summary>
    public void Record(Uri? uri, string? group = null)
    {
        if (uri is { IsAbsoluteUri: true })
            Record(uri.Host, group);
    }

    /// <summary>Today's contacts, the most recent first.</summary>
    public IReadOnlyList<ContactEntry> Snapshot()
    {
        var now = _time.GetLocalNow().DateTime;
        lock (_gate)
        {
            RollOver(now);
            return _hosts
                .Select(pair => new ContactEntry(pair.Key.Host, pair.Value.Count, pair.Value.LastLocal, pair.Key.Group))
                .OrderByDescending(entry => entry.LastLocal)
                .ThenBy(entry => entry.Host, StringComparer.Ordinal)
                .ThenBy(entry => entry.Group, StringComparer.Ordinal)
                .ToList();
        }
    }

    // Called under the gate: the first contact (or read) of a new local day starts an empty list.
    private void RollOver(DateTime nowLocal)
    {
        var today = DateOnly.FromDateTime(nowLocal);
        if (today == _day)
            return;
        _day = today;
        _hosts.Clear();
    }

    /// <summary>The provider id behind a group value: an account key ("claude#2") and a session id of the
    /// Console ("claude~console") both belong to their provider; no value is the app's own group.</summary>
    internal static string NormalizeGroup(string? group)
    {
        if (string.IsNullOrWhiteSpace(group))
            return AppGroup;

        var text = group.Trim();
        var end = text.IndexOfAny(['#', '~']);
        text = end >= 0 ? text[..end] : text;
        return text.Length == 0 ? AppGroup : text.ToLowerInvariant();
    }

    /// <summary>The bare lower-case host of <paramref name="value"/> (an address or a host name), or null
    /// when it holds none.</summary>
    internal static string? NormalizeHost(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
            return null;

        var text = value.Trim();
        if (!text.Contains("://", StringComparison.Ordinal))
            text = "https://" + text.TrimStart('/');
        if (!Uri.TryCreate(text, UriKind.Absolute, out var uri) || uri.HostNameType == UriHostNameType.Unknown)
            return null;

        var host = uri.Host.TrimEnd('.').ToLowerInvariant();
        return host.Length == 0 ? null : host;
    }
}
