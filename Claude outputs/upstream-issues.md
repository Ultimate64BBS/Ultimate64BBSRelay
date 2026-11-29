# Issue 1: c64_deploy — upload local files to the device over FTP

**Problem.** There is no tool to put a local file or folder on the device. Iterating on a C64 program
(build on the PC, run on a real Ultimate) means copying by hand or going through the firmware's file manager.

**Proposal.** A `c64_deploy` tool: upload a local file or folder to a device folder over FTP.
- Refuses unless `C64BRIDGE_DEPLOY_ROOTS` lists the device folders it may write below (default: nothing is writable).
- `dryRun` lists what would be uploaded; `uppercase` stores names upper case for C64 file systems.
- Skips symbolic links and dot-files; creates missing folders; replaces files of the same name.
- Docs: `doc/deploy.md`.

I have this working against a C64 Ultimate (including autostart from `/sd`) and can open a PR.

# Issue 2: c64_watch — passive screen view, clip recording, and capture that doesn't hijack the stream

**Problem.**
1. `c64_graphics capture_frame` binds its own random UDP port and repoints the device's video stream at it. It replaces
   any stream the user already set up (for example for a viewer), and it times out when packets don't arrive.
2. There is no way to look at the screen without asking the device to do something, and no way to record a short clip.
3. Some MCP clients start more than one server process. Only one can bind a UDP port, so the others get nothing.

**Proposal.** A `c64_watch` tool (opt in with `C64BRIDGE_VIDEO_LISTEN=<port>`):
- `status`, `snapshot` (newest frame as PNG, with its age), `record` (GIF or PNG sequence, optional `background`), `start`, `stop`.
- Only accepts packets from the device address unless told otherwise; reports rejected packets.
- Several servers on one machine: the one that owns the port shares its newest frame in a folder; the others
  read it and take the port over if the owner goes away. No process is killed.
- `capture_frame` uses the watcher's frames while it is listening, and falls back to today's behaviour otherwise.
- Docs: `doc/watch.md`. Tests: owner/follower, takeover, GIF round trip against an independent decoder.

I can open a PR for this separately from `c64_deploy`.
