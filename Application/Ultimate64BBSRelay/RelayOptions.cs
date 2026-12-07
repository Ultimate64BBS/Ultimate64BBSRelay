namespace Ultimate64BBSRelay;

/// <summary>
/// Settings read from the "Relay" section of appsettings.json.
/// </summary>
public sealed class RelayOptions
{
    /// <summary>Port callers connect to (the public side).</summary>
    public int CallerPort { get; set; } = 23;

    /// <summary>
    /// Port for SSH callers. 0 (the default) turns SSH off. SSH callers need no
    /// password and no key: the relay accepts any SSH client and hands it to the
    /// BBS like a raw TCP caller (the BBS does its own logon). Use a port other
    /// than 22 if Windows' own OpenSSH server is installed.
    /// </summary>
    public int SshPort { get; set; } = 0;

    /// <summary>
    /// Folder for the SSH host keys, created on first start. Empty: the
    /// Ultimate64BBSRelay folder under the common application data folder
    /// (C:\ProgramData\Ultimate64BBSRelay). Keep these files: a new key makes every
    /// SSH client warn that the server changed.
    /// </summary>
    public string SshHostKeyFolder { get; set; } = "";

    /// <summary>
    /// Seconds of quiet before the SSH library probes an SSH caller with a keepalive,
    /// and gives up on a caller that answers none. 0 (the default) turns probing off:
    /// an idle SSH caller then stays connected until it hangs up or its TCP connection
    /// breaks.
    /// </summary>
    public int SshKeepaliveSeconds { get; set; } = 0;

    /// <summary>Port the BBS dials out to and waits on.</summary>
    public int BbsPort { get; set; } = 6400;

    /// <summary>
    /// How long a caller waits for the BBS to come back when it is not
    /// connected and not in a call, for example while it redials after the
    /// previous caller hung up. After this the caller gets the Offline message.
    /// </summary>
    public int ReconnectGraceSeconds { get; set; } = 5;

    /// <summary>
    /// Line sent to the BBS when a caller is handed to it. The BBS treats it
    /// like a modem's CONNECT result code.
    /// </summary>
    public string BbsConnectLine { get; set; } = "CONNECT\r\n";

    /// <summary>
    /// How long to watch a new caller for telnet negotiation before joining
    /// them to the BBS. Telnet clients (SyncTERM, PuTTY, Windows telnet) send
    /// IAC negotiation as soon as they connect; raw TCP clients (most C64
    /// Wi-Fi modems) send nothing. When this is above 0, the BBS gets
    /// "CONNECT TELNET" or "CONNECT RAW" instead of plain "CONNECT", so it
    /// can turn telnet handling on or off for that call. 0 turns detection off.
    /// </summary>
    public int TelnetDetectMilliseconds { get; set; } = 0;

    /// <summary>
    /// Modem link only. A caller is answered only once the BBS has sent no
    /// modem commands for this long, so a caller never sees the BBS's reset
    /// and init commands (ATZ, ATE0V0...) that it sends after each call.
    /// </summary>
    public int AnswerQuietMilliseconds { get; set; } = 1000;

    /// <summary>
    /// Modem link only. After a call the BBS resets and sets up its modem
    /// again, ending with ATS0=n; a caller who arrives before that is held
    /// until it is done. If the BBS sends no commands for this many seconds,
    /// the caller is answered anyway.
    /// </summary>
    public int ReinitWaitSeconds { get; set; } = 30;

    /// <summary>
    /// Modem link only, for troubleshooting: logs every chunk of call data
    /// in hex, both ways (what the caller sent, what the BBS got after
    /// telnet handling, and what the BBS sent). Busy; leave it off normally.
    /// </summary>
    public bool TraceData { get; set; } = false;

    /// <summary>
    /// Where TraceData writes, instead of the event log: a text file, one
    /// line per chunk with the time. A relative path is relative to the
    /// relay's folder. Empty: the event log.
    /// </summary>
    public string TraceFile { get; set; } = "";

    /// <summary>
    /// Modem link only. Time between raising carrier and sending CONNECT.
    /// Image BBS refreshes its carrier flag only now and then, and checks it
    /// right after CONNECT; with no gap it still reads "no carrier" and sends
    /// the modem an "at", which the caller sees.
    /// </summary>
    public int CarrierToConnectMilliseconds { get; set; } = 500;

    /// <summary>
    /// Mux mode only. Output a node's caller has not yet taken, in bytes. A
    /// caller that falls this far behind is hung up, so one slow caller can
    /// not use up the relay's memory or hold up the other nodes.
    /// </summary>
    public int MuxNodeBufferBytes { get; set; } = 16384;

    /// <summary>Mux mode only. A BBS that has said nothing for this long is sent a ping.</summary>
    public int MuxPingSeconds { get; set; } = 60;

    /// <summary>Mux mode only. A BBS that does not answer a ping within this long is disconnected.</summary>
    public int MuxPongSeconds { get; set; } = 10;

    /// <summary>
    /// Mux version 2 only. After the BBS connection ends, the boards' own listeners (their Telnet and SSH
    /// ports and the shared menu ports) stay open this many seconds, so a caller during a short outage gets
    /// the board's Offline text instead of a refused connection. Then they close; a BBS that comes back
    /// registers them again.
    /// </summary>
    public int BoardListenerGraceSeconds { get; set; } = 1800;

    /// <summary>Mux version 2 only. How long a caller may sit at the board menu before it is closed.</summary>
    public int MenuTimeoutSeconds { get; set; } = 60;

    public RelayMessages Messages { get; set; } = new();
}

/// <summary>
/// Text sent to callers. Each is sent as-is, one byte per character
/// (Latin-1), so \r\n line endings and \u00XX escapes for PETSCII or CP437
/// codes work. An empty string sends nothing.
/// </summary>
public sealed class RelayMessages
{
    /// <summary>Sent to the caller just before they are joined to the BBS.</summary>
    public string Connected { get; set; } = "Connecting...\r\n";

    /// <summary>Sent when the BBS is on a call with someone else.</summary>
    public string Busy { get; set; } = "the bbs is busy with another caller. please try again soon.\r\n";

    /// <summary>Sent when the BBS is not connected to the relay.</summary>
    public string Offline { get; set; } = "the bbs is offline right now. please try again later.\r\n";

    /// <summary>Sent after the Busy or Offline text: the caller presses a key before the line drops (terminals close the window at once). Empty: no wait.</summary>
    public string PressAnyKey { get; set; } = "\r\npress any key to exit...";

    /// <summary>How long the relay waits for that key.</summary>
    public int PressAnyKeySeconds { get; set; } = 60;
}
