namespace AiUsage.Providers.Parsing;

/// <summary>Shared by every parser that turns a foreign JSON integer into a reset timestamp.</summary>
internal static class UnixTimeConversion
{
    /// <summary>Null instead of throwing when <paramref name="seconds"/> falls outside the range
    /// DateTimeOffset can represent - a foreign file can carry any integer, valid JSON or not.</summary>
    internal static DateTimeOffset? FromUnixSecondsOrNull(long seconds)
    {
        try
        {
            return DateTimeOffset.FromUnixTimeSeconds(seconds);
        }
        catch (ArgumentOutOfRangeException)
        {
            return null;
        }
    }

    /// <summary>An epoch count that may be in seconds or in milliseconds: nothing in this century is a
    /// twelve-digit second count, so the length tells them apart. Null when the result is out of
    /// range.</summary>
    internal static DateTimeOffset? FromUnixSecondsOrMillisecondsOrNull(long value) =>
        FromUnixSecondsOrNull(value >= 100_000_000_000 ? value / 1000 : value);

    /// <summary>The furthest a countdown or window length may reach and still be believed.</summary>
    internal const int MaxPlausibleDays = 400;

    /// <summary>Null instead of the value itself when it falls more than <see cref="MaxPlausibleDays"/> days from now - far
    /// enough that a seconds/milliseconds unit mix-up can never slip through as a valid-looking but
    /// wildly wrong countdown. <paramref name="now"/> is the caller's clock (the machine clock when null), so a read
    /// on a fixed clock judges its data by that same clock.</summary>
    internal static DateTimeOffset? PlausibleOrNull(DateTimeOffset value, DateTimeOffset? now = null) =>
        Math.Abs((value - (now ?? DateTimeOffset.UtcNow)).TotalDays) <= MaxPlausibleDays ? value : null;
}
