using LiderCollector.Modules;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace LiderCollector.Tests;

/// <summary>The event log stream reports how each log was read instead of treating an unreadable log as "no events".</summary>
public class EventLogHealthTests
{
    [Fact]
    public async Task The_run_reports_every_log_it_read_and_how_many_events_it_found()
    {
        var m = new EventLogModule(NullLogger<EventLogModule>.Instance, new CollectorState());
        Assert.Null(m.LastReport);                                           // nothing has run yet: nothing is claimed
        var res = await m.RunAsync(CancellationToken.None);
        Assert.NotNull(res); Assert.NotNull(m.LastReport);
        var r = m.LastReport!;
        Assert.Contains(r.Status, new[] { ModuleReport.Success, ModuleReport.Partial, ModuleReport.Failed });
        Assert.True(r.Sources.ContainsKey("System") || r.Sources.ContainsKey("Application"));
        Assert.True(r.Sources.ContainsKey("events"));
        foreach (var (k, v) in r.Sources) if (k is "System" or "Application") Assert.True(v == "ok" || v.Contains(':'), "a log is either ok or carries its error text");
        if (r.Status == ModuleReport.Success) Assert.Null(r.Error);
        else Assert.False(string.IsNullOrWhiteSpace(r.Error));                // a problem always says why
    }

    [Fact]
    public void Disabled_and_unsupported_reports_carry_their_reason_and_are_never_failures()
    {
        var d = ModuleReport.ForDisabled(); var u = ModuleReport.ForUnsupported("Sayaçlar bu cihazda yok");
        Assert.Equal("disabled", d.Status); Assert.Equal("unsupported", u.Status);
        Assert.False(string.IsNullOrWhiteSpace(d.Error)); Assert.Equal("Sayaçlar bu cihazda yok", u.Error);
        Assert.NotEqual(ModuleReport.Failed, d.Status); Assert.NotEqual(ModuleReport.Failed, u.Status);
    }
}
