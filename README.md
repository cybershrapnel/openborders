# OpenBorders

Our own version of Microsoft Garage **Mouse Without Borders**: share one mouse,
keyboard and clipboard across multiple Windows PCs. Built from scratch in
C#/.NET 10 after a full reverse-engineering teardown of the original MWB
installation on this machine (see `docs/RE-FINDINGS.md`).

**Status: working — v2.1 (alpha).** All 24 self-test steps pass
end-to-end (mesh + key-proof handshake, edge handoff, mouse/keyboard
forwarding, clipboard sync, focus take-back, ALL mode, monitor-topology
math, pairing crypto, LAN-pairing E2E, grid placement, live screen
streaming, focus lock, warp zones, SAS/UAC plumbing). v2 added one-click
LAN pairing (no more re-typing the key on every machine), one-click key
rotation, and monitor-aware handoff landing; **virtual screens** stream a
paired machine's monitor live over an encrypted sideband (view,
click-to-control, file drop + pull, grid audio); v2.1 adds **focus lock**
(pin keyboard+mouse to one PC grid-wide), **warp zones** (gated edge
crossings with custom landing points), and remote **Ctrl+Alt+Del / UAC**
through an optional helper service. Alpha builds live on this repo's
**Releases** page (`OpenBorders.exe` + `OpenBorders.Svc.exe` — no .NET
install needed).

```
 ┌────────────┐   mouse/keyboard/clipboard   ┌────────────┐
 │  PC A      │ ───────────────────────────▶ │  PC B      │
 │  (owner)   │ ◀─────────────────────────── │  (driven)  │
 └────────────┘        focus handoff         └────────────┘
      push the cursor off a screen edge (or Ctrl+Alt+F2) and it reappears
      on the neighbor's screen, driving that machine.
```

## Run it

A self-contained single-file exe is built and ready — no .NET install needed.
Grab `OpenBorders.exe` from the
[Releases](https://github.com/cybershrapnel/openborders/releases) page (or
build it yourself, below) and run it:

```
OpenBorders.exe          # the app
OpenBorders.Svc.exe      # optional: remote Ctrl+Alt+Del / UAC helper (keep it next to OpenBorders.exe)
```

First launch opens the **setup wizard**:

1. Name this machine, pick a unique machine id (1–254), port (default 15200).
2. A security key is auto-generated — **the same key must be entered on every
   machine** in the grid (it's the only shared secret; think of it as MWB's
   "security key").
3. Placement happens on the **matrix hub**: each paired machine is a chip you
   can drop on any cell of a 5×3 grid around this PC — straight lines,
   L-shapes, corners, diagonals (not just the old 4 sides). Double-click an
   empty cell to pair a new machine there.
4. Save → the app minimizes to the system tray. Right-click the tray icon for
   status, per-neighbor "Switch to", All-PC mode, clipboard toggle, virtual
   screens, setup and exit.

### Adding a machine (v2 — no key re-typing)

You never hand-type the shared key again:

- **On a machine already in the grid:** tray → **"Pair new PC… (temporary
  join window)"**. Optionally tick "rotate the key first". A ~2-minute join
  window opens (UDP 15201); the list fills in as machines join. When the
  window closes it simply stops accepting joiners.
- **On the new machine:** tray → **"Join a PC on this network…"** → scan →
  pick the host → join. The key, machine id and screen side are installed
  and saved automatically; the grid reconnects.
- The window itself is the authentication: short-lived, started only by a
  physical click, LAN-only, and each joiner's key is wrapped with ECDH
  (P-256 + HKDF + AES-256-GCM) so nothing usable travels in the clear.

**Key compromise / expiry?** Tray → **"Rotate security key…"** — every
*online* machine gets the new key over the wire and reconnects by itself.
Machines that were offline keep the old key and re-join with a pairing
window.

### Virtual screens (live streaming + control + file drop)

Tray → **"Virtual screens…"** (or the hub's **Screens…** button) opens a
viewer: pick a machine on the grid, pick one of its monitors, and watch it
live in a window. The peer captures that monitor (~20 fps JPEG) and streams
it over a **sideband TCP port (its grid port + 102, default 15302)** —
deliberately not the mesh link, so video never adds latency to input
handoff. Every frame is AES-256-GCM encrypted with the grid key (same trust
root as the mesh), and the connection opens with an *encrypted hello*: a
machine without the key is refused before it even learns your monitor layout.

**Control:** the viewer has a **Control** toggle — switch it on, click the
picture, and your mouse/keyboard drive that machine (moves, clicks, wheel
and keys are forwarded and injected there, stamped so they never trigger
handoffs or get re-broadcast). Lose focus (alt-tab) or toggle off and the
target releases any held buttons/keys automatically. One capture task per
viewer connection.

**File drop:** drag files from Explorer onto the viewed picture and they are
shipped to that machine over the same encrypted sideband (256 KiB chunks,
SHA-256 verified) and land in its `Downloads\OpenBorders` folder — names are
sanitized so nothing can escape that directory. 100 MB per file, same cap as
MWB. Clicking a "file received" tray balloon opens the folder it landed in.

**Live stats:** the viewer's status bar shows fps, KB/s and round-trip
latency (a 1 Hz ping probe the peer echoes verbatim) next to the current
resolution — you can see how good the stream is before driving it. Toolbars
wrap instead of clipping at any window size or display scaling.

### Grid audio (VB-Cable over the network)

The viewer's toolbar has an **Audio** button: flip it and the host
machine's output audio streams to you over the same encrypted sideband
as the video — WASAPI loopback capture on the host, normalized to
16-bit stereo PCM, a 250 ms jitter buffer on your end. Every grid
machine can listen to every other: the grid *is* the cable.

This is the networked, encrypted sibling of VB-Cable/VBAN — we
reverse-engineered both (see `docs/VBCABLE-RE.md`): VB-Cable is a
kernel-space virtual sound card on one machine; VBAN is their
plaintext-UDP streaming protocol. Ours rides the grid-key-authenticated
AES-GCM session, so audio is only ever as readable as the grid key.

You also pick the endpoints: Settings → *Grid audio & diagnostics*
pins which output this machine streams to the grid ("Stream my output
from") and which output received audio plays back on ("Play grid audio
to") — empty follows the OS default. A real virtual audio *device*
that apps render into — our own signed OpenBorders cable — is in the
driver pipeline (`docs/DRIVERS.md`); when it lands it shows up in
those same combos, and any app routed into it rides the grid.

The viewer also has a **Files…** button: a remote file browser for the
connected peer's share root (its drop folder). See what's there, pick a
file, and it streams back over the same encrypted sideband — SHA-256
verified, collision-suffixed into your own `Downloads\OpenBorders`.
Dropped a file on one PC? Grab it from another. Same 100 MB cap, same
name sanitizer — plus a path-containment check, so a fetch can never
escape the share root.

Streaming is **dirty-rect aware**: the host captures each monitor once —
shared by every viewer watching it — hashes the frame in 64px tiles, and
only sends what changed. A static desktop costs one keyframe and then
**zero traffic**; a moving window sends just its dirty rects; deltas
composite pixel-exact on the viewer (TCP + AES-GCM make loss impossible,
so no refresh timer is needed). Fewer encodes, less bandwidth, cooler
laptops — and N viewers on one monitor cost the host one capture, not N.

True OS-level "extended display" (the peer showing up as a real monitor)
needs an IddCx virtual-display driver — that build is underway,
clean-room from MIT-licensed sources (Microsoft's IddCx sample +
VirtualDrivers), with plan and status in `docs/DRIVERS.md`.

### Focus lock, warp zones & remote Ctrl+Alt+Del

**Focus lock** pins keyboard + mouse to one machine grid-wide — no
accidental edge wanderings, no stray handoffs mid-typing. `Ctrl+Alt+L`
locks to this PC (press again to unlock); `Ctrl+Alt+Shift+L` cycles the
lock to the next PC (self → neighbors, wrapping). The tray tooltip and
menu always show the state ("Focus LOCKED here" / "Focus locked to
machine N") and two menu items toggle it with a click. While locked, edge
handoffs and directed switches are simply ignored until you unlock — the
lock is transient and never persisted.

**Warp zones** turn edges from always-on doors into gated ones:
configure a band per side (e.g. "cross Right only between 40–60% of its
height") and the cursor treats the rest of that edge as a hard wall.
Each zone also picks its landing: mirror the cursor's position, center
on the target's screen, or aim at a custom X%/Y% — a warp zone is a
portal at exact coordinates. Settings → warp zones; per-edge on this
machine, and the grid layout (hub matrix) decides which neighbor an edge
reaches.

**Remote Ctrl+Alt+Del / UAC.** Windows only honors `SendSAS` (the
Ctrl+Alt+Del screen) from a service process, so the viewer's new **CAD**
button relays the request to an optional helper: Settings → "Secure
desktop" → **Install helper service…** (one UAC click — it installs
`OpenBorders.Svc.exe` as a SYSTEM service and sets the
`SoftwareSASGeneration` policy bit). The host then raises its own secure
desktop from any viewer. The same card can move UAC prompts off the
secure desktop and onto the normal one, where a remote viewer can
actually see and click them; the tray also shows a ⚠ while a peer's
secure desktop is up (screen capture and injection can't reach it).
Without the helper everything else works exactly as before — the CAD
button just reports that the helper isn't installed.

Port **15200** was chosen deliberately: the real MWB uses 15100/15101, so both
apps can run side by side during the transition.

> Coexistence note: two mouse-sharing apps both install global input hooks.
> That works (hooks chain), but two apps fighting over edge handoffs will be
> confusing. Run one grid at a time.

### Agent mode (debug) — drive machines with agentic calls

OpenBorders can also be the **body** for an AI agent: every machine can run
a small token-authenticated control endpoint ("agent mode") that exposes
screen capture, input injection, and shell commands as JSON calls. One
orchestrator (human or AI) drives many boxes — a multi-machine, agentic take
on the Skydive/freefall idea, with OpenBorders as the network layer.

- **Off by default.** Enable in Setup → "Agent mode (debug)"; a token is
  generated on first enable. Every call is audit-logged to
  `%APPDATA%\OpenBorders\agent-audit.log` (the raw token never is).
- **Dry-run by default** (freefall's safety cornerstone): input-injecting
  calls are answered and audit-logged but never touch the screen until a
  human ticks **Live control** in Setup. `release_input` always works.
- **Talk to it** with `tools/obctl.ps1`:

```powershell
$env:OB_AGENT_TOKEN = "<token from the Setup card>"
.\tools\obctl.ps1 -Server 192.168.7.50 ping
.\tools\obctl.ps1 -Server 192.168.7.50 capture -ArgsJson '{"monitor":0}' -OutPng shot.png
.\tools\obctl.ps1 -Server 192.168.7.50 shell -ArgsJson '{"command":"whoami"}'
```

- Full protocol + method table + security notes: `docs/AGENT_MODE.md`.
- **Treat the token like a password**: it grants screen/input/shell control
  to anyone who holds it. LAN-only, trusted networks, rotate with "New",
  disable when not in use.

## Build from source

SDK: the [.NET 10 SDK](https://dotnet.microsoft.com/download/dotnet/10.0) on
your PATH (developed against 10.0.405). From the repo root:

```bash
cd src/OpenBorders

dotnet build                              # debug build
dotnet run -- --selftest                  # full end-to-end self-test (moves the real cursor ~15s)
dotnet publish -c Release -r win-x64 --self-contained true \
    -p:PublishSingleFile=true -p:EnableCompressionInSingleFile=true
# -> bin/Release/net10.0-windows/win-x64/publish/OpenBorders.exe (~52 MB)
```

The standalone published exe needs nothing extra; a plain `dotnet build` output
(`bin/Debug/.../OpenBorders.exe`) may need `DOTNET_ROOT` set to your SDK dir if
your SDK lives outside the default `C:\Program Files\dotnet`.

## The self-test is the safety net

`dotnet run -- --selftest` runs **two full sessions in one process**
(A = machine id 1 on port 15200, B = machine id 2 on port 15201, loopback,
input hooks off, real message pump) and verifies the whole stack:

| Step | What it proves |
|------|----------------|
| 1 | TCP links come up, AES-GCM handshake + key proof succeed |
| 2 | Edge handoff: A grants focus, B lands the cursor at the edge, A parks |
| 2b | A's cursor is genuinely parked/hidden after handoff |
| 3 | Mouse moves: A forwards relative deltas, B injects them (cursor moves) |
| 4 | Keyboard: a key event is forwarded and injected by B |
| 5 | Clipboard: A announces content, B requests, receives chunks, applies it |
| 6 | Take-back: A reclaims focus, B yields, state resets |
| 7 | ALL mode (Ctrl×4): input broadcasts BOTH ways (A→B and B→A inject) |
| 8 | Monitor topology: wire round-trip, landing math (side-by-side + stacked), normalize/denormalize, garbage rejection, local layout round-trip |
| 9 | Pairing crypto: ECDH symmetry, grant round-trip, wrong-nonce/pairId/tamper/truncation all denied |
| 10 | LAN pairing E2E on loopback: real pairing window, join installs key + id/side, re-pair updates in place, wrong-pairId denied, broadcast discovery |
| 10e | Slot assignment: joiner gets the first FREE id and side when earlier slots are taken |
| 11 | Virtual screens: real monitor capture → encrypted sideband stream → JPEG decode + wrong-key refusal at the hello gate |
| 11b | Click-to-control: input commands injected on the host (move/key/button/wheel/release-all), gated while no view is active, + ping RTT probe echoed |
| 12 | File-drop relay: byte-identical reassembly + SHA-256, name sanitizer (traversal/reserved names), collision suffixing |
| 13 | Grid audio: host WASAPI loopback → normalized 16-bit stereo PCM → viewer (local tone guarantees signal on idle endpoints) |
| 14 | Remote file browser: share-root listing, fetch byte-identity through SHA-256 + disk write, traversal refusal |
| 15 | Screen perf: tile differ (skip static, exact dirty rects, merge), delta compositing (JPEG-tolerant inside the rect, byte-exact outside), capture skip→delta→keyframe decisions on synthetic frames |
| 16 | Focus lock: cycling pins input grid-wide, handoffs + directed requests blocked while locked, unlock re-arms |
| 17 | Warp zones: per-side band gating (along-edge %), landing modes (mirror/center/custom), config JSON round-trip |
| 18 | SAS/UAC plumbing: secure-desktop probe, viewer CAD button → cmd 12 → host relay, helper-service listener graceful when absent |
| 19 | Grid-audio endpoint wiring: render-endpoint enumeration, persisted id round-trip, live device resolve — the virtual-cable hook |
| 20 | Frame-export OBEX parse + channel conversion (both formats, pixel-exact) + garbage-header rejection |
| 21 | Frame-export E2E with NO driver: fake producer → FrameExportReader → ScreenServer → viewer (monitor list, dimensions, motion, view-only guard) |
| 22 | Agent-mode endpoint: auth reject/accept, ping, list_monitors, real PNG capture, shell echo, unknown-method refusal, audit-log hygiene (token never logged) |

Steps 8–11 run **before** the mesh (pure logic + loopback UDP) and every
test config writes to a temp dir — the self-test can never touch your real
`%APPDATA%\OpenBorders\config.json`.

**Run it after every change.** It caught five real bugs during development
(enum exact-match dispatch, clipboard echo-guard `&&`/`||`, sync-context
dependency, ALL-mode peer lockout, stuck key-UP events in ALL mode). See
`docs/MODDING.md` for how to extend it.

## Repository layout

```
openborders/
├── OpenBorders.exe              # ready-to-run self-contained build (win-x64)
├── OpenBorders.Svc.exe          # OPTIONAL SAS/UAC helper service — deploy next to OpenBorders.exe
├── tools/
│   └── obctl.ps1                # agent-mode control CLI (the agentic-calls interface)
├── README.md                    # this file
├── docs/
│   ├── ARCHITECTURE.md          # components, threading, focus state machine
│   ├── PROTOCOL.md              # wire format, crypto, packet table
│   ├── RE-FINDINGS.md           # what we learned reverse-engineering MWB
│   ├── MODDING.md               # how to change things safely
│   ├── AGENT_MODE.md            # agent-mode (debug) protocol + security model
│   └── DRIVERS.md               # driver program status (M1–M8) + M5 frame export
├── re/
│   └── decompiled/              # ILSpy output of the real MWB (reference only)
│       ├── mwb-main/            #   MouseWithoutBorders.exe (~18.9k lines C#)
│       ├── mwb-helper/          #   MouseWithoutBordersHelper.exe
│       └── mwb-svc/             #   MouseWithoutBordersSvc.exe
├── src/OpenBorders.Svc/         # optional SYSTEM helper service (CAD / UAC desktop policy), separate exe
└── src/OpenBorders/
    ├── OpenBorders.csproj       # net10.0-windows, WinForms, x64
    ├── Program.cs               # entry: --selftest | tray app | first-run wizard | firewall rules
    ├── SelfTest.cs              # two-session end-to-end test (24 steps)
    ├── Protocol/                # PacketType, Packet (24B header, v2 types 17-20), CryptoSession (AES-GCM)
    ├── Net/                     # PeerLink (one TCP peer), Mesh (listener + dialing), ScreenServer + ScreenClient (virtual-screens sideband)
    ├── Core/                    # Session (the brain), AppConfig (JSON config), ClipboardSync, PairingManager (LAN pairing + key wrap), WarpZone (edge bands), SasClient (helper-service client), AgentServer (agent-mode control endpoint), FrameExportReader (M5 frame export)
    ├── Input/                   # Native (SendInput/Win32), Injector, InputHooks (LL hooks), MonitorTopology (v2 layouts + landing)
    └── Ui/                      # MatrixPanel (5×3 grid hub), SetupForm (dark settings), ScreenViewForm (virtual screens), TrayApp, PairHostForm + PairJoinForm, Theme
```

## Feature comparison vs. the original MWB

| Feature | MWB | OpenBorders v2 |
|---|---|---|
| Mouse/keyboard sharing across PCs | ✓ | ✓ |
| Shared security key | ✓ | ✓ (AES-256-**GCM**, MWB uses fixed-IV AES) |
| Adding a machine | re-type key + ids on every PC | ✓ **one-click LAN pairing window** (ECDH-wrapped key delivery, time-boxed) |
| Key rotation | re-type everywhere | ✓ **one click**; online peers sync over the wire, offline re-join |
| Edge handoff + screen matrix | ✓ 4 sides | ✓ **free 5×3 grid** (lines, L-shapes, corners, diagonals) |
| Multi-monitor handoff | treats desktop as one canvas | ✓ **monitor-aware landing** (per-machine topology exchange; lands on the right monitor) |
| Live screen view of a paired PC | ✗ | ✓ **virtual screens** (encrypted sideband, ~20 fps, view + click-to-control + file drop) |
| All-PC mode (Ctrl×4) | ✓ | ✓ |
| Hotkeys Ctrl+Alt+F1..F4 / S / Q, Win+L take-back | partial | ✓ |
| Focus lock + warp zones (v2.1) | ✗ | ✓ |
| Clipboard sync (text + image) | ✓ + drag-drop relay | ✓ text + image, **event-driven** (~40 ms); **file relay** = drag files onto a viewed screen (SHA-256 verified → Downloads\OpenBorders) |
| Ctrl+Alt+Del / SAS routing | ✓ (via service) | ✓ (optional `OpenBorders.Svc` helper) |
| Config storage | registry | JSON file (backupable/diffable, `.bak` on every save) |
| Wire protocol | 32/64B fixed records | 24B header + GCM, versioned (v2: topology/rotation/pairing) |
| Elevation-aware input | ✓ (helper svc) | ✗ (runs at user level) |

Deliberate non-goals for v2: per-user
certificates (the shared passphrase is the trust root, same as MWB — pairing
just makes distributing it painless).

## Known limitations (v1)

- **Clipboard sync** is event-driven: a hidden listener window catches
  `WM_CLIPBOARDUPDATE` and the sync runs in milliseconds (~40 ms measured);
  the old ~350 ms poll stays as a safety net (best-effort — if the listener
  window can't be created, polling carries on alone).
- **One cursor at a time per machine** (plus ALL-mode broadcasting). MWB's
  "stacked control" of multiple simultaneous drivers is not implemented.
- **No UAC/elevation awareness**: input forwarded to an elevated window on the
  target machine will be blocked by Windows UIPI unless OpenBorders itself
  runs elevated (and even then MWB's service does more).
- **Pointer acceleration** affects forwarded relative moves on machines with
  "Enhance pointer precision" on (injected moves get accelerated like real
  ones). Absolute-move fallback exists for handoffs; see MODDING.md.
- Self-test runs on one machine with a shared screen; the topology/landing
  **math** is covered by step 8 (side-by-side and stacked layouts), but real
  two-PC multi-monitor behavior is verified by hand (the protocol is
  identical).