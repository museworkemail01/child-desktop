# Child Desktop

Run an AI agent or script on a Windows **child session** - a second desktop with its own
pointer and keyboard focus - without taking over your main desktop. You watch it in a
monitor window, or minimise the window and let it work in the background. Closing the
monitor window stops the worker.

This release is **compilation-free**: it ships prebuilt x64 binaries. Installation is one
double-click.

## What's inside

| Piece | Role |
|---|---|
| `ChildMonitor.exe` | GUI window that connects to the child session and keeps it alive |
| `Launcher.exe` | Runs as SYSTEM (scheduled task, at logon) and starts the worker inside the child session |
| `Worker.exe` | Runs inside the child session: screenshots, mouse, keyboard, window control. Fail-closed: refuses to run outside the child session |
| `mailbox\` | File-based command mailbox: `inbox\<id>.json` in, `outbox\<id>.result.json` (and `<id>.jpg`) out |

## Requirements

- Windows 10/11, **64-bit**
- An administrator account (only for installation: one UAC prompt)
- .NET Framework 4.x runtime (built into Windows 10/11)
- Child Sessions: officially supported on **Pro / Enterprise / Education**.
  **Home editions are not officially supported** but the full chain has been tested on
  Windows 11 Home 22H2. Windows RT, Server Core and Hyper-V Server are not supported.

## Install (one double-click)

1. Download the release ZIP and extract it. Tip: right-click the ZIP -> Properties ->
   check "Unblock" before extracting, to avoid Mark-of-the-Web warnings.
2. Double-click `install.bat` and confirm the UAC prompt.

That installs the three executables into `C:\ChildDesktop` (any other path works too -
pass `-BaseDir`), creates the mailbox folders, grants the **installing account** write
access to the install folder, and registers the `ChildDesktopLauncher` scheduled task
(SYSTEM, triggered at every logon).

Command-line alternatives:

```powershell
powershell -NoProfile -ExecutionPolicy Bypass -File install.ps1                     # default path
powershell -NoProfile -ExecutionPolicy Bypass -File install.ps1 -BaseDir E:\Tools\cd # custom path
powershell -NoProfile -ExecutionPolicy Bypass -File install.ps1 -DryRun             # preview, changes nothing
powershell -NoProfile -ExecutionPolicy Bypass -File install.ps1 -Uninstall          # remove
```

The installer verifies the SHA-256 checksums of the bundled executables before
installing, stops a previous instance if one is running, and is idempotent (running it
again re-installs cleanly).

## First run

1. Run `C:\ChildDesktop\ChildMonitor.exe`. The UAC prompt is normal
   (enabling child sessions requires administrator rights).
2. The child desktop opens inside the window. Sign in with your account password.
   PIN-only sign-in will prompt inside the window instead of logging in silently.
3. If the first connection fails, reboot once - child sessions were just enabled.
4. Minimise the window to let it work in the background. **Closing the window stops the worker.**

## Mailbox protocol

Write a command as UTF-8 JSON to `mailbox\inbox\<id>.json`, then optionally create an
empty marker file `mailbox\inbox\<id>.json.ready` to signal "fully written". Without a
marker, a file is processed only after its size and modification time have been stable
for two poll rounds (about 1 second).

`id` rules: 1-64 characters, only `A-Za-z0-9._-` (it is used in output file names).
A duplicate id is never re-executed (at-most-once, tracked in `mailbox\processed.txt`).

| Action | Fields | Effect |
|---|---|---|
| `ping` | - | answers `pong` (liveness check) |
| `screenshot` | - | saves `outbox\<id>.jpg` |
| `click` | `x`, `y` | left-click at absolute coordinates |
| `move` | `x`, `y` | move the mouse there |
| `wheel` | `delta` | scroll; positive = up, negative = down |
| `type` | `text` | type Unicode text (control characters are stripped) |
| `key` | `key` | one key: `ENTER`, `ESC`, `TAB`, `SPACE`, `BACKSPACE`, `DELETE`, `UP`, `DOWN`, `LEFT`, `RIGHT`, `HOME`, `END`, or a single `A-Z`/`0-9` |
| `open_notepad` | - | open and focus Notepad (demo) |
| `list_windows` | - | visible window titles in the result `detail` |

The child desktop is fixed at 1280x720; coordinates map to that space. Key combinations
are intentionally not supported by the protocol.

Examples:

```json
{"id":"a1","action":"screenshot"}
{"id":"a2","action":"click","x":100,"y":100}
{"id":"a3","action":"type","text":"hello"}
```

Results appear in `mailbox\outbox\<id>.result.json`:

```json
{"id":"a1","action":"screenshot","status":"ok","detail":"saved","screenshot":"a1.jpg","time":"2027-01-01 12:00:00"}
```

`status` is `ok`, `duplicate`, `rejected` or `unknown` (`unknown` means the command may
have partially executed; it is never re-run).

### Stopping

Create `mailbox\STOP` (or `STOP` next to the executables). The worker rejects and consumes
all pending commands, then exits. Deleting STOP does not resume old commands. Closing the
monitor window also stops the worker (liveness event).

## Security

- The worker validates on **every** command that it is inside the expected child session
  and refuses to run otherwise; it never falls back to the main desktop.
- The liveness event the worker watches is ACL'd to the current user only.
- The mailbox is **unauthenticated**: anyone who can write to the inbox folder can drive
  the child desktop. Keep the install folder private.
- Child and main sessions share the same account, files and permissions. **This is not a
  sandbox.** Prefer not to launch single-instance apps (browsers) from the child session -
  they may activate on the main desktop.
- The scheduled task runs as SYSTEM and is a privileged persistence point - remove it
  with the uninstall command when no longer needed.

## Antivirus / SmartScreen

The executables are unsigned (built with the Windows built-in C# compiler). SmartScreen
may show "Windows protected your PC" on first run - choose **More info -> Run anyway**.
If a scanner flags a file, verify its SHA-256 against `SHA256SUMS.txt` and report the
false positive. You can also rebuild the binaries yourself with `build.ps1` (see below).

## Uninstall

```powershell
powershell -NoProfile -ExecutionPolicy Bypass -File install.ps1 -Uninstall
```

This deletes the scheduled task and the install folder (as a safety guard the folder is
only removed when it is named `ChildDesktop` or `child-desktop`). Manual equivalent:

```powershell
schtasks /Delete /TN ChildDesktopLauncher /F
Remove-Item -Recurse C:\ChildDesktop
```

## Building from source (optional)

```powershell
powershell -NoProfile -ExecutionPolicy Bypass -File build.ps1
```

Uses the built-in .NET Framework 4.x compiler (`csc.exe`); no SDK or packages needed.
All three programs take their working directory from their own executable location, so
the package can live in any folder (the default is `C:\ChildDesktop`).

## Troubleshooting

- Logs: `monitor.log` (window), `launcher.log` (SYSTEM launcher), `worker.log` (worker).
- `Worker started in child session N` in `worker.log` means the full chain is up.
- Connection timeout reasons: Home/SKU without the loopback stack, the
  `Allow delegating default credentials` policy blocking the credential prompt, or
  needing one reboot after child sessions were first enabled.
- If the launcher logs "No child session found": the monitor window is not connected -
  start `ChildMonitor.exe` first.

## Limitations

- One active child session at a time (OS rule).
- Fixed 1280x720 desktop.
- Windows 8/8.1: child sessions exist, but these binaries use the Windows 10-era
  MsRdpClient10 control - untested and likely to fail. Use Windows 10/11.
- The child session cannot be locked and has no screen saver.

## License

MIT - see [LICENSE](LICENSE).
