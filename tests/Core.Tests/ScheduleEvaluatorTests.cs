using ScreenObserver.Core.Config;
using ScreenObserver.Core.Scheduling;

using Xunit;

namespace Core.Tests;

public class ScheduleEvaluatorTests
{
    private static ScheduleConfig MakeSchedule(params ScheduleRule[] rules) => new()
    {
        Rules = rules.ToList(),
        Exceptions = [],
        Idle = new IdleConfig(),
        Manual = new ManualConfig(),
    };

    private static ScheduleRule Workday(string from, string to, int priority = 0, string? weekdays = null) => new()
    {
        Name = "work",
        Enabled = true,
        Priority = priority,
        Weekdays = (weekdays ?? "Mon Tue Wed Thu Fri").Split(' ').ToList(),
        Dates = [],
        Windows = [new TimeWindow { From = from, To = to }],
        Monitors = [],
        Audio = new AudioSelection { System = true, Mic = false },
    };

    // ---------------------------------------------------------------- basics

    [Fact]
    public void WeekdayRule_Active_InsideWindow()
    {
        // 2026-12-10 is a Thursday.
        var schedule = MakeSchedule(Workday("09:00", "18:00"));
        var plan = ScheduleEvaluator.Evaluate(schedule, new DateTime(2026, 12, 10, 12, 0, 0), ScheduleEvaluator.ManualState.None);

        Assert.True(plan.ShouldRecord);
        Assert.NotNull(plan.SystemAudio);
        Assert.True(plan.SystemAudio!.Value);
        Assert.False(plan.MicAudio!.Value);
        Assert.Contains("work", plan.Source);
    }

    [Fact]
    public void WeekdayRule_Inactive_OutsideWindow()
    {
        var schedule = MakeSchedule(Workday("09:00", "18:00"));
        var plan = ScheduleEvaluator.Evaluate(schedule, new DateTime(2026, 12, 10, 20, 0, 0), ScheduleEvaluator.ManualState.None);
        Assert.False(plan.ShouldRecord);
        Assert.Equal(ActivePlan.Inactive, plan);
    }

    [Fact]
    public void WeekendRule_DoesNotFireOnWeekday()
    {
        var rule = Workday("09:00", "18:00");
        rule.Weekdays = ["Sat", "Sun"];
        var schedule = MakeSchedule(rule);
        var plan = ScheduleEvaluator.Evaluate(schedule, new DateTime(2026, 12, 10, 12, 0, 0), ScheduleEvaluator.ManualState.None);
        Assert.False(plan.ShouldRecord);
    }

    [Fact]
    public void DisabledRule_IsSkipped()
    {
        var rule = Workday("09:00", "18:00");
        rule.Enabled = false;
        var schedule = MakeSchedule(rule);
        var plan = ScheduleEvaluator.Evaluate(schedule, new DateTime(2026, 12, 10, 12, 0, 0), ScheduleEvaluator.ManualState.None);
        Assert.False(plan.ShouldRecord);
    }

    // ---------------------------------------------------------------- boundaries

    [Theory]
    [InlineData("09:00", true)]   // window start inclusive
    [InlineData("08:59", false)]
    [InlineData("17:59", true)]
    [InlineData("18:00", false)]  // window end exclusive
    public void WindowBoundaries(string time, bool expected)
    {
        var schedule = MakeSchedule(Workday("09:00", "18:00"));
        var t = DateTime.ParseExact(time, "HH:mm", System.Globalization.CultureInfo.InvariantCulture);
        var at = new DateTime(2026, 12, 10, t.Hour, t.Minute, 0);
        var plan = ScheduleEvaluator.Evaluate(schedule, at, ScheduleEvaluator.ManualState.None);
        Assert.Equal(expected, plan.ShouldRecord);
    }

    // ---------------------------------------------------------------- cross-midnight

    [Fact]
    public void CrossMidnightWindow_IsActiveBeforeAndAfterMidnight()
    {
        // 22:00 → 06:00 spans two calendar days.
        var schedule = MakeSchedule(Workday("22:00", "06:00"));
        Assert.True(ScheduleEvaluator.Evaluate(schedule, new DateTime(2026, 12, 10, 23, 30, 0), ScheduleEvaluator.ManualState.None).ShouldRecord);
        Assert.True(ScheduleEvaluator.Evaluate(schedule, new DateTime(2026, 12, 11, 2, 0, 0), ScheduleEvaluator.ManualState.None).ShouldRecord);
        Assert.True(ScheduleEvaluator.Evaluate(schedule, new DateTime(2026, 12, 11, 5, 59, 0), ScheduleEvaluator.ManualState.None).ShouldRecord);
        Assert.False(ScheduleEvaluator.Evaluate(schedule, new DateTime(2026, 12, 10, 12, 0, 0), ScheduleEvaluator.ManualState.None).ShouldRecord);
        Assert.False(ScheduleEvaluator.Evaluate(schedule, new DateTime(2026, 12, 11, 12, 0, 0), ScheduleEvaluator.ManualState.None).ShouldRecord);
        // 2026-12-11 is a Friday; Saturday tail (from Friday 22:00) must apply on Sat 01:00.
        Assert.True(ScheduleEvaluator.Evaluate(schedule, new DateTime(2026, 12, 12, 1, 0, 0), ScheduleEvaluator.ManualState.None).ShouldRecord);
    }

    // ---------------------------------------------------------------- exceptions

    [Fact]
    public void ExceptionDay_SuppressesRules_AndManualForcedOn()
    {
        var schedule = MakeSchedule(Workday("09:00", "18:00"));
        schedule.Exceptions = [new ExceptionDay { Dates = ["2026-12-10"], Note = "holiday" }];

        // schedule rule suppressed
        Assert.False(ScheduleEvaluator.Evaluate(schedule, new DateTime(2026, 12, 10, 12, 0, 0), ScheduleEvaluator.ManualState.None).ShouldRecord);
        // manual forced-on also suppressed on exception day
        Assert.False(ScheduleEvaluator.Evaluate(schedule, new DateTime(2026, 12, 10, 12, 0, 0), ScheduleEvaluator.ManualState.ForcedOn).ShouldRecord);
        // manual forced-off is irrelevant (already off)
        Assert.False(ScheduleEvaluator.Evaluate(schedule, new DateTime(2026, 12, 10, 12, 0, 0), ScheduleEvaluator.ManualState.ForcedOff).ShouldRecord);
        // the day after is unaffected
        Assert.True(ScheduleEvaluator.Evaluate(schedule, new DateTime(2026, 12, 11, 12, 0, 0), ScheduleEvaluator.ManualState.None).ShouldRecord);
    }

    [Fact]
    public void ExceptionDay_Range_SuppressesWholeRange()
    {
        var schedule = MakeSchedule(Workday("09:00", "18:00"));
        schedule.Exceptions = [new ExceptionDay { Dates = ["2026-12-10..2026-12-12"], Note = "trip" }];
        Assert.False(ScheduleEvaluator.Evaluate(schedule, new DateTime(2026, 12, 11, 12, 0, 0), ScheduleEvaluator.ManualState.None).ShouldRecord);
        Assert.False(ScheduleEvaluator.Evaluate(schedule, new DateTime(2026, 12, 12, 12, 0, 0), ScheduleEvaluator.ManualState.None).ShouldRecord);
                // Monday after the exception range records again (2026-12-13 is a weekend day).
        Assert.True(ScheduleEvaluator.Evaluate(schedule, new DateTime(2026, 12, 14, 12, 0, 0), ScheduleEvaluator.ManualState.None).ShouldRecord);
    }

    // ---------------------------------------------------------------- manual

    [Fact]
    public void ManualForcedOn_ActivatesWhenNoRuleActive()
    {
        var schedule = MakeSchedule(Workday("09:00", "18:00"));
        var plan = ScheduleEvaluator.Evaluate(schedule, new DateTime(2026, 12, 10, 20, 0, 0), ScheduleEvaluator.ManualState.ForcedOn);
        Assert.True(plan.ShouldRecord);
        Assert.Equal("manual", plan.Source);
        // manual defaults flow through
        Assert.Equal(schedule.Manual.DefaultMonitors, plan.Monitors);
    }

    [Fact]
    public void ManualForcedOff_OverridesActiveRule()
    {
        var schedule = MakeSchedule(Workday("09:00", "18:00"));
        var plan = ScheduleEvaluator.Evaluate(schedule, new DateTime(2026, 12, 10, 12, 0, 0), ScheduleEvaluator.ManualState.ForcedOff);
        Assert.False(plan.ShouldRecord);
    }

    // ---------------------------------------------------------------- priority & winners

    [Fact]
    public void HigherPriority_RuleWinsAudioAndMonitors()
    {
        var low = Workday("09:00", "18:00");
        low.Name = "low";
        low.Priority = 1;
        low.Monitors = ["primary"];
        low.Audio = new AudioSelection { System = false, Mic = false };

        var high = Workday("09:00", "18:00");
        high.Name = "high";
        high.Priority = 5;
        high.Monitors = ["primary"];
        high.Audio = new AudioSelection { System = true, Mic = true };

        var schedule = MakeSchedule(low, high);
        var plan = ScheduleEvaluator.Evaluate(schedule, new DateTime(2026, 12, 10, 12, 0, 0), ScheduleEvaluator.ManualState.None);
        Assert.True(plan.ShouldRecord);
        Assert.Contains("high", plan.Source);
        Assert.True(plan.SystemAudio!.Value);
        Assert.True(plan.MicAudio!.Value);
    }

    [Fact]
    public void MultiRule_MonitorsAreUnioned()
    {
        var a = Workday("09:00", "12:00");
        a.Name = "a";
        a.Monitors = ["primary"];
        var b = Workday("09:00", "12:00");
        b.Name = "b";
        b.Monitors = ["secondary"];

        var schedule = MakeSchedule(a, b);
        var plan = ScheduleEvaluator.Evaluate(schedule, new DateTime(2026, 12, 10, 10, 0, 0), ScheduleEvaluator.ManualState.None);
        Assert.True(plan.ShouldRecord);
        Assert.Contains("primary", plan.Monitors);
        Assert.Contains("secondary", plan.Monitors);
    }

    [Fact]
    public void DateSpecificRule_BeatsWeekdayRule_AtSamePriority()
    {
        var weekday = Workday("09:00", "18:00");
        weekday.Name = "weekday";

        var dateRule = Workday("00:00", "23:59");
        dateRule.Name = "special";
        dateRule.Dates = ["2026-12-10"];
        dateRule.Audio = new AudioSelection { System = true, Mic = true };

        var schedule = MakeSchedule(weekday, dateRule);
        var plan = ScheduleEvaluator.Evaluate(schedule, new DateTime(2026, 12, 10, 12, 0, 0), ScheduleEvaluator.ManualState.None);
        Assert.Contains("special", plan.Source);
        Assert.True(plan.MicAudio!.Value); // only the date rule enables mic
    }

    // ---------------------------------------------------------------- NextChange

    [Fact]
    public void NextChange_EmptySchedule_IsCapped()
    {
        var next = ScheduleEvaluator.NextChange(MakeSchedule(), new DateTime(2026, 12, 10, 12, 0, 0));
        // No rules at all: capped at 8 days out (or earlier alignment).
        Assert.True(next > new DateTime(2026, 12, 10, 12, 0, 0));
        Assert.True(next <= new DateTime(2026, 12, 18, 12, 0, 0));
    }

    [Fact]
    public void NextChange_PointsAtWindowEnd()
    {
        var schedule = MakeSchedule(Workday("09:00", "18:00"));
        var now = new DateTime(2026, 12, 10, 12, 0, 0);
        var next = ScheduleEvaluator.NextChange(schedule, now);
        Assert.Equal(new DateTime(2026, 12, 10, 18, 0, 0), next);
    }

    [Fact]
    public void NextChange_PointsAtNextWindowStart()
    {
        var schedule = MakeSchedule(Workday("09:00", "18:00"));
        var now = new DateTime(2026, 12, 10, 20, 0, 0); // Thursday evening
        var next = ScheduleEvaluator.NextChange(schedule, now);
        // Conservative day boundary first: Friday midnight.
        Assert.Equal(new DateTime(2026, 12, 11, 0, 0, 0), next);
        // From Friday midnight the next activation boundary is 09:00.
        Assert.Equal(new DateTime(2026, 12, 11, 9, 0, 0), ScheduleEvaluator.NextChange(schedule, next));
    }

    [Fact]
    public void NextChange_CrossMidnight_ConsidersNextDayTail()
    {
        var schedule = MakeSchedule(Workday("22:00", "06:00"));
        var now = new DateTime(2026, 12, 10, 23, 30, 0); // Thursday, inside window
        var next = ScheduleEvaluator.NextChange(schedule, now);
        // Conservative day boundary first: Friday midnight (still inside the tail).
        Assert.Equal(new DateTime(2026, 12, 11, 0, 0, 0), next);
        // From Friday midnight the window ends at 06:00.
        Assert.Equal(new DateTime(2026, 12, 11, 6, 0, 0), ScheduleEvaluator.NextChange(schedule, next));
    }

    [Fact]
    public void NextChange_ExceptionDay_BoundaryIsConsidered()
    {
        var schedule = MakeSchedule(Workday("09:00", "18:00"));
        schedule.Exceptions = [new ExceptionDay { Dates = ["2026-12-11"], Note = "" }];
        var now = new DateTime(2026, 12, 10, 12, 0, 0);
        var next = ScheduleEvaluator.NextChange(schedule, now);
        // The exception-day transition matters at midnight into 2026-12-11.
        Assert.Equal(new DateTime(2026, 12, 10, 18, 0, 0), next); // first stop: window end
        var next2 = ScheduleEvaluator.NextChange(schedule, new DateTime(2026, 12, 10, 19, 0, 0));
        Assert.Equal(new DateTime(2026, 12, 11, 0, 0, 0), next2); // then exception start
    }

    // ---------------------------------------------------------------- parsers

    [Theory]
    [InlineData("09:00", true, 9, 0)]
    [InlineData("23:59", true, 23, 59)]
    [InlineData("9:00", false, 0, 0)]    // strict HH:mm
    [InlineData("24:00", false, 0, 0)]
    [InlineData("", false, 0, 0)]
    [InlineData("abc", false, 0, 0)]
    public void TryParseTime_Variants(string text, bool ok, int h, int m)
    {
        var result = ScheduleEvaluator.TryParseTime(text, out var time);
        Assert.Equal(ok, result);
        if (ok)
        {
            Assert.Equal(h, time.Hour);
            Assert.Equal(m, time.Minute);
        }
    }

    [Fact]
    public void TryParseDateOrRange_Single()
    {
        var ok = ScheduleEvaluator.TryParseDateOrRange("2026-12-10", out var from, out var to);
        Assert.True(ok);
        Assert.Equal(new DateOnly(2026, 12, 10), from);
        Assert.Equal(from, to);
    }

    [Fact]
    public void TryParseDateOrRange_RangeInclusive()
    {
        var ok = ScheduleEvaluator.TryParseDateOrRange("2026-12-10..2026-12-12", out var from, out var to);
        Assert.True(ok);
        Assert.Equal(new DateOnly(2026, 12, 10), from);
        Assert.Equal(new DateOnly(2026, 12, 12), to);
    }

    [Theory]
    [InlineData("2026-13-01")]
    [InlineData("10-12-2026")]
    [InlineData("2026-12-10..")]
    [InlineData("..2026-12-10")]
    [InlineData("")]
    public void TryParseDateOrRange_Invalid(string text)
    {
        Assert.False(ScheduleEvaluator.TryParseDateOrRange(text, out _, out _));
    }

    // ---------------------------------------------------------------- status page helper

    [Fact]
    public void ActiveWindowsOn_ListsWindowsAndRespectsExceptions()
    {
        var schedule = MakeSchedule(Workday("09:00", "18:00"));
        var windows = ScheduleEvaluator.ActiveWindowsOn(schedule, new DateTime(2026, 12, 10, 0, 0, 0));
        Assert.Single(windows);
        Assert.Equal("09:00–18:00", windows[0]);

        schedule.Exceptions = [new ExceptionDay { Dates = ["2026-12-10"], Note = "" }];
        Assert.Empty(ScheduleEvaluator.ActiveWindowsOn(schedule, new DateTime(2026, 12, 10, 0, 0, 0)));
    }
}
