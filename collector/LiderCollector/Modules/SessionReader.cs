using System.Runtime.InteropServices;
using System.Text.Json.Serialization;

namespace LiderCollector.Modules;

/// <summary>One user session of the machine as reported to the server (no passwords, no tokens, no client IP).</summary>
public sealed class SessionInfo
{
    [JsonPropertyName("user")]      public string User { get; set; } = "";
    [JsonPropertyName("domain")]    public string? Domain { get; set; }
    /// <summary>console | rdp | other</summary>
    [JsonPropertyName("type")]      public string Type { get; set; } = "other";
    /// <summary>active | disconnected | idle | other</summary>
    [JsonPropertyName("state")]     public string State { get; set; } = "other";
    [JsonPropertyName("session_id")] public int SessionId { get; set; }
    /// <summary>Name of the remote client machine for an RDP session (as the client announces it); null for a local session.</summary>
    [JsonPropertyName("client")]    public string? Client { get; set; }
}

/// <summary>Pure rules for the session list: which sessions are real user sessions and how they are classified. The Windows call itself is in <see cref="SessionReader"/>.</summary>
public static class SessionRules
{
    /// <summary>console = the machine's own screen, rdp = Remote Desktop (WinStation "RDP-Tcp#n"), other = anything else (ICA, virtual channels...).</summary>
    public static string TypeOf(string? winStationName)
    {
        if (string.IsNullOrWhiteSpace(winStationName)) return "other";
        string n = winStationName.Trim();
        if (n.Equals("Console", StringComparison.OrdinalIgnoreCase)) return "console";
        if (n.StartsWith("RDP", StringComparison.OrdinalIgnoreCase)) return "rdp";
        return "other";
    }

    /// <summary>WTS_CONNECTSTATE_CLASS: 0 active, 1 connected, 4 disconnected, 5 idle, 6 listen, 7 reset, 8 down, 9 init.</summary>
    public static string StateOf(int wtsState) => wtsState switch { 0 => "active", 1 => "active", 4 => "disconnected", 5 => "idle", _ => "other" };

    /// <summary>
    /// The user sessions: those with a user name. Service / listener sessions (session 0, "services", an empty user) are not users and are dropped. The same user in the same state and type
    /// is listed once per session id. Sorted active first.
    /// </summary>
    public static List<SessionInfo> UserSessions(IEnumerable<SessionInfo> raw)
    {
        var list = raw.Where(s => !string.IsNullOrWhiteSpace(s.User) && s.SessionId != 0 && !s.User.Equals("SYSTEM", StringComparison.OrdinalIgnoreCase)).GroupBy(s => s.SessionId).Select(g => g.First()).ToList();
        int Rank(SessionInfo s) => s.State == "active" ? 0 : s.State == "idle" ? 1 : s.State == "disconnected" ? 2 : 3;
        return list.OrderBy(Rank).ThenBy(s => s.SessionId).ToList();
    }

    /// <summary>The last user that logged on interactively (LogonUI): "DOMAIN\user" when the system keeps it, else null. Empty placeholders are null.</summary>
    public static string? LastLogon(string? samUser, string? displayUser)
    {
        string? pick = !string.IsNullOrWhiteSpace(samUser) ? samUser : displayUser;
        return string.IsNullOrWhiteSpace(pick) ? null : pick.Trim();
    }
}

/// <summary>Reads the session list with the Remote Desktop Services API (read only). Any failure returns an empty list: a host without the service simply reports no sessions.</summary>
public static class SessionReader
{
    private const int WTSSessionInfoLevel = 0;
    private const int WTSUserName = 5, WTSWinStationName = 6, WTSDomainName = 7, WTSClientName = 10;

    // The Unicode (W) entry points: the ANSI ones return one byte per character, which read as UTF-16 turned "UCI" into "䍕I" on the pilot computer.
    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct WtsSessionInfoNative { public int SessionId; [MarshalAs(UnmanagedType.LPWStr)] public string WinStationName; public int State; }

    [DllImport("wtsapi32.dll", EntryPoint = "WTSEnumerateSessionsW", CharSet = CharSet.Unicode, SetLastError = true)] private static extern bool WTSEnumerateSessions(IntPtr hServer, int reserved, int version, out IntPtr ppSessionInfo, out int pCount);
    [DllImport("wtsapi32.dll", EntryPoint = "WTSQuerySessionInformationW", CharSet = CharSet.Unicode, SetLastError = true)] private static extern bool WTSQuerySessionInformation(IntPtr hServer, int sessionId, int infoClass, out IntPtr buffer, out int bytes);
    [DllImport("wtsapi32.dll")] private static extern void WTSFreeMemory(IntPtr memory);

    private static string? Query(int sessionId, int infoClass)
    {
        if (!WTSQuerySessionInformation(IntPtr.Zero, sessionId, infoClass, out var buf, out _)) return null;
        try { var s = Marshal.PtrToStringUni(buf); return string.IsNullOrWhiteSpace(s) ? null : s.Trim(); }
        finally { WTSFreeMemory(buf); }
    }

    public static List<SessionInfo> Read()
    {
        var raw = new List<SessionInfo>();
        try
        {
            if (!WTSEnumerateSessions(IntPtr.Zero, 0, 1, out var ptr, out int count)) return raw;
            try
            {
                int size = Marshal.SizeOf<WtsSessionInfoNative>();
                for (int i = 0; i < count; i++)
                {
                    var si = Marshal.PtrToStructure<WtsSessionInfoNative>(IntPtr.Add(ptr, i * size));
                    string? user = Query(si.SessionId, WTSUserName);
                    if (user is null) continue;
                    string type = SessionRules.TypeOf(si.WinStationName ?? Query(si.SessionId, WTSWinStationName));
                    raw.Add(new SessionInfo
                    {
                        User = user, Domain = Query(si.SessionId, WTSDomainName), Type = type, State = SessionRules.StateOf(si.State), SessionId = si.SessionId,
                        Client = type == "rdp" ? Query(si.SessionId, WTSClientName) : null,
                    });
                }
            }
            finally { WTSFreeMemory(ptr); }
        }
        catch { /* no Remote Desktop Services API: no sessions */ }
        return SessionRules.UserSessions(raw);
    }
}
