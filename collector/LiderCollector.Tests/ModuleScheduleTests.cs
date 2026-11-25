using LiderCollector.Core;
using Xunit;

namespace LiderCollector.Tests;

/// <summary>Per-module intervals: defaults change nothing, overrides are clamped and sanitised, a module that is not due is simply left out of the cycle.</summary>
public class ModuleScheduleTests
{
    private static (ModuleSchedule s, Func<DateTime> now, Action<int> advance) Make()
    {
        var t = new DateTime(2026, 11, 25, 8, 0, 0, DateTimeKind.Utc);
        return (new ModuleSchedule(() => t), () => t, _ => { });
    }

    [Fact]
    public void Without_overrides_every_module_runs_every_cycle_like_before()
    {
        DateTime t = new(2026, 11, 25, 8, 0, 0, DateTimeKind.Utc);
        var s = new ModuleSchedule(() => t);
        foreach (var m in ModuleSchedule.Schedulable) Assert.True(s.IsDue(m, 14400));     // first run in a process: everything is collected
        foreach (var m in ModuleSchedule.Schedulable) s.MarkRun(m);
        t = t.AddSeconds(14400);
        foreach (var m in ModuleSchedule.Schedulable) Assert.True(s.IsDue(m, 14400));
        t = t.AddSeconds(-14400 + 14395);                                                    // jitter of a few seconds does not skip a cycle
        Assert.True(s.IsDue("system", 14400));
        Assert.Equal(14400, s.TickSeconds(14400));
    }

    [Fact]
    public void An_override_delays_a_module_and_a_shorter_one_shortens_the_wake_up()
    {
        DateTime t = new(2026, 11, 25, 8, 0, 0, DateTimeKind.Utc);
        var s = new ModuleSchedule(() => t);
        Assert.True(s.SetOverrides(new Dictionary<string, int> { ["software"] = 86400, ["services"] = 900 }));
        foreach (var m in ModuleSchedule.Schedulable) s.MarkRun(m);
        t = t.AddSeconds(14400);
        Assert.False(s.IsDue("software", 14400)); Assert.True(s.IsDue("services", 14400)); Assert.True(s.IsDue("system", 14400));
        Assert.Equal(900, s.TickSeconds(14400));
        t = t.AddSeconds(86400 - 14400);
        Assert.True(s.IsDue("software", 14400));
        Assert.False(s.SetOverrides(new Dictionary<string, int> { ["software"] = 86400, ["services"] = 900 }), "same values: no change");
        Assert.True(s.SetOverrides(new Dictionary<string, int>())); Assert.Equal(14400, s.TickSeconds(14400));
    }

    [Fact]
    public void Overrides_are_clamped_and_unknown_or_invalid_entries_are_dropped()
    {
        var o = ModuleSchedule.Sanitize(new Dictionary<string, int> { ["software"] = 5, ["system"] = 9_999_999, ["performance"] = 600, ["bogus"] = 600, ["services"] = 0, ["network"] = -4, ["windows_update"] = 3600 });
        Assert.Equal(new Dictionary<string, int> { ["software"] = 300, ["system"] = 86400, ["windows_update"] = 3600 }, o);
        Assert.Empty(ModuleSchedule.Sanitize(null));
        Assert.Equal(300, new ModuleSchedule().TickSeconds(60));                              // never below the minimum
    }
}
