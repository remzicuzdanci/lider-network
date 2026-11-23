using System.Diagnostics.Eventing.Reader;
using System.Globalization;
using System.Xml.Linq;

namespace LiderCollector.Dlp;

/// <summary>
/// Remote Desktop (RDP) sessions on this computer, from the Windows log Microsoft-Windows-TerminalServices-LocalSessionManager/Operational:
/// 21 = session logon succeeded, 23 = logoff, 24 = disconnected, 25 = reconnected. Metadata only: who, which session, from which client address, when. No screen, keystroke or clipboard
/// content is read; the Collector only READS the log. Console (local) sessions are ignored: only sessions that came from a network address are RDP. Pure parser: XML in, event out.
/// </summary>
public static class RdpSessionParser
{
    public const string Channel = "Microsoft-Windows-TerminalServices-LocalSessionManager/Operational";
    private static readonly Dictionary<int, string> Actions = new() { [21] = "logon", [23] = "logoff", [24] = "disconnect", [25] = "reconnect" };
    public const string XPathIds = "(EventID=21 or EventID=23 or EventID=24 or EventID=25)";

    /// <param name="addressMode">full (default) = the client address is sent | none = it is dropped</param>
    public static DlpEvent? Parse(string xml, string addressMode = "full")
    {
        try
        {
            var root = XDocument.Parse(xml).Root; if (root is null) return null;
            XElement? Sys(string n) => root.Descendants().FirstOrDefault(e => e.Name.LocalName == n && e.Ancestors().Any(a => a.Name.LocalName == "System"));
            XElement? Data(string n) => root.Descendants().FirstOrDefault(e => e.Name.LocalName == n && e.Ancestors().Any(a => a.Name.LocalName == "UserData"));
            if (!int.TryParse(Sys("EventID")?.Value, out int id) || !Actions.TryGetValue(id, out var action)) return null;
            if (!DateTime.TryParse(Sys("TimeCreated")?.Attribute("SystemTime")?.Value, CultureInfo.InvariantCulture, DateTimeStyles.AdjustToUniversal | DateTimeStyles.AssumeUniversal, out var when)) return null;
            long.TryParse(Sys("EventRecordID")?.Value, out long rec);
            string? addr = Clean(Data("Address")?.Value, 64);
            if (string.IsNullOrWhiteSpace(addr) || addr.Equals("LOCAL", StringComparison.OrdinalIgnoreCase) || addr.Equals("-", StringComparison.Ordinal)) return null;   // a console session is not RDP
            string? user = Clean(Data("User")?.Value, 190);
            int.TryParse(Data("SessionID")?.Value, out int session);
            string? computer = Clean(Sys("Computer")?.Value, 190);
            var data = new Dictionary<string, object?> { ["user"] = user, ["session_id"] = (long)session, ["action"] = action, ["address"] = addressMode == "none" ? null : addr, ["event_id"] = (long)id };
            if (rec > 0) data["record_id"] = rec;
            return new DlpEvent(DlpEvent.MakeUid("rdp", computer, rec, when.Ticks, id, session), "rdp_session", when, computer, data);
        }
        catch { return null; }
    }

    private static string? Clean(string? s, int max) { if (string.IsNullOrWhiteSpace(s)) return null; s = new string(s.Where(c => !char.IsControl(c)).ToArray()).Trim(); return s.Length > max ? s[..max] : s; }
}

public sealed class RdpSessionSource : IDlpSource
{
    public string Name => "rdp";
    public bool IsEnabled(DlpConfig cfg) => cfg.Rdp.Enabled;

    public bool Prepare(DlpConfig cfg, out string? problem)
    {
        problem = null;
        try { using var c = new EventLogConfiguration(RdpSessionParser.Channel); if (c.IsEnabled) return true; problem = "the Windows Remote Desktop session log is switched off"; return false; }
        catch (Exception ex) { problem = "Remote Desktop session log unavailable: " + ex.Message; return false; }
    }

    public IReadOnlyList<(long Position, DlpEvent Event)> ReadNew(long afterPosition, int max, DlpConfig cfg)
    {
        string xpath = afterPosition > 0
            ? $"*[System[{RdpSessionParser.XPathIds} and (EventRecordID > {afterPosition})]]"
            : $"*[System[{RdpSessionParser.XPathIds} and TimeCreated[timediff(@SystemTime) <= {(long)Math.Max(1, cfg.Rdp.BackfillHours) * 3600 * 1000}]]]";
        var result = new List<(long, DlpEvent)>();
        using var reader = new EventLogReader(new EventLogQuery(RdpSessionParser.Channel, PathType.LogName, xpath));
        for (EventRecord? rec = reader.ReadEvent(); rec is not null && result.Count < max; rec = reader.ReadEvent())
        {
            using (rec)
            {
                string xml = rec.ToXml(); long id = rec.RecordId ?? PrintJobParser.RecordId(xml);
                var e = RdpSessionParser.Parse(xml, cfg.Rdp.AddressMode);
                if (e is not null) result.Add((id, e));
                else if (id > 0) result.Add((id, new DlpEvent(DlpEvent.MakeUid("skip", id), "skipped", DateTime.UtcNow, null, new Dictionary<string, object?>())));   // local console session / unparsable: advance, never send
            }
        }
        return result;
    }
}
