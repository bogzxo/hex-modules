using System.Globalization;

namespace Hex.Core;

/// <summary>
/// The words for limits, compactions and retries, the same in a chat's quiet rows, its details and the systems panel,
/// so the person watching reads one way of saying each.
/// </summary>
internal static class HexAgentLimits
{
    /// <summary>A limit's kind said for people, the five hour window, the weekly one, or the system's own word.</summary>
    public static string KindName(string kind) => kind switch
    {
        "five_hour" => "session limit",
        "seven_day" => "weekly limit",
        "seven_day_opus" => "weekly Opus limit",
        "seven_day_sonnet" => "weekly Sonnet limit",
        "claude_five_hour" => "Claude/GPT session limit",
        "claude_seven_day" => "Claude/GPT weekly limit",
        "overage" => "extra usage",
        "usage" => "usage limit",
        "rate" => "rate limit",
        "" => "limit",
        _ => kind.Replace('_', ' ') + " limit"
    };

    /// <summary>Where a kind of limit comes in a list, the session first, then the week, then the rest.</summary>
    public static int Order(string kind) => kind switch
    {
        "five_hour" => 0,
        "seven_day" => 1,
        "seven_day_opus" => 2,
        "seven_day_sonnet" => 3,
        "claude_five_hour" => 4,
        "claude_seven_day" => 5,
        _ => 9
    };

    /// <summary>
    /// The latest of each kind of limit any of some chats was told, since a plan's limits are the account's and every chat
    /// on it sees the same, so the last said is the truest. Not the most used or the worst of them: a chat idle since an
    /// earlier window kept saying that window's share, or its refusal after the window had reset. A limit whose window has
    /// reset since it was said starts again empty. Session first, then the week.
    /// </summary>
    public static HexAgentLimit[] Across(IEnumerable<HexAgentChat> chats) => Across(chats, DateTimeOffset.Now);

    internal static HexAgentLimit[] Across(IEnumerable<HexAgentChat> chats, DateTimeOffset now) =>
        [.. chats.SelectMany(chat => chat.Limits.Values).GroupBy(limit => limit.Kind)
            .Select(kind => kind.MaxBy(limit => limit.Said)!)
            .Select(limit => limit.Resets is { } resets && resets <= now ? limit with { State = HexAgentLimitState.Ok, Used = 0, Resets = null, Message = null } : limit)
            .OrderBy(limit => Order(limit.Kind)).ThenBy(limit => limit.Kind, StringComparer.Ordinal)];

    /// <summary>When a limit resets said against now, in 40m, in 3h 10m, or the day and time when it's further off.</summary>
    public static string ResetsIn(DateTimeOffset resets, DateTimeOffset now)
    {
        TimeSpan left = resets - now;
        if (left <= TimeSpan.Zero)
            return "now";
        if (left.TotalMinutes < 60)
            return $"in {Math.Max(1, (int)Math.Ceiling(left.TotalMinutes))}m";
        if (left.TotalHours < 24)
            return $"in {(int)left.TotalHours}h {left.Minutes}m";
        return "on " + resets.ToLocalTime().ToString("ddd HH:mm", CultureInfo.InvariantCulture);
    }

    /// <summary>A limit in a line, its kind, how much is gone and when it resets, what the system said when it's over.</summary>
    public static string LimitLine(HexAgentLimit limit, DateTimeOffset now)
    {
        var parts = new List<string> { KindName(limit.Kind) };
        if (limit.Used >= 0)
            parts.Add($"{Math.Round(limit.Used * 100):0}% used");
        if (limit.Resets is { } resets)
            parts.Add("resets " + ResetsIn(resets, now));
        return string.Join(" · ", parts);
    }

    /// <summary>The quiet row for a limit coming close, hit, or clear again.</summary>
    public static string LimitNote(HexAgentLimit limit, DateTimeOffset now)
    {
        string line = LimitLine(limit, now);
        string said = limit.State switch
        {
            HexAgentLimitState.Hit => "Limit reached, " + line,
            HexAgentLimitState.Warning => "Close to the limit, " + line,
            _ => "Under the limit again, " + line
        };
        return limit.Message is { Length: > 0 } message && limit.State == HexAgentLimitState.Hit ? said + "\n" + message : said;
    }

    /// <summary>The quiet row for a compaction, by itself or asked for, and the tokens it went from and to when said.</summary>
    public static string CompactionNote(string trigger, long before, long after)
    {
        string how = trigger == "manual" ? "Context compacted on request" : "Context compacted automatically";
        if (before > 0 && after > 0)
            return $"{how}, {Tokens(before)} to {Tokens(after)} tokens";
        if (before > 0)
            return $"{how}, from {Tokens(before)} tokens";
        return how;
    }

    /// <summary>The quiet row for a retry, which try of how many, why and how long it waits first.</summary>
    public static string RetryNote(int attempt, int most, double delaySeconds, string why)
    {
        string said = most > 0 ? $"Retrying, attempt {attempt} of {most}" : $"Retrying, attempt {attempt}";
        if (why.Length > 0)
            said += ", " + why;
        if (delaySeconds >= 1)
            said += $", next in {delaySeconds:0}s";
        return said;
    }

    /// <summary>Tokens said short, 1.2k, 180k, 1.1M, 2.4B.</summary>
    public static string Tokens(long tokens) =>
        tokens >= 1_000_000_000 ? (tokens / 1_000_000_000.0).ToString("0.#", CultureInfo.InvariantCulture) + "B"
        : tokens >= 1_000_000 ? (tokens / 1_000_000.0).ToString("0.#", CultureInfo.InvariantCulture) + "M"
        : tokens >= 10_000 ? (tokens / 1000.0).ToString("0", CultureInfo.InvariantCulture) + "k"
        : tokens >= 1000 ? (tokens / 1000.0).ToString("0.#", CultureInfo.InvariantCulture) + "k"
        : tokens.ToString(CultureInfo.InvariantCulture);
}
