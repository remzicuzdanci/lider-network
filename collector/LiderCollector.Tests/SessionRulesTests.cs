using LiderCollector.Modules;
using Xunit;

namespace LiderCollector.Tests;

/// <summary>Session classification and filtering (fixtures) plus the real read on this machine.</summary>
public class SessionRulesTests
{
    [Fact]
    public void Console_and_remote_desktop_are_told_apart_and_unknown_stations_are_other()
    {
        Assert.Equal("console", SessionRules.TypeOf("Console")); Assert.Equal("console", SessionRules.TypeOf("console"));
        Assert.Equal("rdp", SessionRules.TypeOf("RDP-Tcp#3")); Assert.Equal("rdp", SessionRules.TypeOf("rdp-tcp#0"));
        Assert.Equal("other", SessionRules.TypeOf("ICA-tcp#1")); Assert.Equal("other", SessionRules.TypeOf("services")); Assert.Equal("other", SessionRules.TypeOf(null)); Assert.Equal("other", SessionRules.TypeOf(" "));
        Assert.Equal("active", SessionRules.StateOf(0)); Assert.Equal("disconnected", SessionRules.StateOf(4)); Assert.Equal("idle", SessionRules.StateOf(5)); Assert.Equal("other", SessionRules.StateOf(6));
    }

    [Fact]
    public void Only_real_user_sessions_are_kept_active_first_without_duplicates()
    {
        var raw = new[]
        {
            new SessionInfo { SessionId = 0, User = "SYSTEM", Type = "other", State = "active" },        // services
            new SessionInfo { SessionId = 2, User = "ali", Type = "rdp", State = "disconnected" },
            new SessionInfo { SessionId = 1, User = "veli", Type = "console", State = "active" },
            new SessionInfo { SessionId = 3, User = "", Type = "other", State = "other" },               // listener: no user
            new SessionInfo { SessionId = 1, User = "veli", Type = "console", State = "active" },        // duplicate id
            new SessionInfo { SessionId = 5, User = "SYSTEM", Type = "other", State = "active" },
        };
        var r = SessionRules.UserSessions(raw);
        Assert.Equal(new[] { 1, 2 }, r.Select(s => s.SessionId).ToArray());
        Assert.Equal("console", r[0].Type); Assert.Equal("disconnected", r[1].State);
    }

    [Fact]
    public void The_last_logon_prefers_the_sam_name_and_empty_values_are_null()
    {
        Assert.Equal("LABDOM\\ali", SessionRules.LastLogon("LABDOM\\ali", "ali@labdom.test")); Assert.Equal("ali@x", SessionRules.LastLogon(null, "ali@x"));
        Assert.Null(SessionRules.LastLogon(null, null)); Assert.Null(SessionRules.LastLogon("  ", ""));
    }

    [Fact]
    public void The_real_session_read_on_this_machine_never_throws_and_lists_no_service_sessions()
    {
        var s = SessionReader.Read();
        Assert.All(s, x => { Assert.NotEqual(0, x.SessionId); Assert.False(string.IsNullOrWhiteSpace(x.User)); Assert.Contains(x.Type, new[] { "console", "rdp", "other" }); });
    }
}
