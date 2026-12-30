# Agent mode (debug) — driving OpenBorders machines with agentic calls

Agent mode turns each OpenBorders machine into a **controllable endpoint**:
a small token-authenticated TCP server that exposes screen capture, input
injection, and shell commands as JSON calls. An orchestrator — a human, a
script, or an AI agent — can drive many boxes from one place. This is
OpenBorders' take on the agentic-computer-use idea (OpenAI Skydive, the
freefall clones): they put the agent on the machine; OpenBorders puts the
agent on the network and lets one agent run the whole grid.

**Status: debug/experimental. Off by default.** It grants real control
(screen, input, shell) to anyone holding the token — enable it only on
trusted networks, and only for as long as you need it.

## Enabling

1. Tray icon -> Setup -> **"Agent mode (debug)"** card.
2. Tick the checkbox. A token is generated automatically on first enable
   (or press **New** to rotate it any time).
3. Port (default **15411**) and an optional **Bind IP** (restrict the
   endpoint to one local interface; empty = all).
4. **Save & connect** — the session restarts and the endpoint starts.

Firewall: the app adds a best-effort inbound rule (`OpenBorders agent
(TCP <port>)`) when it can (admin). Without admin, add it manually:

```
netsh advfirewall firewall add rule name="OpenBorders agent (TCP 15411)" dir=in action=allow protocol=TCP localport=15411
```

The audit log lives beside the config: `%APPDATA%\OpenBorders\agent-audit.log`.

## Wire protocol (v1)

Newline-delimited JSON over TCP. The first line authenticates; everything
after is id-tagged calls:

```
C->S  {"method":"***","token":"***"}
S->C  {"ok":true,"machine":...,"machine_id":...,"version":...,"monitors":N,"protocol":1,"audit":"agent-audit.log"}
      (or {"ok":false,"error":"auth failed"} — then the connection closes)

C->S  {"id":N,"method":"<m>","args":{...}}
S->C  {"id":N,"ok":true,"result":{...}}   or   {"id":N,"ok":false,"error":"..."}
```

Auth is SHA-256 + fixed-time compared; an empty configured token refuses to
start the endpoint at all (fail closed).

## Methods

| Method | Args | Result |
|--------|------|--------|
| `ping` | — | machine, machine_id, version, uptime_s, monitors, agent |
| `list_monitors` | — | [{index, left, top, width, height, primary}] |
| `capture` | monitor?=0, max_width?=1280 (0=full) | monitor, width, height, bytes, png_b64 (real PNG) |
| `click` | x, y, monitor? (local coords; omit = absolute virtual-desktop px), button?=left, double?=0 | clicked (abs), button |
| `move` | x, y, monitor? | moved_to |
| `scroll` | delta (notches, + = up), optional x/y/monitor to position first | scrolled (wheel delta) |
| `type` | text (max 4096 chars) | typed count — layout-independent Unicode injection |
| `key` | combo, e.g. "ctrl+shift+s", "f5", "win+e" | combo, keys (VK list) |
| `shell` | command, shell_type?=cmd or ps, timeout_ms?=15000, cwd? | exit_code, stdout, stderr, timed_out (output capped 256 KB) |
| `open` | target (URL / file / folder) | started |
| `release_input` | — | releases all held buttons + modifiers (panic button) |

Input coordinates: with `monitor` set, x/y are local to that monitor;
without it, absolute virtual-desktop pixels. Injection uses the same
SendInput path (OBMK echo marker) as viewer click-to-control, so the
driven machine's hooks see it as OpenBorders input.

## obctl — the CLI

`tools/obctl.ps1` wraps the protocol (Windows PowerShell 5.1+, no deps):

```powershell
$env:OB_AGENT_TOKEN = "<token from the Setup card>"
.\tools\obctl.ps1 -Server 192.168.7.50 ping
.\tools\obctl.ps1 -Server 192.168.7.50 list_monitors
.\tools\obctl.ps1 -Server 192.168.7.50 capture -ArgsJson '{"monitor":0,"max_width":1280}' -OutPng shot.png
.\tools\obctl.ps1 -Server 192.168.7.50 click -ArgsJson '{"x":100,"y":200,"monitor":0}'
.\tools\obctl.ps1 -Server 192.168.7.50 shell -ArgsJson '{"command":"whoami"}'
```

Exit codes: 0 ok / 2 connect or token setup / 3 auth failed / 4 method
error. `-OutPng` saves a capture's PNG to disk (feed it to any vision
pipeline). The method name may be positional (first bare argument).

## Security model

- **Token required, fail closed**: an empty token refuses to start the
  endpoint. Comparison is SHA-256 + fixed-time.
- **Audit log**: every call — including auth failures — is appended with
  timestamp, remote IP, method, args (truncated; token/key/secret/password
  values masked), ok/error, and duration. **The raw token is never logged**
  (step22 asserts this).
- **Caps**: 8 concurrent connections, 2 concurrent shells, 64 KB request
  lines, 120 s idle timeout, capped shell output.
- **Bind restriction**: set Bind IP to pin the endpoint to one interface.
- **Threat model**: the token IS the credential — it grants full machine
  control (shell included). Treat it like a password: LAN-only, rotate with
  **New**, disable when idle, never port-forward it to the internet.
- Self-test **step22** exercises the endpoint in-process (auth
  reject/accept, ping, monitors, real PNG capture, shell echo, audit
  hygiene). Input methods are not fired in the self-test (injection is
  covered by step11); verify those live with obctl.

## Multi-box workflow

Run OpenBorders with agent mode on each box, keep the IPs + tokens on the
orchestrator side, and drive them with obctl (or any JSON-lines client):
capture to see, click/type/key to act, shell for anything else. Every box
keeps its own audit log — the paper trail of what the agent did, when.

Planned (not yet built): `list_windows`, region capture, audio state, file
transfer through the agent channel, broadcast calls to the whole grid.
