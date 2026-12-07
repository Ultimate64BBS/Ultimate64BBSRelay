# Ultimate64 BBS Relay

A telnet relay for BBSes that can't accept incoming connections, such as a Commodore 64 BBS on a C64 Ultimate (its UCI network interface can only dial out), or any BBS behind CGNAT.

The BBS dials out to the relay and waits. When a caller connects to the relay, the relay sends the BBS a `CONNECT` line and passes bytes both ways until either side hangs up. Then the BBS dials back in for the next caller.

Callers can use telnet or SSH. With a plain BBS link the relay is single-line (one caller at a time); a multinode BBS uses the [mux link](#mux-mode-multinode-bbs) and gets up to four callers at once. It runs as a Windows service, with its settings in `appsettings.json`.

## What callers see

| Situation | Caller gets |
| --- | --- |
| BBS is connected and waiting | The `Connected` message, then the BBS |
| BBS is on a call with someone else | The `Busy` message, then `PressAnyKey`, then disconnect |
| BBS isn't connected | Waits up to `ReconnectGraceSeconds` for it to redial, then the `Offline` message, `PressAnyKey`, and disconnect |

The grace period covers the second or two the BBS takes to redial after a call, so a caller who arrives right then is joined instead of being told the BBS is offline.

## What the BBS sees

1. It opens a TCP connection to `BbsPort`. Nothing is sent while it waits.
2. When a caller is joined, the relay sends `CONNECT` and CR LF. Everything after that is the caller's bytes, untouched: telnet negotiation is passed through for the BBS to handle. With telnet detection on (below), the line is `CONNECT TELNET` or `CONNECT RAW` instead.
3. If the caller hangs up, the relay closes the BBS connection. If the BBS closes its connection, the relay hangs up the caller.
4. The BBS dials in again to wait for the next caller.

If a second BBS connection arrives while one is already waiting, the new one replaces the old one, so a C64 that resets and redials doesn't leave a dead connection in the way. The relay uses TCP keepalive to notice a BBS or caller that disappears without closing (power off, dropped router connection) within about 45 seconds.

## Modem link (Image BBS on a C64 Ultimate)

A BBS can instead have the relay act as its modem. It says so by sending $FF $02 as soon as it connects; the Image BBS Ultimate Net driver does this. The relay then:

- answers the BBS's AT commands (`ATZ`, `ATE0V0`, `ATS0=1`, `ATA`, `ATH`, `ATI`; anything else gets OK), with numeric or word results (`V0`/`V1`);
- supports the Hayes escape during a call, for BBSs set to hang up with an escape code: a pause, three escape characters (`S2`, `+` by default; Image sets ESC), a pause, and the BBS is in command mode with the call still up. `ATH` (or `ATZ`) then hangs up and `ATO` goes back online. Text before `AT` on a command line is ignored, as on a modem;
- when a caller arrives, raises carrier and sends `CONNECT` (with `S0=0` it sends `RING` and waits for `ATA` for up to 30 seconds);
- like a real modem, doesn't answer while the BBS is giving it commands: a caller is held until the BBS has sent nothing for `AnswerQuietMilliseconds`, and after a call also until the BBS has set up its modem again, which ends with `ATS0=n` (or it has sent nothing for `ReinitWaitSeconds`). A caller who rings back straight away doesn't see the BBS's `ATZ` and init strings;
- dials out for `ATD[T|P]host[:port]` (port 23 by default) and answers `CONNECT` or `NO CARRIER`, so Image Term and network mail work through it;
- hangs up the caller if, during a call, the BBS sends two AT command lines in a row that aren't echoes of what the caller just typed. That means the BBS has lost track of the call (Image retrying its modem setup, say), and without this a caller could sit there and tie up the board;
- handles telnet for callers it found to be telnet clients (with `TelnetDetectMilliseconds` on): it negotiates echo, suppress-go-ahead and binary mode, strips telnet commands, and doubles $FF toward the caller. The BBS sees plain bytes.

On the link, bytes go both ways with $FF doubled. Escapes: from the relay, $FF $01 is carrier on and $FF $00 carrier off; from the BBS, $FF $00 means DTR dropped, which hangs up the call.

While the link is on a call or dialing out, other callers get the `Busy` message. Plain BBS connections (no hello) work as before.

## Install

Run `Relay-<version>.msi`. It installs to `C:\Program Files\ISWIX LLC\Relay` and registers the `Ultimate64BBSRelay` Windows service, which starts automatically, both now and at boot.

The installer doesn't open the firewall yet. From an elevated PowerShell:

```powershell
New-NetFirewallRule -DisplayName "Telnet Relay (callers)" -Direction Inbound -Protocol TCP -LocalPort 23 -Action Allow
New-NetFirewallRule -DisplayName "Telnet Relay (BBS)" -Direction Inbound -Protocol TCP -LocalPort 6400 -Action Allow
```

To limit the BBS port to your BBS's address, add `-RemoteAddress <its IP>` to the second rule.

Connections, hangups, and busy and offline callers are logged to the Windows Event Log (Windows Logs > Application, source `Ultimate64BBSRelay`).

## Settings

`appsettings.json`, in the install folder:

```json
{
  "Relay": {
    "BbsPort": 6400,
    "CallerPort": 23,
    "SshPort": 2222,
    "SshKeepaliveSeconds": 0,
    "ReconnectGraceSeconds": 5,
    "TelnetDetectMilliseconds": 300,
    "AnswerQuietMilliseconds": 1000,
    "ReinitWaitSeconds": 30,
    "TraceData": false,
    "TraceFile": "C:\\ProgramData\\Ultimate64BBSRelay\\trace.log",
    "MuxNodeBufferBytes": 16384,
    "MuxPingSeconds": 60,
    "MuxPongSeconds": 10,
    "BoardListenerGraceSeconds": 1800,
    "MenuTimeoutSeconds": 60,
    "Messages": {
      "Connected": "connecting...\r\n",
      "Busy": "the bbs is busy with another caller. please try again soon.\r\n",
      "Offline": "the bbs is offline right now. please try again later.\r\n"
    }
  }
}
```

This is the file the installer ships; the Default column below is what a setting has when the file leaves it out.

| Setting | Default | Meaning |
| --- | --- | --- |
| `CallerPort` | 23 | Port callers connect to |
| `SshPort` | 0 | Port for SSH callers; 0 turns SSH off. See [SSH callers](#ssh-callers) |
| `SshHostKeyFolder` | (empty) | Where the SSH host keys are kept; empty is `C:\ProgramData\Ultimate64BBSRelay` |
| `SshKeepaliveSeconds` | 0 | Seconds of quiet before an SSH caller is probed with a keepalive (and dropped if it answers none). 0 turns probing off |
| `BbsPort` | 6400 | Port the BBS dials out to |
| `ReconnectGraceSeconds` | 5 | How long a caller waits for the BBS to redial before getting `Offline` |
| `TelnetDetectMilliseconds` | 0 | How long to watch a new caller for telnet negotiation. 0 turns detection off and the BBS gets plain `CONNECT` |
| `AnswerQuietMilliseconds` | 1000 | Modem link: a caller is answered only once the BBS has sent no modem commands for this long |
| `ReinitWaitSeconds` | 30 | Modem link: after a call, the longest a caller waits for the BBS to set up its modem again |
| `CarrierToConnectMilliseconds` | 500 | Modem link: time between raising carrier and sending `CONNECT`, so Image sees the carrier before it checks for it |
| `MuxNodeBufferBytes` | 16384 | Mux link: a caller whose queued output passes this is hung up |
| `MuxPingSeconds` | 60 | Mux link: seconds between pings |
| `MuxPongSeconds` | 10 | Mux link: seconds to wait for the reply |
| `BoardListenerGraceSeconds` | 1800 | Mux v2: how long the boards' listeners stay open after the BBS connection ends |
| `MenuTimeoutSeconds` | 60 | Mux v2: how long a caller may sit at the board menu |
| `TraceData` | false | Modem link, for troubleshooting: logs every chunk of call data in hex, both ways. Busy; leave it off normally |
| `TraceFile` | (empty) | Where `TraceData` writes instead of the event log: a text file, one timestamped line per chunk. A relative path is relative to the relay's folder |
| `Messages.Connected` | `Connecting...` (the shipped file has it lower case) | Sent to the caller just before they're joined. Empty sends nothing |
| `Messages.Busy` | see above | Sent when the BBS is on another call |
| `Messages.Offline` | see above | Sent when the BBS isn't connected |
| `Messages.PressAnyKey` | `\r\npress any key to exit...` | Sent after the Busy or Offline text; the relay waits for a key before it drops the line, so a terminal window does not close before the text is read. Empty: no wait |
| `Messages.PressAnyKeySeconds` | 60 | How long the relay waits for that key |

The relay does not yet know the caller's terminal type when it sends these texts (a C64 terminal shows lower case as capitals), so the shipped texts and the board menu are all lower case.

Messages are sent one byte per character, so `\r\n` line endings and `\u00XX` escapes (for PETSCII or CP437 codes) work. Restart the service after changing settings:

```powershell
Restart-Service Ultimate64BBSRelay
```

Installing a newer version currently replaces `appsettings.json` with the default, so copy yours somewhere safe before upgrading.

### Telnet detection

Telnet clients (SyncTERM, PuTTY, Windows `telnet`) send telnet negotiation the moment they connect. Raw TCP clients, such as most C64 Wi-Fi modems and the C64 Ultimate's modem emulation, send nothing. With `TelnetDetectMilliseconds` above 0 (300 is a good start), the relay waits that long for the caller's first bytes and tells the BBS what it found:

- `CONNECT TELNET` when the first byte is IAC ($FF), so the BBS can answer the negotiation, undouble $FF bytes and double its own.
- `CONNECT RAW` when the caller sent nothing or something else, so the BBS leaves the data alone.

Whatever the caller sent while the relay was watching is passed to the BBS right after the line, so nothing is lost. A telnet client that waits for the server to negotiate first is reported as `RAW`, which is the same as the relay's behaviour with detection off.

The BBS port has no password. Anyone who finds it can connect and receive the next caller, so if the relay is on the internet, limit that port to your BBS's IP with the firewall rule above.

## SSH callers

With `SshPort` set (2222 is a good choice, since Windows' own OpenSSH server uses 22), callers can connect with an SSH client as well as telnet:

```
ssh -p 2222 bbs.example.com
```

There is no password and no key to set up: the relay accepts any SSH client, and the BBS does its own logon, as it does for telnet callers. The difference from telnet is that the connection is encrypted.

- An SSH session is joined to the BBS like a raw TCP caller: the BBS gets `CONNECT RAW` (SSH clients send no telnet negotiation), and busy and offline messages work as they do for telnet.
- Only interactive sessions are served. `ssh host command`, SFTP and port forwarding are refused.
- The relay makes an ECDSA and an RSA host key on first start, in `SshHostKeyFolder`. Keep them: if they change, every SSH client warns that the server's identity changed.
- The log shows these callers as `ssh #1`, `ssh #2`, and so on, and the terminal size the client asked for.
- Open the port in the firewall:

  ```powershell
  New-NetFirewallRule -DisplayName "Telnet Relay (SSH callers)" -Direction Inbound -Protocol TCP -LocalPort 2222 -Action Allow
  ```

Opening the relay to SSH is as open as telnet is: anyone who can reach the port can reach the BBS, and the BBS's own logon is the only gate. If the SSH server can't start (port in use, key folder not writable) the log says so and telnet keeps working.

## Repository layout

| Folder | Contents |
| --- | --- |
| `Application\Ultimate64BBSRelay` | The service (.NET 11) |
| `Application\Ultimate64BBSRelay.Tests` | Scenario tests |
| `Application\tools` | `fake_bbs.py`, a stand-in BBS for testing |
| `Installer\Ultimate64BBSRelayPackage` | The IsWiX / WiX installer project |
| `Installer\Deploy` | Publish output the installer packages (not in source control) |

## Build

Needs the .NET 11 SDK, and Visual Studio with the IsWiX extension for the installer.

1. Open `Application\Application.sln` and publish `Ultimate64BBSRelay` with the `FolderProfile` profile. It publishes a self-contained win-x64 build to `Installer\Deploy`. From the command line:

   ```powershell
   dotnet publish Application\Ultimate64BBSRelay -p:PublishProfile=FolderProfile
   ```

2. Open `Installer\Installer.slnx` and build `Ultimate64BBSRelayPackage`. The MSI lands in `Installer\Ultimate64BBSRelayPackage\bin\<platform>\<configuration>`. Pass `-p:MSIProductVersion=x.y.z` for a release build; local builds are `0.0.1`.

Publish again before building the installer whenever the application changes, so `Installer\Deploy` is current.

## CI and releases

GitHub Actions builds on Windows with the .NET 11 SDK. Both workflows run the tests, publish the service to `Installer\Deploy` and build the MSI (`.github/workflows/build.yml`).

- **CI** (`ci.yml`) runs on every push to `main` and every pull request. The MSI is versioned `0.0.<run number>` and attached to the run as the `relay-msi` artifact.
- **Release** (`release.yml`) runs only when you start it: Actions > Release > Run workflow, on `main`. Pick `patch`, `minor` or `major` to increment the latest `vX.Y.Z` tag, or pick `custom` and type a version such as `1.4.0`. It checks that the version is higher than the last release and within Windows Installer's limits (255.255.65535), stamps it on `Ultimate64BBSRelay.exe` and the MSI, then creates the `vX.Y.Z` tag and a GitHub release with the MSI attached and generated release notes. The first release starts from 0.0.0.

## Try it without a C64

Run the relay in a console:

```powershell
dotnet run --project Application\Ultimate64BBSRelay
```

In another window, start the stand-in BBS:

```powershell
python Application\tools\fake_bbs.py 127.0.0.1 6400
```

Call it with SyncTERM or `telnet 127.0.0.1 23`. It greets you and echoes what you type; ESC or typing BYE hangs up.

## Tests

```powershell
dotnet run --project Application\Ultimate64BBSRelay.Tests
```

These are scenario tests with real sockets on local ports: offline, connected, busy, hangups from each side, the reconnect grace period, a dead idle BBS connection, binary data with 0xFF bytes passing through unchanged, and telnet detection, and the modem link (AT commands, answering, dialing out, telnet callers, hang-ups both ways, holding a caller while the BBS sets up its modem, hanging up when the BBS sends modem commands mid-call).

## License

MIT

## Mux mode (multinode BBS)

A BBS that runs several nodes over one TCP connection sends a hello right after it connects to the BBS port (version 2; version 1 is gone, so an older BBS build gets an ERROR 3 and is closed). Then both sides exchange frames: `<type<<4 | node> <len> <payload>`.

Types: 0 DATA, 1 CALL (relay to BBS; flags byte, bit 0 = telnet caller, the board number, then the caller's address), 2 HANGUP, 3 READY, 4 DOWN, 5 PING, 6 PONG, 15 ERROR (1 bad frame, 2 unknown node, 3 version). A caller goes to the lowest READY node; a node is down after a call until the BBS sends READY again. Telnet negotiation stays in the relay, so the BBS sees plain bytes. See the Ultimate64BBS `docs/mux-protocol.md` for the full spec.

The mux settings are in the table under *Settings*. Telnet and SSH callers both work in mux mode.

The plain mode and the `FF 02` modem link are unchanged. Using a modem link and a mux link at the same time is not supported in this version.

### The hello: a host registers its boards

A host (one C64 Ultimate; several hosts can share one relay) sends this hello, and the relay answers it:

    FF 03 02 <nodes> <boards> <host name length> <host name>
    then for each board (up to 8):
    <telnet port: 2> <ssh port: 2> <name length> <name> <busy length> <busy> <offline length> <offline>

    relay to BBS:  FF 03 02 <nodes> <boards> <one status per board>

Ports are two bytes, high first; 0 means none (the board has no port of its own and is reached through the menu). A status of 0 means registered, 1 a port is in use or could not be opened, 2 the name is in use; a board that is not registered takes no calls and the others still run. The names, ports and texts come from the host, so `appsettings.json` holds no board ports.

- **Nothing listens until it is asked.** The relay opens only `BbsPort` when it starts. The caller port (`CallerPort`) and the SSH port (`SshPort`, if above 0) open when a host registers (or a plain BBS or modem link connects) and close again `BoardListenerGraceSeconds` after the last one has gone. A board's own telnet and SSH ports open and close with its registration.
- **The caller port is the menu.** With hosts registered, a caller on `CallerPort` (or `SshPort`) sees the boards of every host, numbered (the first nine), and types a number (Q or a pause of `MenuTimeoutSeconds` closes). With one board there is no menu. With several hosts each board shows its host name. A plain BBS or modem link that is connected takes the caller port instead; mixing the two is not supported.
- **Several hosts:** each host has its own connection, named by its host name. A host that registers again under the same name replaces its earlier connection; other hosts are not touched.
- **Routing:** a caller goes to the lowest READY node of that host, whichever board that node served before. The CALL frame carries the board number (flags byte, board number, then the caller's address). With no READY node the caller gets that board's Busy text; the relay's own `Messages.Busy` and `Messages.Offline` are used when a board sent none.
- **Outages:** when a host's connection ends its listeners stay open for `BoardListenerGraceSeconds` (default 1800, 30 minutes), so callers read the Offline text instead of a refused connection; a host that returns registers again and replaces them.
