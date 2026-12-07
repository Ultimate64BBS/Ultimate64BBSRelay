using System.Net.Sockets;
using System.Text;

namespace TelnetRelay;

/// <summary>One board of a version 2 hello: the ports it wants and its own Busy and Offline texts.</summary>
public sealed record MuxBoard(int Index, int TelnetPort, int SshPort, string Name, string Busy, string Offline);

/// <summary>What a version 2 hello asks for: the node count, the shared menu ports and the boards.</summary>
public sealed record MuxHello(int Nodes, int MenuTelnetPort, int MenuSshPort, IReadOnlyList<MuxBoard> Boards)
{
    public const int MaxBoards = 8;

    /// <summary>
    /// Reads the rest of a version 2 hello, after FF 03 02 nodes:
    ///   boards, menu telnet port (2, high first), menu ssh port (2), then for each board
    ///   telnet port (2), ssh port (2), name length + name, busy length + busy, offline length + offline.
    /// Null if it is short or wrong.
    /// </summary>
    public static async Task<MuxHello?> ReadAsync(Socket bbs, int nodes, int perReadMilliseconds, CancellationToken ct)
    {
        var head = await ReadExactAsync(bbs, 5, perReadMilliseconds, ct);
        if (head == null || head[0] == 0 || head[0] > MaxBoards) return null;
        var boards = new List<MuxBoard>();
        for (int i = 0; i < head[0]; i++)
        {
            var ports = await ReadExactAsync(bbs, 4, perReadMilliseconds, ct);
            if (ports == null) return null;
            var name = await ReadTextAsync(bbs, perReadMilliseconds, ct);
            var busy = await ReadTextAsync(bbs, perReadMilliseconds, ct);
            var offline = await ReadTextAsync(bbs, perReadMilliseconds, ct);
            if (name == null || busy == null || offline == null) return null;
            boards.Add(new MuxBoard(i, ports[0] << 8 | ports[1], ports[2] << 8 | ports[3], name, busy, offline));
        }
        return new MuxHello(nodes, head[1] << 8 | head[2], head[3] << 8 | head[4], boards);
    }

    private static async Task<string?> ReadTextAsync(Socket bbs, int ms, CancellationToken ct)
    {
        var len = await ReadExactAsync(bbs, 1, ms, ct);
        if (len == null) return null;
        if (len[0] == 0) return "";
        var text = await ReadExactAsync(bbs, len[0], ms, ct);
        return text == null ? null : Encoding.Latin1.GetString(text);
    }

    /// <summary>Exactly <paramref name="count"/> bytes, or null if they do not come within the time or the BBS closes.</summary>
    public static async Task<byte[]?> ReadExactAsync(Socket socket, int count, int milliseconds, CancellationToken ct)
    {
        var buffer = new byte[count];
        int got = 0;
        using var wait = CancellationTokenSource.CreateLinkedTokenSource(ct);
        wait.CancelAfter(milliseconds);
        try
        {
            while (got < count)
            {
                int n = await socket.ReceiveAsync(buffer.AsMemory(got), SocketFlags.None, wait.Token);
                if (n == 0) return null;
                got += n;
            }
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested) { return null; }
        catch (SocketException) { return null; }
        return buffer;
    }
}

/// <summary>
/// The listeners that one registered BBS asked for: the shared menu ports and each board's own. They live as long
/// as the mux link and then for <see cref="RelayOptions.BoardListenerGraceSeconds"/> more, so a caller during a
/// short outage reads the board's Offline text instead of getting a refused connection.
/// </summary>
public sealed class BoardSet
{
    public MuxHello Hello { get; }
    public byte MenuStatus { get; set; }
    public byte[] Status { get; }
    public MuxLink? Link { get; set; }
    public CancellationTokenSource Stop { get; } = new();
    public List<System.Net.Sockets.Socket> Sockets { get; } = new();
    public List<SshListener> Ssh { get; } = new();
    private int _closed;

    public BoardSet(MuxHello hello)
    {
        Hello = hello;
        Status = new byte[hello.Boards.Count];
    }

    /// <summary>The answer to a version 2 hello: FF 03 02 nodes boards, the menu's status, one status for each board.</summary>
    public byte[] Reply(int nodes)
    {
        var reply = new byte[5 + 1 + Status.Length];
        reply[0] = 0xFF; reply[1] = 0x03; reply[2] = 2; reply[3] = (byte)nodes; reply[4] = (byte)Status.Length;
        reply[5] = MenuStatus;
        Status.CopyTo(reply, 6);
        return reply;
    }

    /// <summary>Closes every listener. More than one call is harmless.</summary>
    public void Close()
    {
        if (Interlocked.Exchange(ref _closed, 1) != 0) return;
        try { Stop.Cancel(); } catch (ObjectDisposedException) { }
        foreach (var s in Sockets) { try { s.Dispose(); } catch { } }
        foreach (var s in Ssh) s.Stop();
    }
}
