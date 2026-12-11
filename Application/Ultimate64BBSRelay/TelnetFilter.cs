namespace Ultimate64BBSRelay;

/// <summary>
/// The server side of telnet, for a caller the relay found to be a telnet
/// client: offers echo, suppress-go-ahead and binary mode, answers the
/// client's option negotiation, removes telnet commands from what the client
/// sends, and doubles $FF in what is sent to it. The BBS behind it sees and
/// sends plain bytes.
/// </summary>
public sealed class TelnetFilter
{
    public const byte IAC = 255, DONT = 254, DO = 253, WONT = 252, WILL = 251, SB = 250, SE = 240;
    public const byte BINARY = 0, ECHO = 1, SGA = 3;

    private readonly bool[] _we = new bool[256];    // options we have on
    private readonly bool[] _they = new bool[256];  // options the client has on
    private readonly bool[] _asked = new bool[256]; // we sent DO, no answer yet
    private int _state;                             // 0 data, 1 after IAC, 2 option verb, 3 in SB, 4 IAC in SB
    private byte _verb;
    private bool _afterCr;
    private uint _hist;                             // the last data bytes (newest in the low byte), to spot the start of a ZMODEM transfer
    private long _rawUntil;                         // while a ZMODEM transfer is on (until it has been quiet for RawQuietMs), data bytes are never changed

    /// <summary>Reports what the client negotiates (for the log); null: nothing.</summary>
    public Action<string>? Trace { get; set; }
    /// <summary>The clock in milliseconds (a test can set it).</summary>
    public Func<long> Clock { get; set; } = () => Environment.TickCount64;
    public const int RawQuietMs = 3000;

    /// <summary>True while a ZMODEM transfer is on: some clients (SyncTERM) send file data without agreeing to telnet binary mode, and then CR NUL and CR LF are data.</summary>
    public bool Raw => Clock() < _rawUntil;

    private static bool WeMay(byte o) => o is BINARY or ECHO or SGA;
    private static bool TheyMay(byte o) => o is BINARY or SGA;

    /// <summary>What to send the client first: we echo, no go-ahead, binary both ways.</summary>
    public byte[] Offer()
    {
        _we[ECHO] = _we[SGA] = _we[BINARY] = true;
        _asked[SGA] = _asked[BINARY] = true;           // on once the client says WILL
        return new byte[]
        {
            IAC, WILL, ECHO, IAC, WILL, SGA, IAC, DO, SGA,
            IAC, WILL, BINARY, IAC, DO, BINARY,
        };
    }

    /// <summary>
    /// Bytes from the client: data goes to <paramref name="data"/>, answers to
    /// its negotiation to <paramref name="reply"/>.
    /// </summary>
    public void FromClient(ReadOnlySpan<byte> input, List<byte> data, List<byte> reply)
    {
        foreach (byte b in input)
        {
            switch (_state)
            {
                case 0:
                    if (b == IAC) { _state = 1; break; }
                    // CR NUL / CR LF is just CR, but only in text mode: in
                    // binary mode (a file upload) every byte is data
                    _hist = (_hist << 8) | b;
                    // ZPAD ZDLE B (the end of **ZDLE B, a hex header), or ZPAD ZDLE A / C (a binary header): ZMODEM
                    if ((_hist & 0xFFFFFF) is 0x2A1842 or 0x2A1841 or 0x2A1843) _rawUntil = Clock() + RawQuietMs;
                    else if (Clock() < _rawUntil) _rawUntil = Clock() + RawQuietMs;
                    bool bin = _they[BINARY] || Raw;
                    if (_afterCr && !bin && (b == 0 || b == 10)) { _afterCr = false; break; }
                    _afterCr = b == 13 && !bin;
                    data.Add(b);
                    break;
                case 1:
                    _state = 0;
                    if (b == IAC) { _afterCr = false; data.Add(IAC); }
                    else if (b is DO or DONT or WILL or WONT) { _verb = b; _state = 2; }
                    else if (b == SB) _state = 3;
                    break;                                  // other commands (NOP, AYT...) are dropped
                case 2:
                    _state = 0;
                    Negotiate(_verb, b, reply);
                    break;
                case 3:
                    if (b == IAC) _state = 4;
                    break;
                case 4:
                    _state = b == SE ? 0 : 3;
                    break;
            }
        }
    }

    private void Negotiate(byte verb, byte opt, List<byte> reply)
    {
        Trace?.Invoke($"client {(verb == DO ? "DO" : verb == DONT ? "DONT" : verb == WILL ? "WILL" : "WONT")} {opt}");
        switch (verb)
        {
            case DO:
                if (WeMay(opt)) { if (!_we[opt]) { _we[opt] = true; reply.AddRange(new[] { IAC, WILL, opt }); } }
                else reply.AddRange(new[] { IAC, WONT, opt });
                break;
            case DONT:
                if (_we[opt]) { _we[opt] = false; reply.AddRange(new[] { IAC, WONT, opt }); }
                break;
            case WILL:
                if (TheyMay(opt))
                {
                    if (!_they[opt] && !_asked[opt]) reply.AddRange(new[] { IAC, DO, opt });
                    _they[opt] = true;                      // (an answer to our DO needs none)
                    _asked[opt] = false;
                }
                else reply.AddRange(new[] { IAC, DONT, opt });
                break;
            case WONT:
                if (_they[opt]) { _they[opt] = false; reply.AddRange(new[] { IAC, DONT, opt }); }
                _asked[opt] = false;                        // (a refusal of our DO needs none)
                break;
        }
    }

    /// <summary>Data for the client, with $FF doubled.</summary>
    public static void ToClient(ReadOnlySpan<byte> input, List<byte> output)
    {
        foreach (byte b in input)
        {
            output.Add(b);
            if (b == IAC) output.Add(IAC);
        }
    }
}
