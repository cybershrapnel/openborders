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
3. **Live control** decides how the endpoint acts:
   - **unchecked (default) = dry-run** — input-injecting calls
     (`click` / `move` / `scroll` / `type` / `key` / `drag` / `mouse_down`
     / `mouse_up` / `open`) answer `{"dry_run":true,...}` and are
     audit-logged as `<method>[dry]`, but never touch the screen.
     Observation calls (`ping`, `capture`, `list_monitors`,
     `list_windows`, `wait`, `clipboard_get`) stay live.
   - **checked = live** — calls are injected for real.
4. Port (default **15411**) and an optional **Bind IP** (restrict the
   endpoint to one local interface; empty = all).
5. **Save & connect** — the session restarts and the endpoint starts.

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
C->S  {"method":"auth","token":"<token>"}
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
| `capture` | monitor?=0, max_width?=1280 (0=full), optional region x/y/width/height (clamped into the monitor) | monitor, region?, width, height, bytes, png_b64 (real PNG) |
| `click` | x, y, monitor? (local coords; omit = absolute virtual-desktop px), button?=left, double?=0 | clicked (abs), button |
| `move` | x, y, monitor? | moved_to |
| `scroll` | delta (notches, + = up), optional x/y/monitor to position first | scrolled (wheel delta) |
| `type` | text (max 4096 chars) | typed count — layout-independent Unicode injection |
| `key` | combo, e.g. "ctrl+shift+s", "f5", "win+e" | combo, keys (VK list) |
| `shell` | command, shell_type?=cmd or ps, timeout_ms?=15000, cwd? | exit_code, stdout, stderr, timed_out (output capped 256 KB) |
| `open` | target (URL / file / folder) | started |
| `release_input` | — | releases all held buttons + modifiers (panic button; never dry-run gated) |
| `list_windows` | — | timed_out, windows:[{z, hwnd, title, class_name, pid, rect}] — Z-order, 200 cap, 4 s hang-resistant budget |
| `wait` | ms?=250 (0–30000) | slept_ms |
| `mouse_down` / `mouse_up` | button?=left, right or middle | button, down, sent |
| `drag` | x1, y1, x2, y2, steps?=20, monitor?, button? | from, to, steps, button — move, press, interpolate, release |
| `clipboard_get` | — | text (capped 1 MB), chars, truncated |
| `clipboard_set` | text (max 1 MB) | set, chars |
| `batch` | steps:[{method, args}, …] (1–8), rationale? | count, requested, stopped_early, stop_note?, rationale?, steps:[{index, method, ok, dry_run?, result? or error?}] — freefall `act_batch` parity; the dry-run gate applies per step |

Input coordinates: with `monitor` set, x/y are local to that monitor;
without it, absolute virtual-desktop pixels. Injection uses the same
SendInput path (OBMK echo marker) as viewer click-to-control, so the
driven machine's hooks see it as OpenBorders input.

**Dry-run (default ON)** — freefall's safety cornerstone, adopted: while
dry-run is on, the input-injecting methods (`click`, `move`, `scroll`,
`type`, `key`, `drag`, `mouse_down`, `mouse_up`, `open`) answer
`{"dry_run":true,"method":...,"note":...}` and are audit-logged as
`<method>[dry]` — nothing is injected. The mode is a human-gated Setup
checkbox (**Live control**), applied on Save & connect; there is
deliberately no `set_mode` call, because the token already grants full
control and dry-run exists to catch *accidental* actions. `release_input`
is never gated (a panic release must always work); `shell`,
`clipboard_set` and all observation methods stay live in both modes.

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
- **Dry-run by default**: input methods are logged, never injected,
  until a human ticks **Live control** in Setup (see Methods above).
- Self-test **step22** exercises the endpoint in-process (auth
  reject/accept, ping, monitors, real PNG capture, shell echo, audit
  hygiene). **step23** covers the freefall-inspired extensions: dry-run
  gating + the `[dry]` audit marker, `list_windows` against a real Form,
  `wait`, live `move`/`drag`/mouse holds (the config's dry-run flag is
  flipped mid-test), clipboard round-trip, region capture — and
  re-asserts the raw token never reaches the audit log.
  **step24** covers `batch` (dry planning, live ordered execution, early
  stop, caps, nesting refusal).

## Design references

Agent mode is OpenBorders' answer to the agentic computer-use wave, and the
open implementations were studied before building:

- **OpenAI Skydive** (Dec 2026) — the proprietary computer-use agent that
  started it all ("see what's on your screen, click, type, navigate").
- **[freefall](https://github.com/walidboulanouar/freefall)** (MIT, 47k+
  stars, v0.6.0) — "the #1 open-source alternative": a Swift/Rust **client**
  (screen capture, input injection, on-screen companion + draw overlay) plus
  a Python **brain** (any LLM), speaking a versioned WebSocket protocol
  (`protocol/freefall-protocol.v1.json` — JSON-Schema-contracted,
  loopback-only by default, **dry-run is the default mode**, capability
  negotiation, macOS Accessibility element queries, confirm-before-risky
  flows, brain identity proofs, MCP bridge, `act_batch`/`finish` planner
  tools). Its README officially disclaims look-alike repos (e.g.
  `hawerjamon/freefall` is NOT canonical) — `walidboulanouar` is the one.
- Related: `colonelpanic8/freefall` (Rust; Skydive client for
  Linux/Windows/Android), `starixs/StarDive`, `lingdujieshuo/freefall-windows`.

### What maps to what

| freefall concept | OpenBorders agent mode |
|---|---|
| Client (capture + inject + companion) | This app: `capture`/`click`/`type`/… over the agent endpoint; OBMK-marked injection |
| Brain (LLM loop, any model) | The orchestrator — an AI agent driving `obctl` (or raw JSON-lines) |
| Brain↔client WebSocket protocol v1 | Agent protocol v1 above — JSON-lines TCP; **token auth instead of loopback, because the brain is usually ANOTHER machine** (that is the multi-box point) |
| Modes (dry-run default, background, drive, guide) | **dry-run shipped** (the default; Setup "Live control" flips it); background/drive/guide not yet |
| Capabilities (`ax.query`, `draw`, `routines`, `voice.out`, …) | Partial: monitors + capture + `list_windows` (Win32 EnumWindows, hang-resistant); full UI-Automation element query = planned |
| Routines (macro replay) | Not yet |
| Confirm-before-risky / SafetyEvent | Audit log + token discipline + the human-gated Setup toggle |
| Activity log | `agent-audit.log` (equivalent, masked args) |
| `act_batch` / `finish` planner tools | **`batch` method shipped** (≤8 steps, per-step results, dry-run aware, early stop); `finish` stays orchestrator-side |

Threat-model difference: freefall keeps the brain loopback (the client trusts
only its own child process, plus identity proofs); agent mode is built for a
**remote** brain, so auth (fail-closed token) + audit logging carry the
security load instead of loopback.

## Multi-box workflow

Run OpenBorders with agent mode on each box, keep the IPs + tokens on the
orchestrator side, and drive them with obctl (or any JSON-lines client):
capture to see, click/type/key to act, shell for anything else. Every box
keeps its own audit log — the paper trail of what the agent did, when.

Shipped from the freefall study (v2.2.0-agent2 + agent3): **dry-run default mode**
(gated + `[dry]`-audited), `list_windows` (their `ax.query` at Win32
depth), **drag + mouse_down/mouse_up holds** (their executor vocabulary),
`wait`, **clipboard get/set** (their `copy`), **region capture**, and
**`batch` calls** (their `act_batch`: ≤8 steps, per-step results,
dry-run aware, early stop on first failure).

Planned (not yet built): UI-Automation **element-level query/hit** (their
`ax.query` / `ax.hit` depth — control trees, not just windows), routines
(macro replay), confirm flows for risky operations, a machine-readable
schema file for this protocol (they ship JSON Schema +
cross-implementation spec tests — worth doing before the method set grows
further), audio state, file transfer through the agent channel, and
broadcast calls to the whole grid.


## Hot rollover (v2.5): `update` — self-update from the grid

The `update` method lets an operator (or the brain, on their behalf) replace
this machine's exe with a new build and restart — no hands on the keyboard.

- Args: `url` (required), `sha256` (recommended), `confirm:true` (required —
  this method STOPS the app), `stage_only` (optional: download + verify only,
  never touches the process), `token` (optional bearer for private-repo asset
  URLs — masked in the audit log, never persisted).
- Flow: download (200 MB cap; plain http only for loopback/RFC1918 hosts,
  https otherwise; MZ-header check rejects error pages) → sha256 verify →
  preflight target-dir writability → spawn detached child
  (`OpenBorders.exe --rollover <staged> <target> <pid>`) → answer → exit
  after 900 ms. The child: waits for the old pid to exit (bounded, then
  force-kill), backs the old exe up as `.prev` (one generation), copies the
  staged build over the target, re-verifies the sha, relaunches, and keeps
  the staged file for rollback. Log: `%TEMP%\OpenBorders-rollover.log`.
- Gating: `update` is in the dry-run gated set on BOTH ends — the agent's
  `AgentDryRun` and the brain's `live:true` must each allow it (double gate,
  same as click/move). `stage_only` is still gated (it downloads).
- Private-repo releases: the web download URL 404s without a browser
  session; use the API asset URL
  `https://api.github.com/repos/<owner>/<repo>/releases/assets/<assetId>`
  with `token` (the method sends `Accept: application/octet-stream` + Bearer).
- LAN distribution without any token: serve the exe from a trusted LAN host
  (`http://<lan-ip>:<port>/OpenBorders.exe`) — plain http is allowed for
  RFC1918 hosts by design, so a grid peer can pull builds from the main PC.
- Rollback: `<target>.prev` (one generation) + the staged file in
  `%TEMP%\OpenBorders-update\`.
