using LiderCollector.Dlp;
using Xunit;

namespace LiderCollector.Tests;

public class RdpSessionParserTests
{
    private static string Xml(int id = 21, string user = "UCI\\ali", string session = "2", string address = "10.1.2.3", long rec = 1234, string time = "2026-11-23T08:15:01.1234567Z") => $"""
        <Event xmlns="http://schemas.microsoft.com/win/2004/08/events/event"><System><Provider Name="Microsoft-Windows-TerminalServices-LocalSessionManager"/>
        <EventID>{id}</EventID><TimeCreated SystemTime="{time}"/><EventRecordID>{rec}</EventRecordID><Channel>Microsoft-Windows-TerminalServices-LocalSessionManager/Operational</Channel><Computer>SRV01.uci.local</Computer></System>
        <UserData><EventXML xmlns="Event_NS"><User>{user}</User><SessionID>{session}</SessionID><Address>{address}</Address></EventXML></UserData></Event>
        """;

    [Theory]
    [InlineData(21, "logon")]
    [InlineData(23, "logoff")]
    [InlineData(24, "disconnect")]
    [InlineData(25, "reconnect")]
    public void The_four_session_events_become_rdp_session_events_with_who_session_and_client_address(int id, string action)
    {
        var e = RdpSessionParser.Parse(Xml(id))!;
        Assert.Equal("rdp_session", e.Type); Assert.Equal("SRV01.uci.local", e.Host); Assert.Equal(new DateTime(2026, 11, 23, 8, 15, 1, DateTimeKind.Utc).AddTicks(1234567), e.OccurredUtc);
        Assert.Equal(action, e.Data["action"]); Assert.Equal("UCI\\ali", e.Data["user"]); Assert.Equal(2L, e.Data["session_id"]); Assert.Equal("10.1.2.3", e.Data["address"]); Assert.Equal((long)id, e.Data["event_id"]);
    }

    [Theory]
    [InlineData("LOCAL")]
    [InlineData("local")]
    [InlineData("")]
    [InlineData("-")]
    public void A_console_session_is_not_rdp_and_other_events_are_ignored(string address) => Assert.Null(RdpSessionParser.Parse(Xml(21, address: address)));

    [Fact]
    public void Unknown_event_ids_and_malformed_xml_never_throw_and_return_nothing()
    {
        Assert.Null(RdpSessionParser.Parse(Xml(22))); Assert.Null(RdpSessionParser.Parse("<not xml")); Assert.Null(RdpSessionParser.Parse(""));
        Assert.Null(RdpSessionParser.Parse(Xml(21, time: "garbage")));
    }

    [Fact]
    public void The_address_can_be_dropped_by_policy_and_the_event_id_is_stable_for_the_same_record()
    {
        var a = RdpSessionParser.Parse(Xml(), "none")!; Assert.False(a.Data.ContainsKey("address") && a.Data["address"] is not null);
        Assert.Equal(RdpSessionParser.Parse(Xml())!.Uid, RdpSessionParser.Parse(Xml())!.Uid);          // a re-read after a restart: same id, the server removes the duplicate
        Assert.NotEqual(RdpSessionParser.Parse(Xml(rec: 1))!.Uid, RdpSessionParser.Parse(Xml(rec: 2))!.Uid);
        var wire = System.Text.Json.JsonSerializer.Serialize(RdpSessionParser.Parse(Xml())!.ToWire()); Assert.DoesNotContain("password", wire, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void The_policy_switches_rdp_on_only_with_the_master_switch_and_accepts_only_known_address_modes()
    {
        var c = new DlpConfig(); Assert.False(c.Rdp.Enabled);
        var p = new DlpPolicyDto { Enabled = false, Rdp = new() { Enabled = true, AddressMode = "none" } };
        DlpPolicy.Apply(c, p); Assert.False(c.Rdp.Enabled);
        p.Enabled = true; DlpPolicy.Apply(c, p); Assert.True(c.Rdp.Enabled); Assert.Equal("none", c.Rdp.AddressMode);
        p.Rdp!.AddressMode = "everything"; DlpPolicy.Apply(c, p); Assert.Equal("none", c.Rdp.AddressMode);
        Assert.False(new RdpSessionSource().IsEnabled(new DlpConfig()));
    }
}
