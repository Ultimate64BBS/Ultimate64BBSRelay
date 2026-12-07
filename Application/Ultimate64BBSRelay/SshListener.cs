using System.Net;
using System.Net.Sockets;
using System.Threading.Channels;
using FxSsh;
using FxSsh.Services;
using SshChannel = FxSsh.Services.Channel;

namespace Ultimate64BBSRelay;

/// <summary>
/// Lets callers use SSH instead of telnet, with no password and no key.
///
/// The SSH server (FxSsh) accepts any client ("none" authentication, and any
/// public key offered), and each interactive session is bridged to the relay's
/// own caller port over the loopback address, so the engine treats it like any
/// other caller: busy and offline messages, telnet detection (an SSH client
/// sends no telnet negotiation, so the BBS gets CONNECT RAW) and all the call
/// handling stay in <see cref="RelayEngine"/>.
///
/// Only "shell" sessions are served. exec, subsystems (sftp) and port
/// forwarding are refused. The BBS does its own logon, as with telnet.
/// </summary>
public sealed class SshListener
{
    private readonly RelayOptions _options;
    private readonly Action<RelayLogLevel, string> _log;
    private readonly int _sshPort;
    private readonly int _targetPort;
    private static readonly object KeyLock = new();
    private SshServer? _server;
    private int _nextId;

    /// <summary>The relay's own SSH port, bridged to its caller port.</summary>
    public SshListener(RelayOptions options, Action<RelayLogLevel, string> log)
        : this(options, log, options.SshPort, options.CallerPort) { }

    /// <summary>An SSH port bridged to a telnet port of the relay (a board's, or the shared menu's).</summary>
    public SshListener(RelayOptions options, Action<RelayLogLevel, string> log, int sshPort, int targetPort)
    {
        _options = options;
        _log = log;
        _sshPort = sshPort;
        _targetPort = targetPort;
    }

    /// <summary>Starts the SSH server. False if it could not (port in use, key folder not writable...).</summary>
    public bool TryStart()
    {
        if (_sshPort <= 0) return false;
        try
        {
            // FxSsh takes the listen address, port and banner in StartingInfo.
            var server = new SshServer(new StartingInfo(IPAddress.Any, _sshPort, "SSH-2.0-Ultimate64BBSRelay"));
            lock (KeyLock) LoadHostKeys(server);
            server.ConnectionAccepted += OnConnectionAccepted;
            server.Start();
            _server = server;
            _log(RelayLogLevel.Information, $"SSH callers on port {_sshPort} (no password).");
            return true;
        }
        catch (Exception ex)
        {
            _log(RelayLogLevel.Error, $"SSH on port {_sshPort} is off: {ex.Message}");
            return false;
        }
    }

    public void Stop()
    {
        try { _server?.Stop(); } catch { }
        _server = null;
    }

    public async Task RunAsync(CancellationToken ct)
    {
        if (_sshPort <= 0) return;
        try
        {
            if (TryStart()) await Task.Delay(Timeout.Infinite, ct);
        }
        catch (OperationCanceledException) { }
        finally { Stop(); }
    }

    // ---- Host keys --------------------------------------------------------

    /// <summary>One ECDSA and one RSA key, created on first start and kept on disk.</summary>
    private void LoadHostKeys(SshServer server)
    {
        string folder = _options.SshHostKeyFolder;
        if (string.IsNullOrWhiteSpace(folder))
            folder = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), "Ultimate64BBSRelay");
        Directory.CreateDirectory(folder);

        string ecdsa = LoadOrCreate(Path.Combine(folder, "ssh_host_ecdsa_p256.pem"), () => KeyGenerator.GenerateECDsaKeyPem("nistp256"));
        string rsa = LoadOrCreate(Path.Combine(folder, "ssh_host_rsa_2048.pem"), () => KeyGenerator.GenerateRsaKeyPem(2048));

        server.AddHostKey("ecdsa-sha2-nistp256", ecdsa);
        server.AddHostKey("rsa-sha2-256", rsa);
        server.AddHostKey("rsa-sha2-512", rsa);
    }

    private string LoadOrCreate(string path, Func<string> create)
    {
        if (File.Exists(path))
            return File.ReadAllText(path);

        string pem = create();
        File.WriteAllText(path, pem);
        _log(RelayLogLevel.Information, $"Created SSH host key {path}.");
        return pem;
    }

    // ---- Sessions ---------------------------------------------------------

    private void OnConnectionAccepted(object? sender, Session session)
    {
        int id = Interlocked.Increment(ref _nextId);
        var info = new SessionInfo(id);

        // A client that just drops the connection sends no channel close: end the
        // bridge when the whole SSH session is gone, so the relay hangs the caller up.
        var started = DateTime.UtcNow;
        string client = ReadMember(session, "ClientVersion") ?? "unknown client";
        string from = ReadMember(session, "RemoteEndPoint") ?? "unknown address";
        _log(RelayLogLevel.Information, $"SSH #{id} connected from {from}, client {client}.");
        StartKeepalive(session, info);

        session.Disconnected += (_, _) =>
        {
            var lasted = DateTime.UtcNow - started;
            _log(RelayLogLevel.Information,
                $"SSH #{id} session ended after {lasted:hh\\:mm\\:ss} (client {client}); the relay hangs up the caller.");
            info.Gone.Cancel();
        };

        session.ServiceRegistered += (_, service) =>
        {
            if (service is UserAuthService auth)
            {
                // Passwordless by design: the BBS does its own logon. Any key a
                // client offers is accepted too, so clients that try keys first
                // (ssh-agent) get in on the first try.
                auth.EnableNoneAuth = true;
                auth.UserAuth += (_, e) => e.Result = true;
            }
            else if (service is ConnectionService connection)
            {
                connection.PtyReceived += (_, e) =>
                {
                    info.Columns = (int)e.WidthChars;
                    info.Rows = (int)e.HeightRows;
                };
                connection.CommandOpened += (_, e) => OnCommandOpened(info, e);
            }
        };
    }

    private void OnCommandOpened(SessionInfo info, CommandRequestedArgs e)
    {
        if (e.ShellType != "shell")
        {
            // exec, subsystem: not served. Leaving Agreed unset refuses the request.
            _log(RelayLogLevel.Information, $"SSH #{info.Id} asked for {e.ShellType}, refused.");
            return;
        }

        e.Agreed = true;

        // DataReceived hands over a view of a pooled buffer that is only valid inside
        // the callback, so copy it into a queue; the bridge task writes the queue to the relay.
        var inbound = System.Threading.Channels.Channel.CreateUnbounded<byte[]>(
            new UnboundedChannelOptions { SingleReader = true, SingleWriter = false });

        SshChannel channel = e.Channel;
        channel.DataReceived += (_, data) => inbound.Writer.TryWrite(data.ToArray());
        channel.EofReceived += (_, _) =>                            // a client EOF is not a hang up
            _log(RelayLogLevel.Information, $"SSH #{info.Id}: the client sent EOF on its shell.");
        channel.CloseReceived += (_, _) =>
        {
            _log(RelayLogLevel.Information, $"SSH #{info.Id}: the client closed its shell channel.");
            inbound.Writer.TryComplete();
        };

        info.Gone.Token.Register(() => inbound.Writer.TryComplete());

        _ = Task.Run(() => BridgeAsync(info, channel, inbound));
    }

    /// <summary>Joins one SSH shell channel to the relay's caller port until either side ends.</summary>
    private async Task BridgeAsync(SessionInfo info, SshChannel channel, Channel<byte[]> inbound)
    {
        using var relay = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp) { NoDelay = true };
        int localPort = 0;
        try
        {
            await relay.ConnectAsync(new IPEndPoint(IPAddress.Loopback, _targetPort));
            localPort = ((IPEndPoint)relay.LocalEndPoint!).Port;
            RelayEngine.LoopbackLabels[localPort] = $"ssh #{info.Id}";
            _log(RelayLogLevel.Information,
                $"SSH caller #{info.Id} opened a shell (terminal {info.Columns}x{info.Rows}).");

            Task toRelay = PumpToRelayAsync(inbound.Reader, relay);
            Task toCaller = PumpToCallerAsync(relay, channel);
            var first = await Task.WhenAny(toRelay, toCaller);
            _log(RelayLogLevel.Information,
                $"SSH caller #{info.Id}: ending because {(first == toRelay ? "the client side closed" : "the relay side closed")}.");
        }
        catch (Exception ex)
        {
            _log(RelayLogLevel.Warning, $"SSH caller #{info.Id}: {ex.Message}");
        }
        finally
        {
            if (localPort != 0) RelayEngine.LoopbackLabels.TryRemove(localPort, out _);
            try { relay.Shutdown(SocketShutdown.Both); } catch { }
            try { channel.SendClose(); } catch { }
            _log(RelayLogLevel.Information, $"SSH caller #{info.Id} hung up.");
        }
    }

    private static async Task PumpToRelayAsync(ChannelReader<byte[]> from, Socket to)
    {
        await foreach (byte[] chunk in from.ReadAllAsync())
        {
            int sent = 0;
            while (sent < chunk.Length)
                sent += await to.SendAsync(chunk.AsMemory(sent), SocketFlags.None);
        }
    }

    private static async Task PumpToCallerAsync(Socket from, SshChannel to)
    {
        var buffer = new byte[4096];
        while (true)
        {
            int n = await from.ReceiveAsync(buffer.AsMemory(), SocketFlags.None);
            if (n == 0) return;                                     // the relay hung up the caller
            to.SendData(buffer.AsSpan(0, n).ToArray());
        }
    }

    // ---- Keepalive and diagnostics -----------------------------------------
    // These use reflection so the relay builds against any FxSsh version: members
    // that this version lacks are logged and skipped instead of breaking the build.

    private static string? ReadMember(object target, string name)
    {
        try
        {
            var t = target.GetType();
            object? v = t.GetProperty(name)?.GetValue(target) ?? t.GetField(name)?.GetValue(target);
            return v?.ToString();
        }
        catch { return null; }
    }

    /// <summary>Turns SSH keepalive probing on or off (RelayOptions.SshKeepaliveSeconds).</summary>
    private void StartKeepalive(Session session, SessionInfo info)
    {
        try
        {
            var t = session.GetType();
            int seconds = _options.SshKeepaliveSeconds;
            var configure = t.GetMethod("ConfigureKeepalive", new[] { typeof(TimeSpan) });

            if (seconds <= 0)
            {
                // Off: say so to FxSsh too, in case this version probes by default.
                configure?.Invoke(session, new object[] { TimeSpan.Zero });
                _log(RelayLogLevel.Information, $"SSH #{info.Id}: keepalive off.");
                return;
            }

            // Newer FxSsh: it probes by itself once told the idle time.
            if (configure != null)
            {
                configure.Invoke(session, new object[] { TimeSpan.FromSeconds(seconds) });
                _log(RelayLogLevel.Information, $"SSH #{info.Id}: keepalive every {seconds} s (FxSsh probing).");
                return;
            }

            // Otherwise send the probe ourselves, if this version can.
            var send = t.GetMethod("SendGlobalKeepalive", Type.EmptyTypes);
            if (send != null)
            {
                _ = Task.Run(async () =>
                {
                    try
                    {
                        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(seconds));
                        while (await timer.WaitForNextTickAsync(info.Gone.Token))
                            send.Invoke(session, null);
                    }
                    catch { }
                });
                _log(RelayLogLevel.Information, $"SSH #{info.Id}: keepalive every {seconds} s (relay probing).");
                return;
            }

            _log(RelayLogLevel.Warning, $"SSH #{info.Id}: this FxSsh version has no keepalive; idle sessions are not probed.");
        }
        catch (Exception ex)
        {
            _log(RelayLogLevel.Warning, $"SSH #{info.Id}: keepalive could not start: {ex.Message}");
        }
    }

    private sealed class SessionInfo
    {
        public SessionInfo(int id) { Id = id; }
        public int Id { get; }
        public CancellationTokenSource Gone { get; } = new();
        public int Columns { get; set; } = 80;
        public int Rows { get; set; } = 24;
    }
}
