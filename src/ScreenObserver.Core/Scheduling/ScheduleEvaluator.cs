using System.Globalization;
using ScreenObserver.Core.Config;

namespace ScreenObserver.Core.Scheduling;

/// <summary>
/// Pure schedule evaluation (PLN-001 §3.2). No I/O, no clock access — fully unit-testable.
/// Priority: exception dates &gt; manual override &gt; date rules &gt; weekday rules.
/// Multiple active rules: monitors union, audio from the highest-priority rule (date rules rank above weekday rules on ties).
/// </summary>
public static class ScheduleEvaluator
{
    public enum ManualState
    {
        None = 0,
        ForcedOn = 1,
        ForcedOff = 2,
    }

    /// <summary>Evaluate the plan that should be active at the given local time.</summary>
    public static ActivePlan Evaluate(ScheduleConfig schedule, DateTime localNow, ManualState manual)
    {
        ArgumentNullException.ThrowIfNull(schedule);

        // 1. Exception dates: whole-day ban, highest priority.
        if (IsExceptionDate(schedule.Exceptions, DateOnly.FromDateTime(localNow)))
        {
            return new ActivePlan(false, Array.Empty<string>(), null, null, "exception-day");
        }

        // 2. Manual override.
        if (manual == ManualState.ForcedOff)
        {
            return new ActivePlan(false, Array.Empty<string>(), null, null, "manual-off");
        }
        if (manual == ManualState.ForcedOn)
        {
            var m = schedule.Manual;
            return new ActivePlan(true, NormalizeMonitors(m.DefaultMonitors), m.DefaultAudio.System, m.DefaultAudio.Mic, "manual");
        }

        // 3. Collect active rules.
        List<ScheduleRule> active = new();
        foreach (var rule in schedule.Rules)
        {
            if (!rule.Enabled) continue;
            if (RuleActiveAt(rule, localNow)) active.Add(rule);
        }

        if (active.Count == 0)
        {
            return ActivePlan.Inactive;
        }

        // Highest priority wins for audio; date-specific rules rank above weekday rules on priority ties.
        var winner = active
            .OrderByDescending(r => r.Priority)
            .ThenByDescending(r => RuleIsDateSpecific(r, localNow))
            .ThenBy(r => r.Name, StringComparer.Ordinal)
            .First();

        var monitors = active.SelectMany(r => NormalizeMonitors(r.Monitors)).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        if (monitors.Count == 0) monitors = new List<string> { "primary" };

        return new ActivePlan(true, monitors, winner.Audio.System, winner.Audio.Mic, winner.Name);
    }

    /// <summary>
    /// The next local time (aligned to the minute, strictly after <paramref name="localNow"/>) at which
    /// evaluation could change (window boundaries, midnights, exception edges). Capped at +8 days.
    /// </summary>
    public static DateTime NextChange(ScheduleConfig schedule, DateTime localNow)
    {
        ArgumentNullException.ThrowIfNull(schedule);
        var candidates = new List<DateTime>();

        for (int dayOffset = 0; dayOffset <= 2; dayOffset++)
        {
            var day = localNow.Date.AddDays(dayOffset);
            foreach (var rule in schedule.Rules)
            {
                if (!rule.Enabled) continue;
                foreach (var w in rule.Windows)
                {
                    if (TryParseTime(w.From, out var from) && TryParseTime(w.To, out var to))
                    {
                        candidates.Add(day + from.ToTimeSpan());
                        candidates.Add(day + to.ToTimeSpan());
                        if (to < from)
                        {
                            // cross-midnight: tail boundary falls on the next date
                            candidates.Add(day.AddDays(1) + to.ToTimeSpan());
                        }
                    }
                }
            }
            candidates.Add(day.AddDays(1)); // midnight
        }

        foreach (var ex in schedule.Exceptions)
        {
            foreach (var d in ex.Dates)
            {
                if (TryParseDateOrRange(d, out var from, out var to))
                {
                    candidates.Add(from.ToDateTime(TimeOnly.MinValue));
                    candidates.Add(to.AddDays(1).ToDateTime(TimeOnly.MinValue));
                }
            }
        }

        var floor = AlignUpToMinute(localNow);
        var next = candidates.Where(c => c > floor).DefaultIfEmpty(floor.AddDays(8)).Min();
        return next;
    }

    private static DateTime AlignUpToMinute(DateTime t)
    {
        var floor = new DateTime(t.Year, t.Month, t.Day, t.Hour, t.Minute, 0, t.Kind);
        return t > floor ? floor.AddMinutes(1) : floor;
    }

    internal static bool IsExceptionDate(IEnumerable<ExceptionDay> exceptions, DateOnly day)
    {
        foreach (var ex in exceptions)
        {
            foreach (var d in ex.Dates)
            {
                if (TryParseDateOrRange(d, out var from, out var to) && day >= from && day <= to)
                {
                    return true;
                }
            }
        }
        return false;
    }

    internal static bool RuleActiveAt(ScheduleRule rule, DateTime localNow)
    {
        var t = new TimeOnly(localNow.Hour, localNow.Minute, localNow.Second);
        var today = DateOnly.FromDateTime(localNow);
        var yesterday = today.AddDays(-1);

        bool dayHit = RuleAppliesToDate(rule, today);
        bool dayBeforeHit = RuleAppliesToDate(rule, yesterday);

        foreach (var w in rule.Windows)
        {
            if (!TryParseTime(w.From, out var from) || !TryParseTime(w.To, out var to))
            {
                continue;
            }
            if (from <= to)
            {
                if (dayHit && t >= from && t < to) return true;
            }
            else
            {
                // crossing midnight
                if (dayHit && t >= from) return true;
                if (dayBeforeHit && t < to) return true;
            }
        }
        return false;
    }

    internal static bool RuleAppliesToDate(ScheduleRule rule, DateOnly day)
    {
        if (rule.Dates.Count > 0)
        {
            var inDates = rule.Dates.Any(d => TryParseDateOrRange(d, out var from, out var to) && day >= from && day <= to);
            if (!inDates) return false;
            // dates act as a filter; empty weekdays = unrestricted
            if (rule.Weekdays.Count == 0) return true;
        }
        if (rule.Weekdays.Count > 0)
        {
            var name = day.ToString("ddd", CultureInfo.InvariantCulture); // Mon, Tue, ...
            return rule.Weekdays.Contains(name, StringComparer.OrdinalIgnoreCase);
        }
        return true; // no restriction
    }

    private static bool RuleIsDateSpecific(ScheduleRule rule, DateTime now)
    {
        return rule.Dates.Count > 0 && RuleAppliesToDate(rule, DateOnly.FromDateTime(now));
    }

    /// <summary>
    /// Human-readable windows active on a given date (for the status page).
    /// Cross-midnight windows show with the next-day tail as "HH:mm–HH:mm+1".
    /// </summary>
    public static List<string> ActiveWindowsOn(ScheduleConfig schedule, DateTime day)
    {
        var result = new List<string>();
        var date = DateOnly.FromDateTime(day);
        if (IsExceptionDate(schedule.Exceptions, date)) return result;
        foreach (var rule in schedule.Rules)
        {
            if (!rule.Enabled) continue;
            if (!RuleAppliesToDate(rule, date)) continue;
            foreach (var w in rule.Windows)
            {
                if (TryParseTime(w.From, out var from) && TryParseTime(w.To, out var to))
                    result.Add(from.ToString("HH:mm", CultureInfo.InvariantCulture) + "–" +
                               to.ToString("HH:mm", CultureInfo.InvariantCulture));
            }
        }
        return result;
    }

    private static List<string> NormalizeMonitors(List<string> monitors)
    {
        var result = new List<string>();
        foreach (var m in monitors)
        {
            var key = m.Trim();
            if (key.Length == 0) continue;
            if (key.Equals("primary", StringComparison.OrdinalIgnoreCase)) key = "primary";
            if (!result.Contains(key, StringComparer.OrdinalIgnoreCase)) result.Add(key);
        }
        return result;
    }

    /// <summary>Parse "HH:mm" (invariant, 24h).</summary>
    public static bool TryParseTime(string text, out TimeOnly time)
    {
        return TimeOnly.TryParseExact(text, "HH:mm", CultureInfo.InvariantCulture, DateTimeStyles.None, out time);
    }

    /// <summary>Parse "yyyy-MM-dd" or "yyyy-MM-dd..yyyy-MM-dd" (invariant, inclusive range).</summary>
    public static bool TryParseDateOrRange(string text, out DateOnly from, out DateOnly to)
    {
        from = default; to = default;
        if (string.IsNullOrWhiteSpace(text)) return false;
        var span = text.AsSpan();
        int sep = span.IndexOf("..");
        if (sep < 0)
        {
            return DateOnly.TryParseExact(span, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out from)
                && (to = from) != default;
        }
        var left = span[..sep].Trim();
        var right = span[(sep + 2)..].Trim();
        return DateOnly.TryParseExact(left, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out from)
            && DateOnly.TryParseExact(right, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out to)
            && from <= to;
    }
}
