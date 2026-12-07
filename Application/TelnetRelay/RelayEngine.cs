using System.Net;
using System.Net.Sockets;
using System.Text;

namespace TelnetRelay;

public enum RelayLogLevel { Information, Warning, Error }

/// <summary>
/// A single-line relay. The BBS dials out to <see cref="RelayOptions.BbsPort"/>
/// and waits. When a caller connects to <see cref="RelayOptions.CallerPort"/>,
/// the relay sends the BBS a CONNECT line and copies bytes both ways until
/// either side hangs up. Callers who can't be joined get the Busy or Offline
/// message.
///
/// A BBS that starts with the modem hello ($FF $02), such as the Image BBS
/// Ultimate Net driver, gets the relay as its modem instead: see
/// <see cref="ModemLink"/>.
///
/// The engine has no dependencies outside the base class library, so it can be
/// hosted by the Windows service or by a test harness.
/// </summary>
public sealed class RelayEngine
{
    private static readonly Encoding Latin1 = Encoding.Latin1;

    private readonly RelayOptions _options;
    private readonly Action<RelayLogLevel, string> _log;

    private readonly object _gate = new();
    private Socket? _waitingBbs;                                  // BBS connected and idle
    private TaskCompletionSource<object>? _callerWaitingForBbs;   // caller inside the reconnect grace period:
                                                                  // gets a Socket (plain BBS) or a ModemLink
    private readonly List<ModemLink> _links = new();              // BBSes that use the relay as their modem
    private MuxLink? _mux;                                        // a BBS that sends all its nodes over one connection
    private BoardSet? _boards;                                    // the listeners of the registered boards (mux version 2)
    private int _activeCalls;

    /// <summary>How long a new BBS connection is watched for the modem hello ($FF $02).</summary>
    public const int HelloMilliseconds = 300;

    public RelayEngine(RelayOptions options, Action<RelayLogLevel, string> log)
    {
        _options = options;
        _log = log;
    }

    /// <summary>Set once both ports are listening; handy for tests.</summary>
    public Task Started => _started.Task;
    private readonly TaskCompletionSource _started = new(TaskCreationOptions.RunContinuationsAsynchronously);

    public async Task RunAsync(CancellationToken ct)
    {
        using var bbsListener = Listen(_options.BbsPort);
        using var callerListener = Listen(_options.CallerPort);

        _log(RelayLogLevel.Information,
            $"Relay started. Callers on port {_options.CallerPort}, BBS on port {_options.BbsPort}.");
        _started.TrySetResult();

        try
        {
            await Task.WhenAll(
                AcceptLoopAsync(bbsListener, OnBbsAsync, ct),
                AcceptLoopAsync(callerListener, OnCallerAsync, ct));
        }
        finally
        {
            Socket? waiting;
            lock (_gate)
            {
                waiting = _waitingBbs;
                _waitingBbs = null;
            }
            if (waiting != null) Close(waiting);
            BoardSet? set;
            lock (_gate) { set = _boards; _boards = null; }
            set?.Close();
            _log(RelayLogLevel.Information, "Relay stopped.");
        }
    }

    private static Socket Listen(int port)
    {
        Socket socket;
        if (Socket.OSSupportsIPv6)
        {
            // One dual-mode socket takes both IPv4 and IPv6 connections.
            socket = new Socket(AddressFamily.InterNetworkV6, SocketType.Stream, ProtocolType.Tcp);
            socket.DualMode = true;
            socket.Bind(new IPEndPoint(IPAddress.IPv6Any, port));
        }
        else
        {
            socket = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
            socket.Bind(new IPEndPoint(IPAddress.Any, port));
        }
        socket.Listen(16);
        return socket;
    }

    private async Task AcceptLoopAsync(Socket listener, Func<Socket, CancellationToken, Task> handler, CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            Socket accepted;
            try
            {
                accepted = await listener.AcceptAsync(ct);
            }
            catch (OperationCanceledException)
            {
                break;
            }
            catch (SocketException ex)
            {
                _log(RelayLogLevel.Warning, $"Accept failed: {ex.Message}");
                continue;
            }

            Tune(accepted);
            _ = Task.Run(async () =>
            {
                try
                {
                    await handler(accepted, ct);
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested)
                {
                    Close(accepted);
                }
                catch (Exception ex)
                {
                    _log(RelayLogLevel.Error, $"Unexpected error: {ex}");
                    Close(accepted);
                }
            }, CancellationToken.None);
        }
    }

    // ---- BBS side ---------------------------------------------------------

    private async Task OnBbsAsync(Socket bbs, CancellationToken ct)
    {
        string who = Describe(bbs);

        // A BBS that wants the relay to be its modem says so first ($FF $02).
        var first = await ReadEarlyBytesAsync(bbs, HelloMilliseconds, 2, ct);
        if (first.Length == 2 && first.Span[0] == 0xff && first.Span[1] == 0x02)
        {
            await RunModemLinkAsync(bbs, who, ct);
            return;
        }

        // ...or says $FF $03 version nodes: all its nodes share this connection (mux mode)
        if (first.Length == 2 && first.Span[0] == 0xff && first.Span[1] == 0x03)
        {
            var rest = await ReadEarlyBytesAsync(bbs, HelloMilliseconds * 3, 2, ct);
            if (rest.Length < 2)
            {
                _log(RelayLogLevel.Warning, $"BBS {who} sent an incomplete mux hello; dropped.");
                Close(bbs);
                return;
            }
            if (rest.Span[0] != MuxLink.Version)
            {
                _log(RelayLogLevel.Warning, $"BBS {who} asked for mux version {rest.Span[0]}; only version {MuxLink.Version} is supported.");
                await MuxLink.RejectAsync(bbs, MuxLink.ErrVersion, ct);
                Close(bbs);
                return;
            }
            if (rest.Span[1] == 0)
            {
                _log(RelayLogLevel.Warning, $"BBS {who} asked for no nodes; dropped.");
                await MuxLink.RejectAsync(bbs, MuxLink.ErrBadFrame, ct);
                Close(bbs);
                return;
            }
            var hello = await MuxHello.ReadAsync(bbs, Math.Min((int)rest.Span[1], MuxLink.MaxNodes), HelloMilliseconds * 3, ct);
            if (hello == null)
            {
                _log(RelayLogLevel.Warning, $"BBS {who} sent a bad or incomplete hello; dropped.");
                await MuxLink.RejectAsync(bbs, MuxLink.ErrBadFrame, ct);
                Close(bbs);
                return;
            }
            await RunMuxLinkAsync(bbs, who, hello, ct);
            return;
        }
        if (first.Length > 0)
        {
            _log(RelayLogLevel.Warning, $"BBS {who} sent data before any caller; dropped it.");
        }
        if (!IsAlive(bbs))
        {
            Close(bbs);
            return;
        }

        TaskCompletionSource<object>? handTo = null;
        Socket? replaced = null;

        lock (_gate)
        {
            if (_callerWaitingForBbs != null)
            {
                handTo = _callerWaitingForBbs;
                _callerWaitingForBbs = null;
            }
            else
            {
                replaced = _waitingBbs;
                _waitingBbs = bbs;
            }
        }

        if (handTo != null)
        {
            _log(RelayLogLevel.Information, $"BBS connected from {who}; a caller was waiting.");
            handTo.TrySetResult(bbs);
        }
        else
        {
            _log(RelayLogLevel.Information, $"BBS connected from {who}; waiting for a caller.");
            if (replaced != null)
            {
                _log(RelayLogLevel.Warning, $"Dropped the previous idle BBS connection from {Describe(replaced)}.");
                Close(replaced);
            }
        }
    }

    private async Task RunModemLinkAsync(Socket bbs, string who, CancellationToken ct)
    {
        var link = new ModemLink(bbs, who, _options, _log, LinkAvailable);
        lock (_gate) _links.Add(link);
        _log(RelayLogLevel.Information, $"BBS connected from {who} as a modem link; waiting for a caller.");
        LinkAvailable(link);
        try
        {
            await link.RunAsync(ct);
        }
        finally
        {
            lock (_gate) _links.Remove(link);
            _log(RelayLogLevel.Information, $"Modem link from {who} closed.");
        }
    }

    private async Task RunMuxLinkAsync(Socket bbs, string who, MuxHello hello, CancellationToken ct)
    {
        // a new registration takes the place of the last one, listeners and all
        BoardSet? oldSet;
        lock (_gate) { oldSet = _boards; _boards = null; }
        oldSet?.Close();

        var set = OpenBoards(hello);
        var link = new MuxLink(bbs, who, hello.Nodes, _options, _log, MuxNodeAvailable, set.Reply(hello.Nodes));
        MuxLink? replaced;
        lock (_gate)
        {
            replaced = _mux;
            _mux = link;
            set.Link = link;
            _boards = set;
        }
        if (replaced != null)
        {
            _log(RelayLogLevel.Warning, $"Dropped the previous mux connection from {replaced.Who}.");
            replaced.Close();
        }
        _log(RelayLogLevel.Information, $"BBS connected from {who} in mux mode with {link.Nodes} node(s); waiting for ready nodes.");
        try
        {
            await link.RunAsync(ct);
        }
        finally
        {
            lock (_gate)
            {
                if (_mux == link) _mux = null;
                if (set.Link == link) set.Link = null;
            }
            _log(RelayLogLevel.Information, $"Mux connection from {who} closed.");
            _ = CloseBoardsLaterAsync(set, ct);
        }
    }

    /// <summary>The boards' listeners stay a while after the BBS is gone (callers read the Offline text), then close.</summary>
    private async Task CloseBoardsLaterAsync(BoardSet set, CancellationToken ct)
    {
        try { await Task.Delay(TimeSpan.FromSeconds(Math.Max(0, _options.BoardListenerGraceSeconds)), ct); }
        catch (OperationCanceledException) { }
        lock (_gate)
        {
            if (_boards == set && set.Link == null) _boards = null;
        }
        if (set.Link == null) set.Close();
    }

    /// <summary>
    /// Opens the shared menu ports and each board's own ports. The status of the menu and of every board is
    /// 0 registered, 1 a port is in use (or could not be opened), 2 the name is in use. A board that is not
    /// registered gets no listener.
    /// </summary>
    private BoardSet OpenBoards(MuxHello hello)
    {
        var set = new BoardSet(hello);
        var used = new HashSet<int> { _options.CallerPort, _options.BbsPort };
        if (_options.SshPort > 0) used.Add(_options.SshPort);

        // the shared menu
        if (hello.MenuTelnetPort > 0)
        {
            if (!TryOpenPort(set, hello.MenuTelnetPort, used, (s, c) => OnMenuCallerAsync(s, set, c), "menu"))
                set.MenuStatus = 1;
            else if (hello.MenuSshPort > 0 && !TryOpenSsh(set, hello.MenuSshPort, hello.MenuTelnetPort, used))
                set.MenuStatus = 1;
        }

        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var board in hello.Boards)
        {
            if (!names.Add(board.Name))
            {
                set.Status[board.Index] = 2;
                _log(RelayLogLevel.Warning, $"Board {board.Index + 1} \"{board.Name}\": the name is in use; not registered.");
                continue;
            }
            int mark = set.Sockets.Count, sshMark = set.Ssh.Count;
            var b = board;
            bool ok = true;
            if (board.TelnetPort > 0)
                ok = TryOpenPort(set, board.TelnetPort, used, (s, c) => OnBoardCallerAsync(s, set, b.Index, c, null), $"board {board.Index + 1}");
            if (ok && board.SshPort > 0)
                ok = board.TelnetPort > 0
                    ? TryOpenSsh(set, board.SshPort, board.TelnetPort, used)
                    : false;                                  // SSH is bridged to the board's telnet listener
            if (!ok)
            {
                set.Status[board.Index] = 1;                  // it takes no calls: close what it opened
                for (int i = set.Sockets.Count - 1; i >= mark; i--) { try { set.Sockets[i].Dispose(); } catch { } set.Sockets.RemoveAt(i); }
                for (int i = set.Ssh.Count - 1; i >= sshMark; i--) { set.Ssh[i].Stop(); set.Ssh.RemoveAt(i); }
                _log(RelayLogLevel.Warning, $"Board {board.Index + 1} \"{board.Name}\": a port is in use; not registered.");
            }
            else
            {
                _log(RelayLogLevel.Information,
                    $"Board {board.Index + 1} \"{board.Name}\" registered (telnet {board.TelnetPort}, ssh {board.SshPort}).");
            }
        }
        return set;
    }

    private bool TryOpenPort(BoardSet set, int port, HashSet<int> used, Func<Socket, CancellationToken, Task> handler, string what)
    {
        if (port <= 0 || port > 65535 || used.Contains(port)) return false;
        try
        {
            var listener = Listen(port);
            used.Add(port);
            set.Sockets.Add(listener);
            _ = AcceptLoopAsync(listener, handler, set.Stop.Token);
            _log(RelayLogLevel.Information, $"Listening on port {port} for {what}.");
            return true;
        }
        catch (SocketException ex)
        {
            _log(RelayLogLevel.Warning, $"Port {port} ({what}) could not be opened: {ex.Message}");
            return false;
        }
    }

    private bool TryOpenSsh(BoardSet set, int sshPort, int telnetPort, HashSet<int> used)
    {
        if (sshPort <= 0 || sshPort > 65535 || used.Contains(sshPort)) return false;
        var ssh = new SshListener(_options, _log, sshPort, telnetPort);
        if (!ssh.TryStart()) return false;
        used.Add(sshPort);
        set.Ssh.Add(ssh);
        return true;
    }

    /// <summary>A mux node became ready: give it to a caller who is waiting, if any.</summary>
    private void MuxNodeAvailable(MuxLink link)
    {
        TaskCompletionSource<object>? handTo = null;
        MuxReservation? res = null;
        lock (_gate)
        {
            if (_callerWaitingForBbs != null && (res = link.TryReserve()) != null)
            {
                handTo = _callerWaitingForBbs;
                _callerWaitingForBbs = null;
            }
        }
        handTo?.TrySetResult(res!);
    }

    /// <summary>A modem link is idle again: give it to a caller who is waiting, if any.</summary>
    private void LinkAvailable(ModemLink link)
    {
        TaskCompletionSource<object>? handTo = null;
        lock (_gate)
        {
            if (_callerWaitingForBbs != null && link.TryReserve())
            {
                handTo = _callerWaitingForBbs;
                _callerWaitingForBbs = null;
            }
        }
        handTo?.TrySetResult(link);
    }

    // ---- Caller side ------------------------------------------------------

    private async Task OnCallerAsync(Socket caller, CancellationToken ct)
    {
        string who = Describe(caller);
        object? bbs = null;
        bool busy = false;
        TaskCompletionSource<object>? wait = null;

        lock (_gate)
        {
            bbs = (object?)TakeWaitingBbs() ?? _links.FirstOrDefault(l => l.TryReserve())
                ?? (object?)_mux?.TryReserve();
            if (bbs != null)
            {
                _activeCalls++;
            }
            else if (_activeCalls > 0 || _callerWaitingForBbs != null || _links.Count > 0 || _mux != null)
            {
                busy = true;
            }
            else
            {
                wait = new TaskCompletionSource<object>(TaskCreationOptions.RunContinuationsAsynchronously);
                _callerWaitingForBbs = wait;
            }
        }

        if (busy)
        {
            _log(RelayLogLevel.Information, $"Caller {who} got the busy message.");
            await SendAndCloseAsync(caller, _options.Messages.Busy, ct);
            return;
        }

        if (wait != null)
        {
            // Not connected and not on a call: the BBS may be redialing after
            // the last caller, so give it a moment before calling it offline.
            await Task.WhenAny(wait.Task, Task.Delay(TimeSpan.FromSeconds(Math.Max(0, _options.ReconnectGraceSeconds)), ct));

            bool timedOut = false;
            lock (_gate)
            {
                if (_callerWaitingForBbs == wait)
                {
                    _callerWaitingForBbs = null;
                    timedOut = true;
                }
            }

            if (timedOut)
            {
                _log(RelayLogLevel.Information, $"Caller {who} got the offline message.");
                await SendAndCloseAsync(caller, _options.Messages.Offline, ct);
                return;
            }

            // The BBS took our place in line before we gave up, so the result is set.
            bbs = await wait.Task;
            lock (_gate) _activeCalls++;
        }

        try
        {
            if (bbs is ModemLink link)
                await RunModemCallAsync(caller, link, who, ct);
            else if (bbs is MuxReservation res)
                await RunMuxCallAsync(caller, res, who, ct, 0, null);
            else
                await RunCallAsync(caller, (Socket)bbs!, who, ct);
        }
        finally
        {
            lock (_gate) _activeCalls--;
        }
    }

    /// <summary>Takes the idle BBS connection if it is still alive. Call under _gate.</summary>
    private Socket? TakeWaitingBbs()
    {
        var bbs = _waitingBbs;
        _waitingBbs = null;
        if (bbs == null) return null;
        if (IsAlive(bbs)) return bbs;

        _log(RelayLogLevel.Information, $"The idle BBS connection from {Describe(bbs)} had closed.");
        Close(bbs);
        return null;
    }

    private async Task RunMuxCallAsync(Socket caller, MuxReservation res, string who, CancellationToken ct, int board, bool? telnetKnown)
    {
        try
        {
            ReadOnlyMemory<byte> early = ReadOnlyMemory<byte>.Empty;
            bool telnet = telnetKnown ?? false;
            if (telnetKnown == null && _options.TelnetDetectMilliseconds > 0)
            {
                early = await ReadEarlyBytesAsync(caller, _options.TelnetDetectMilliseconds, 512, ct);
                telnet = early.Length > 0 && early.Span[0] == 0xFF; // IAC
            }
            if (!await res.Link.CallAsync(res.Node, caller, who, telnet, early, ct, board))
            {
                _log(RelayLogLevel.Information, $"Node {res.Node} was no longer available; caller {who} got the busy message.");
                await SendAndCloseAsync(caller, BoardText(board, true), ct);
            }
        }
        catch (SocketException ex)
        {
            _log(RelayLogLevel.Information, $"Call from {who} ended: {ex.Message}");
        }
        finally
        {
            res.Link.Release(res.Node);                  // does nothing if the call used the node
            Close(caller);
        }
    }

    /// <summary>The Busy (or Offline) text of a board; the relay's own when the board sent none.</summary>
    private string BoardText(int board, bool busy)
    {
        BoardSet? set;
        lock (_gate) set = _boards;
        string? own = null;
        if (set != null && board >= 0 && board < set.Hello.Boards.Count)
            own = busy ? set.Hello.Boards[board].Busy : set.Hello.Boards[board].Offline;
        return string.IsNullOrEmpty(own) ? (busy ? _options.Messages.Busy : _options.Messages.Offline) : own;
    }

    /// <summary>A caller on a board's own port: a free node of the registered BBS, or the board's Busy or Offline text.</summary>
    private async Task OnBoardCallerAsync(Socket caller, BoardSet set, int board, CancellationToken ct, bool? telnetKnown)
    {
        string who = Describe(caller);
        MuxReservation? res = null;
        bool offline;
        lock (_gate)
        {
            var link = set.Link;
            offline = link == null || set.Status[board] != 0;
            if (!offline)
            {
                res = link!.TryReserve();
                if (res != null) _activeCalls++;
            }
        }
        var texts = set.Hello.Boards[board];
        if (offline || res == null)
        {
            string text = offline ? texts.Offline : texts.Busy;
            if (string.IsNullOrEmpty(text)) text = offline ? _options.Messages.Offline : _options.Messages.Busy;
            _log(RelayLogLevel.Information, $"Caller {who} on board {board + 1} got the {(offline ? "offline" : "busy")} message.");
            await SendAndCloseAsync(caller, text, ct);
            return;
        }
        try
        {
            await RunMuxCallAsync(caller, res, who, ct, board, telnetKnown);
        }
        finally
        {
            lock (_gate) _activeCalls--;
        }
    }

    /// <summary>
    /// A caller on the shared menu port: the boards that registered are listed, the caller types a number.
    /// With one board there is no menu.
    /// </summary>
    private async Task OnMenuCallerAsync(Socket caller, BoardSet set, CancellationToken ct)
    {
        var listed = set.Hello.Boards.Where(b => set.Status[b.Index] == 0).ToList();
        if (listed.Count == 0)
        {
            await SendAndCloseAsync(caller, _options.Messages.Offline, ct);
            return;
        }
        bool sawTelnet = false;
        int chosen = listed.Count == 1 ? listed[0].Index : -1;
        if (chosen < 0)
        {
            var text = new StringBuilder("\r\nSelect a board:\r\n\r\n");
            for (int i = 0; i < listed.Count; i++) text.Append("  ").Append(i + 1).Append("  ").Append(listed[i].Name).Append("\r\n");
            text.Append("\r\nNumber: ");
            await SendTextAsync(caller, text.ToString(), ct);

            using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
            limit.CancelAfter(TimeSpan.FromSeconds(Math.Max(5, _options.MenuTimeoutSeconds)));
            var buffer = new byte[64];
            int skip = 0;                                          // bytes of a telnet option still to skip
            try
            {
                while (chosen < 0)
                {
                    int n = await caller.ReceiveAsync(buffer, SocketFlags.None, limit.Token);
                    if (n == 0) { Close(caller); return; }
                    for (int i = 0; i < n && chosen < 0; i++)
                    {
                        byte c = buffer[i];
                        if (skip > 0) { skip--; if (skip == 1 && c < 251) skip = 0; continue; }
                        if (c == 0xFF) { sawTelnet = true; skip = 2; continue; }   // IAC cmd [option]
                        if (c == 'q' || c == 'Q') { Close(caller); return; }
                        if (c >= '1' && c < '1' + listed.Count) chosen = listed[c - '1'].Index;
                    }
                }
            }
            catch (OperationCanceledException) { Close(caller); return; }
            catch (SocketException) { Close(caller); return; }
            await SendTextAsync(caller, "\r\n", ct);
        }
        await OnBoardCallerAsync(caller, set, chosen, ct, listed.Count == 1 ? null : sawTelnet);
    }

    private async Task RunModemCallAsync(Socket caller, ModemLink link, string who, CancellationToken ct)
    {
        var started = DateTime.UtcNow;
        try
        {
            ReadOnlyMemory<byte> early = ReadOnlyMemory<byte>.Empty;
            bool telnet = false;
            if (_options.TelnetDetectMilliseconds > 0)
            {
                early = await ReadEarlyBytesAsync(caller, _options.TelnetDetectMilliseconds, 512, ct);
                telnet = early.Length > 0 && early.Span[0] == 0xFF; // IAC
            }
            _log(RelayLogLevel.Information,
                $"Caller {who} rings the modem link from {link.Who}{(telnet ? " (telnet)" : "")}.");

            if (!await link.CallAsync(caller, telnet, early, ct))
            {
                _log(RelayLogLevel.Information, $"The BBS didn't answer; caller {who} got the busy message.");
                await SendAndCloseAsync(caller, _options.Messages.Busy, ct);
                return;
            }
            _log(RelayLogLevel.Information,
                $"Call from {who} ended after {DateTime.UtcNow - started:hh\\:mm\\:ss}.");
        }
        catch (SocketException ex)
        {
            _log(RelayLogLevel.Information, $"Call from {who} ended: {ex.Message}");
        }
        finally
        {
            Close(caller);
        }
    }

    private async Task RunCallAsync(Socket caller, Socket bbs, string who, CancellationToken ct)
    {
        var started = DateTime.UtcNow;
        try
        {
            await SendTextAsync(caller, _options.Messages.Connected, ct);

            string connectLine = _options.BbsConnectLine;
            ReadOnlyMemory<byte> early = ReadOnlyMemory<byte>.Empty;
            string kind = "";
            if (_options.TelnetDetectMilliseconds > 0)
            {
                early = await ReadEarlyBytesAsync(caller, _options.TelnetDetectMilliseconds, 512, ct);
                bool telnet = early.Length > 0 && early.Span[0] == 0xFF; // IAC
                kind = telnet ? "TELNET" : "RAW";
                connectLine = AddWord(connectLine, kind);
            }

            _log(RelayLogLevel.Information,
                $"Caller {who} connected to the BBS{(kind == "" ? "" : $" ({kind.ToLowerInvariant()})")}.");

            await SendTextAsync(bbs, connectLine, ct);
            if (early.Length > 0)
                await SendBytesAsync(bbs, early, ct);

            using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            var up = PumpAsync(caller, bbs, cts.Token);
            var down = PumpAsync(bbs, caller, cts.Token);

            var first = await Task.WhenAny(up, down);
            cts.Cancel();
            long toBbs = await up + early.Length;
            long toCaller = await down;

            string side = first == up ? "caller" : "BBS";
            var length = DateTime.UtcNow - started;
            _log(RelayLogLevel.Information,
                $"Call from {who} ended by the {side} after {length:hh\\:mm\\:ss}. " +
                $"{toBbs:N0} bytes to the BBS, {toCaller:N0} bytes to the caller.");
        }
        catch (SocketException ex)
        {
            _log(RelayLogLevel.Information, $"Call from {who} ended: {ex.Message}");
        }
        finally
        {
            Close(caller);
            Close(bbs);
        }
    }

    private static async Task<long> PumpAsync(Socket from, Socket to, CancellationToken ct)
    {
        var buffer = new byte[4096];
        long total = 0;
        try
        {
            while (true)
            {
                int n = await from.ReceiveAsync(buffer, SocketFlags.None, ct);
                if (n == 0) break;
                int sent = 0;
                while (sent < n)
                    sent += await to.SendAsync(buffer.AsMemory(sent, n - sent), SocketFlags.None, ct);
                total += n;
            }
        }
        catch (OperationCanceledException) { }
        catch (SocketException) { }
        catch (ObjectDisposedException) { }
        return total;
    }

    /// <summary>
    /// Waits up to <paramref name="milliseconds"/> for the first bytes from
    /// a new connection and returns them (empty if nothing arrived or it
    /// closed): up to <paramref name="max"/> bytes, or the first burst when
    /// <paramref name="max"/> is more than 2. A caller's bytes are passed on
    /// to the BBS once the call starts.
    /// </summary>
    private static async Task<ReadOnlyMemory<byte>> ReadEarlyBytesAsync(Socket socket, int milliseconds, int max, CancellationToken ct)
    {
        var buffer = new byte[max];
        int got = 0;
        using var wait = CancellationTokenSource.CreateLinkedTokenSource(ct);
        wait.CancelAfter(milliseconds);
        try
        {
            while (got < max)
            {
                int n = await socket.ReceiveAsync(buffer.AsMemory(got), SocketFlags.None, wait.Token);
                if (n == 0) break;
                got += n;
                if (max > 2) break;     // a caller: the first burst is enough
            }
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested) { }
        catch (SocketException) { }
        return buffer.AsMemory(0, got);
    }

    /// <summary>"CONNECT\r\n" + "TELNET" gives "CONNECT TELNET\r\n".</summary>
    private static string AddWord(string line, string word)
    {
        string body = line.TrimEnd('\r', '\n');
        return body + " " + word + line.Substring(body.Length);
    }

    // ---- Helpers ----------------------------------------------------------

    private static async Task SendTextAsync(Socket socket, string text, CancellationToken ct)
    {
        if (string.IsNullOrEmpty(text)) return;
        await SendBytesAsync(socket, Latin1.GetBytes(text), ct);
    }

    private static async Task SendBytesAsync(Socket socket, ReadOnlyMemory<byte> bytes, CancellationToken ct)
    {
        int sent = 0;
        while (sent < bytes.Length)
            sent += await socket.SendAsync(bytes.Slice(sent), SocketFlags.None, ct);
    }

    /// <summary>
    /// Sends a message and closes politely. Telnet clients send option
    /// negotiation as soon as they connect; closing with those bytes unread
    /// makes Windows reset the connection, which can throw away the message
    /// before the caller sees it. So: send, half-close, drain briefly, close.
    /// </summary>
    private static async Task SendAndCloseAsync(Socket socket, string text, CancellationToken ct)
    {
        try
        {
            await SendTextAsync(socket, text, ct);
            socket.Shutdown(SocketShutdown.Send);

            using var drain = CancellationTokenSource.CreateLinkedTokenSource(ct);
            drain.CancelAfter(TimeSpan.FromSeconds(2));
            var buffer = new byte[512];
            while (await socket.ReceiveAsync(buffer, SocketFlags.None, drain.Token) > 0) { }
        }
        catch (OperationCanceledException) { }
        catch (SocketException) { }
        finally
        {
            Close(socket);
        }
    }

    private static void Tune(Socket socket)
    {
        socket.NoDelay = true; // keystrokes go out at once
        try
        {
            // Notice a peer that vanished without closing (power off, router
            // dropped the connection) within about 45 seconds. Also keeps the
            // idle BBS connection open through home routers.
            socket.SetSocketOption(SocketOptionLevel.Socket, SocketOptionName.KeepAlive, true);
            socket.SetSocketOption(SocketOptionLevel.Tcp, SocketOptionName.TcpKeepAliveTime, 30);
            socket.SetSocketOption(SocketOptionLevel.Tcp, SocketOptionName.TcpKeepAliveInterval, 5);
            socket.SetSocketOption(SocketOptionLevel.Tcp, SocketOptionName.TcpKeepAliveRetryCount, 3);
        }
        catch (SocketException) { }
        catch (PlatformNotSupportedException) { }
    }

    private static bool IsAlive(Socket socket)
    {
        try
        {
            // Readable with nothing to read means the peer closed.
            return !(socket.Poll(0, SelectMode.SelectRead) && socket.Available == 0);
        }
        catch (SocketException) { return false; }
        catch (ObjectDisposedException) { return false; }
    }

    /// <summary>
    /// Callers that reach the relay through its own SSH listener connect from
    /// the loopback address; this maps their local port to the label to show
    /// in the log (the real address of the SSH client).
    /// </summary>
    public static readonly System.Collections.Concurrent.ConcurrentDictionary<int, string> LoopbackLabels = new();

    private static string Describe(Socket socket)
    {
        try
        {
            if (socket.RemoteEndPoint is IPEndPoint ep)
            {
                if (IPAddress.IsLoopback(ep.Address) && LoopbackLabels.TryGetValue(ep.Port, out var label))
                    return label;
                var address = ep.Address.IsIPv4MappedToIPv6 ? ep.Address.MapToIPv4() : ep.Address;
                return address.ToString();
            }
        }
        catch (ObjectDisposedException) { }
        return "unknown";
    }

    private static void Close(Socket socket)
    {
        try { socket.Shutdown(SocketShutdown.Both); } catch { }
        socket.Dispose();
    }
}
