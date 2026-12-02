using System.Globalization;
using System.Text.RegularExpressions;

namespace Kusto.Cli;

/// <summary>
/// Client and server timeouts for Kusto requests. Kusto's own default query timeout is 4 minutes, so the client
/// waits a little longer than that by default; <c>kusto query --timeout</c> raises both.
/// </summary>
internal static partial class KustoTimeouts
{
    /// <summary>Kusto's default server timeout for queries and management commands.</summary>
    public static readonly TimeSpan ServerDefault = TimeSpan.FromMinutes(4);

    /// <summary>Kusto's maximum <c>servertimeout</c> for queries.</summary>
    public static readonly TimeSpan Maximum = TimeSpan.FromHours(1);

    /// <summary>Extra time the client waits beyond the server timeout so the server's own timeout error arrives first.</summary>
    public static readonly TimeSpan ClientMargin = TimeSpan.FromSeconds(30);

    public static TimeSpan DefaultClientTimeout => ServerDefault + ClientMargin;

    public static TimeSpan GetClientTimeout(TimeSpan? serverTimeout) => (serverTimeout ?? ServerDefault) + ClientMargin;

    /// <summary>Formats a timeout as the <c>servertimeout</c> request property (a KQL timespan such as <c>00:10:00</c>).</summary>
    public static string FormatServerTimeout(TimeSpan timeout) => timeout.ToString("c", CultureInfo.InvariantCulture);

    /// <summary>
    /// Parses <c>--timeout</c>: seconds (<c>300</c>), unit suffixes (<c>90s</c>, <c>10m</c>, <c>1h</c>, <c>1h30m</c>), or a
    /// timespan (<c>00:10:00</c>). Must be positive and at most <see cref="Maximum"/>.
    /// </summary>
    public static TimeSpan Parse(string value)
    {
        var trimmed = value?.Trim() ?? string.Empty;
        TimeSpan? parsed = null;
        if (int.TryParse(trimmed, NumberStyles.None, CultureInfo.InvariantCulture, out var seconds))
        {
            parsed = TimeSpan.FromSeconds(seconds);
        }
        else if (UnitPattern().Match(trimmed) is { Success: true } match)
        {
            var hours = match.Groups["h"].Success ? int.Parse(match.Groups["h"].Value, CultureInfo.InvariantCulture) : 0;
            var minutes = match.Groups["m"].Success ? int.Parse(match.Groups["m"].Value, CultureInfo.InvariantCulture) : 0;
            var secs = match.Groups["s"].Success ? int.Parse(match.Groups["s"].Value, CultureInfo.InvariantCulture) : 0;
            parsed = new TimeSpan(hours, minutes, secs);
        }
        else if (trimmed.Contains(':', StringComparison.Ordinal) &&
                 TimeSpan.TryParse(trimmed, CultureInfo.InvariantCulture, out var timeSpan))
        {
            parsed = timeSpan;
        }

        if (parsed is not { } result)
        {
            throw new UserFacingException($"'{trimmed}' is not a valid --timeout. Use a duration such as 90s, 10m, 1h, or 00:10:00.");
        }

        if (result <= TimeSpan.Zero || result > Maximum)
        {
            throw new UserFacingException("The --timeout value must be greater than zero and at most 1h (Kusto's maximum query timeout).");
        }

        return result;
    }

    public static string Describe(TimeSpan timeout)
    {
        if (timeout.TotalSeconds < 60 || timeout.Seconds != 0)
        {
            return $"{((int)timeout.TotalSeconds).ToString(CultureInfo.InvariantCulture)}s";
        }

        return timeout.TotalMinutes % 60 == 0
            ? $"{((int)timeout.TotalHours).ToString(CultureInfo.InvariantCulture)}h"
            : $"{((int)timeout.TotalMinutes).ToString(CultureInfo.InvariantCulture)}m";
    }

    /// <summary>What to do about a timeout.</summary>
    public const string Guidance = "Narrow the query (a shorter time range, fewer rows, or more filters), or allow more time with 'kusto query --timeout <duration>' (for example --timeout 10m; at most 1h).";

    /// <summary>Actionable message for a request that ran out of time.</summary>
    public static string CreateTimeoutMessage(TimeSpan? waited)
    {
        var lead = waited is { } value
            ? $"Kusto didn't respond within {Describe(value)}."
            : "The request timed out before Kusto responded.";
        return $"{lead} {Guidance}";
    }

    [GeneratedRegex(@"^(?:(?<h>\d+)h)?(?:(?<m>\d+)m)?(?:(?<s>\d+)s)?$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex UnitPattern();
}
