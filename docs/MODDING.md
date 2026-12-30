# Modding OpenBorders

How to change things safely. The self-test (`dotnet run -- --selftest`) is
your safety net — **run it after every change**; it takes ~20 s and has
already caught three real bugs (enum exact-match dispatch, clipboard echo
guard, sync-context dependency).

## 0. The build loop

```bash
cd <repo>/src/OpenBorders        # needs the .NET 10 SDK on PATH
dotnet build && dotnet run --no-build -- --selftest   # must end: ALL STEPS PASSED
```

To ship: `dotnet publish -c Release -r win-x64 --self-contained true
-p:PublishSingleFile=true -p:EnableCompressionInSingleFile=true`, then copy
`bin/Release/net10.0-windows/win-x64/publish/OpenBorders.exe` over
`<repo>\OpenBorders.exe`.

GUI smoke test (tray app boots, no crash, no log spam):

```bash
cd bin/Debug/net10.0-windows
timeout 6 ./OpenBorders.exe  # exit 124 = ran fine (prefix DOTNET_ROOT=<sdk dir> if your SDK lives outside C:\Program Files\dotnet)
tail "$APPDATA/OpenBorders/openborders.log"
# clean up strays if needed:  cmd /c "taskkill /F /IM OpenBorders.exe"
```

## 1. Golden rules

1. **Wire values are forever.** `PacketType` numbers, header layout,
   MouseEvents flags, ErrorCodes, ClipboardFormats: append-only, never
   renumber (PROTOCOL.md §8). Changing crypto/semantics ⇒ bump
   `Packet.ProtocolVersion`.
2. **Bit-test event flags, never exact-match.** `Move` arrives combined with
   `Relative`/`Absolute` (0x10001). A `switch (ev) { case MouseEvents.Move: }`
   silently drops every move — this exact bug cost hours once.
3. **x64 SendInput offsets** (INPUT union @8, MOUSEINPUT dwExtraInfo @32 —
   not the x86 4/28). If you rebuild buffers by hand, re-run self-test 3/4.
4. **Clipboard COM only on the clipboard STA thread.** Never call
   `System.Windows.Forms.Clipboard.*` from mesh/UI threads — post an action
   (`PostToSta`). The class is headless-testable *because* of this rule.
5. **Echo guards are ORs.** "Skip if we already have it OR just applied it"
   (`hash == _localHash || hash == _lastAppliedHash`). AND-version re-announced
   forever (network spam bug, caught by smoke test).
6. **Logging never throws.** Every `Session.Log`/`AppConfig.Log` path is
   try/catch-wrapped; keep it that way.

## 2. Common modifications

### Add a new packet type
1. `Protocol/PacketType.cs`: append at the end (never renumber).
2. `Protocol/Packet.cs`: add fields + `BuildPayload`/`ParsePayload` cases —
   **both**. Both switches default to an empty payload, so missing either
   one silently corrupts the packet (FocusLock=20 shipped without its
   cases: peers parsed `PData=0` and the whole feature looked dead —
   self-test step 16 caught it). Always assert a serialize→parse
   round-trip in the self-test step that exercises the type.
3. `Core/Session.cs`: dispatch case in `OnPacket`.
4. If it's a broadcast, decide `MachineIds.All` vs unicast and use
   `TrySend`/`BroadcastClipboard`-style helpers accordingly.
5. Self-test: add a step if the feature is user-visible.

### Change hotkeys
`Input/InputHooks.cs` → `EvaluateHotkeys()` (table + Ctrl-tap state) and
`HotkeyAction` enum; actions land in `Session.OnHotkey`. Keep hotkey
evaluation on the *physically typing* machine (the hook only sees local
input). Remember: hotkeys are consumed locally (`return 1`) and never
forwarded.

### Add a clipboard format (e.g. files, rich text)
1. New `ClipboardFormats.X` constant (append).
2. `ClipboardSync.TryReadLocalClipboard`: detect + serialize + hash;
   `ApplyRemoteClipboard`: deserialize + set.
3. Size caps: keep the `Max*Bytes` guards; chunks are already 256 KiB.
4. **Cross-machine file drag-drop** is the big one: it needs MWB-helper-style
   drop-source/dataobject plumbing (see `re/decompiled/mwb-helper/`) — that's
   a project, not a patch. The announce/request/chunk machinery below the
   format layer is ready for it.

### Replace clipboard polling with event-driven detection
Documented in the `ClipboardSync` class header: create the
`AddClipboardFormatListener` message-only window **on the UI thread** (where
`Application.Run` pumps it) and forward `WM_CLIPBOARDUPDATE` into
`TryReadLocalClipboard`. Keep the poll as a fallback (listener windows miss
changes while a full-screen app hogs the message queue). Beware: the earlier
attempt failed with RegisterClassEx error 87 in the *headless* context —
that's why polling is the default; on-thread-with-pump is the supported
placement.

### Tune handoff behavior
- Landing spot: `FocusGrant` PA/PB are ratios (0..1000) of the *giver's*
  screen — change the math in `Session` where the grant is built, and where
  `HandleFocusGrant` maps it back.
- Edge sensitivity / park position: `InputHooks` edge detection +
  `Session.ParkCursor`.
- Handoff refusal: `HandleFocusGrant` sends `FocusAck(ok:false)` /
  `ErrorCodes.Busy` — plug your policy there (e.g. "only when idle").

### Change crypto / key derivation
`Protocol/CryptoSession.cs`. **You must bump `Packet.ProtocolVersion`** and
expect mixed-version grids to refuse each other (`Error(VersionMismatch)`).
Keep: per-packet nonce uniqueness (prefix‖counter), header-as-AAD, kill-link
on tag failure. If you want per-machine identity instead of a shared
passphrase, that's a trust-model change: design doc first (see §4).

### Multi-monitor / DPI
Injection maps 0..65535 against the **virtual screen**
(`SystemInformation.VirtualScreen`). If you add per-monitor DPI awareness,
audit: `Injector.MoveAbsolute` mapping, `InputHooks` edge detection bounds,
and `Session.ParkCursor` — all three must agree on which coordinate space
they speak. The self-test is single-monitor; add a step that runs with a
synthetic second monitor if you touch this area.

## 3. Extending the self-test

`SelfTest.cs` runs two full Sessions in one process (A=id1:15200, B=id2:15201,
loopback, hooks OFF, manual message pump). Pattern for a new step:

1. Gate behind the previous step (a failure blocks later steps — they build
   on the same state).
2. Drive the world through public APIs (`sa.SelfTestSyntheticMove`,
   `RequestFocusTo`, `SelfTestClipboardPush`, ...), not internals.
3. Observe via the `InjectedMouse`/`InjectedKey` events and public state
   (`ClipboardAppliedHash`, `IsNeighborConnected`) — **not** via shared
   cursor position: on one shared screen, A's park overwrites B's landing,
   so position checks measure the wrong actor (real bug, fixed by switching
   to event observation).
4. `PumpUntil(predicate, timeoutMs)` for async waits; keep timeouts
   generous (CI-less box, real cursor, real clipboard).
5. Remember: polling is disabled during the test
   (`SetClipboardPolling(false)`) because both sessions share one real
   clipboard — synthetic pushes are the only reliable source of changes.

## 4. Bigger changes (design notes)

- **Per-machine certificates instead of shared passphrase**: replace
  `DeriveKey(passphrase)` with an ECDH or PSK exchange inside Hello/HelloAck;
  the key-proof structure already carries a nonce — the plumbing exists.
  Trust root moves from "everyone knows the key" to "each machine has a
  pinned identity". Bump protocol version.
- **Ctrl+Alt+Del / SAS**: needs a Windows service (like MWB's Svc) to inject
  into the secure desktop. Out of scope for a tray app; the decompiled
  `mwb-svc/` shows the elevation-launch pattern.
- **Elevation-aware forwarding**: MWB runs a helper elevated so it can drive
  UAC prompts. Same service story as SAS.
- **Stacked control (multiple simultaneous drivers)**: the input-acceptance
  rule already allows any authenticated peer to drive; what's missing is
  conflict policy (per-event last-writer-wins today). Decide semantics
  (mouse = last wins, keyboard = exclusive?) before building UI for it.
- **Audio/session sharing, file transfer**: the mesh is generic
  (announce/request/chunk already exists for clipboard) — a file-transfer
  feature is mostly reusing `ClipboardSync`'s transfer machinery with a
  different packet family.

## 5. Environment gotchas

- **dotnet not on PATH** (custom SDK installs): add your SDK dir to PATH per
  shell. Plain `dotnet build` exes may need `DOTNET_ROOT` set to the SDK dir;
  the published self-contained exe needs nothing.
- **ilspycmd** (via `dotnet tool install -g ilspycmd`) lives in
  `%USERPROFILE%\.dotnet\tools\` as a `.cmd` shim (no `.exe`).
- **If the real MWB is installed**: it runs on ports 15100/15101 — don't kill
  it; OpenBorders coexists on 15200. But don't run two *input-grabbing* grids
  at once — hooks chain, handoffs fight.
- **Toolchain file-masking quirk**: the file-write pipeline used during
  development has, at least once, replaced a numeric constant after
  `WM_QUIT =` with `***` (secret-scanner false positive), and tool *displays*
  can render file bytes inconsistently. If a syntax error appears in code you
  just wrote and the bytes look wrong, verify with Python byte counts
  (`open(p,'rb').read().count(b'...')`) and fix via Python byte surgery.
  (Hit while writing ClipboardSync.cs; decimal `18` also got masked once —
  build-from-char-codes worked.)
- **Bash is git-bash**: `taskkill //F` fails (pass-through); use
  `cmd /c "taskkill /F /IM OpenBorders.exe"`. `os.system('rm -rf ...')`
  routes through cmd and fails silently — use git-bash `rm -rf`.
- **Self-test moves the real cursor** (~15 s) and types nothing visible;
  run it when the user isn't mid-task if possible.

## 6. Debugging playbook

| Symptom | First places to look |
|---|---|
| Links never come up | log: `session started` → handshake lines; firewall for port 15200; dial rule (lower id dials) |
| "invalid key" / link killed | keys differ on the two machines; GCM tag failure = wrong key or corruption — link dies by design |
| Cursor doesn't move on handoff | self-test step 2/3; check `InjectedMouse` events fire; x64 offsets; bit-test dispatch |
| Keys stick | `ReleaseAll` on focus change; modifier state in `Injector.ReleaseAll` list |
| Clipboard spam / never syncs | echo guards (OR rule); `PollingEnabled`; STA thread alive (log: `clipboard sync started`); `ClipboardAnnounce` in log |
| Tray menu stale | `StatusChanged` → 1 s UI timer; Session rebuild on config save |
| App won't start | mutex per port (another instance?); config JSON corrupt (log: `config load failed` → defaults) |

Log: `%APPDATA%\OpenBorders\openborders.log` — UTC timestamps, one event per
line, grep-friendly (`session started`, `edge handoff`, `clipboard ...`).