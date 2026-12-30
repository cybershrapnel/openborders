# OpenBorders driver program — virtual display & virtual audio

Status: **planning + toolchain setup** (this doc is the wiring plan; build status
lives in the milestone table at the bottom). Two kernel/driver projects complete
the roadmap items the README marks as "separate project":

- **A. Virtual display (IddCx)** — a real OS-level virtual monitor, so a peer
  (or a headless machine's own screen) exists as a genuine display in Windows.
- **B. Virtual audio cable** — a real render+capture audio endpoint pair, so
  grid audio becomes a first-class device apps can target explicitly.

## Clean-room / licensing policy

Both drivers are built from **open-source ancestors only**:

| Component | Base | License |
|---|---|---|
| Virtual display | Microsoft `Windows-driver-samples` → `video/IndirectDisplay/IddSampleDriver` (IddCx 1.4, UMDF) + `IddSampleApp`; upgrade candidate: **VirtualDrivers/Virtual-Display-Driver** (`MttVDD.sln`, IddCx 1.11, HDR/EDID, shipping releases) | MIT (both) |
| Virtual audio | **OpenVAC** (KMDF 1.15 + PortCls WaveRT, 4-cable, tested) ← **AudioMirror** (MIT) ← Microsoft **SysVAD/SimpleAudioSample**; also in-repo: VirtualDrivers `Virtual-Audio-Driver (Latest Stable)` | MIT |

Proprietary drivers (VB-Cable, real virtual-display products) are **never** a
code source — REA/Ghidra analysis of them may inform *behavior* comparisons
(documented in `VBCABLE-RE.md`), but our code derives exclusively from the MIT
trees above. That keeps "our own" literally true and distributable.

## A. Virtual display (IddCx)

### What the sample gives us

`IddSampleDriver` is a UMDF indirect-display driver: `IndirectDeviceContext`
(manages the monitor + swap-chain arrival), `Direct3DDevice` (DXGI/D3D on the
render GPU), `SwapChainProcessor` (dedicated frame-processing thread). The
sample **enumerates one monitor and drops every frame** — headless by design.
`IddSampleApp` instantiates the software device from user mode.

### What we build ("OpenBordersDisplay")

1. Fork the sample; unique `DeviceGroupId` (dedicated UMDF pool — the sample
   README's production note), proper INF/device info.
2. **Frame export**: extend `SwapChainProcessor::RunCore` to copy each
   composited frame out (shared-memory ring or DXGI shared handles) instead of
   dropping it — this is the piece that makes the virtual monitor *useful*:
   user mode can read exactly what Windows rendered onto it.
3. **User-mode wiring in OpenBorders**: a `DisplayProvider` module that owns
   the export pipe and can (a) feed the exported frames into the existing
   `ScreenServer` capture path (virtual screen served to peers over the
   sideband, identical wire format), and (b) later accept peer frames for a
   mirror/re-display mode.

### Honest use cases (and the one that isn't)

- **Headless host gets a real monitor**: a PC with no display (mini-PC, lid-closed
  laptop) creates the virtual monitor; OpenBorders streams it to any peer like a
  physical one; the peer controls it. Works end-to-end with the shipped screen
  stack — this is the v1 payoff.
- **Capture/encode pipeline**: any windows arranged on the virtual monitor can
  be captured from user mode (recording, streaming, screenshots of a desktop
  arrangement).
- **NOT v1 — "peer's desktop appears as a monitor you see on your physical
  screen"**: an indirect display's content is whatever Windows composites onto
  it; showing that content back on a *physical* monitor is a user-mode
  re-display (mirror) layer on top of the frame export, not something IddCx
  does by itself. Planned as a later milestone once the export path is proven.

### Build / sign / load

- Toolchain: **WDK 10.0.26100** + **VS 2022 BuildTools** (MSVC 14.44) — both
  installed on the dev box; `msbuild IddSampleDriver.sln /p:Platform=x64
  /p:Configuration=Release` via a WDK-enabled dev shell (`vcvars64.bat` +
  Windows Kits env).
- **Test signing** (dev machines): self-signed cert
  (`New-SelfSignedCertificate -Type CodeSigningCert`), `signtool sign /fd SHA256`
  on `.sys` + catalog sign for the INF package; machine needs
  `bcdedit /set testsigning on` + reboot. **Dev box Secure Boot is currently
  OFF** (`UEFFSecureBoot=0`), so test-signed loading is viable here.
  **Staged (dev box)**: test cert created — `CN=OpenBorders Local Test Signing`,
  thumbprint `77D4B0F91ABF8218B0611C180E91D33C8F007A15`; PFX + CER + generated
  password file live in `driverlab\certs\` (outside the repo); `driverlab\
  sign-driver.cmd` signs binaries + builds/signs the catalog (reads the password
  file). Remaining user actions at install time: trust the CER (Root +
  TrustedPublisher), `bcdedit /set testsigning on`, reboot.
- **Production signing**: Microsoft attestation via Partner Center Hardware
  Developer program (paid EV cert) — the only path that loads with Secure Boot
  ON on user machines. Documented, not yet undertaken (costs money).
- Load risk: kernel/UMDF driver bugs can bugcheck. Develop and first-load in a
  **VM** or behind a restore point; Driver Verifier on during bring-up.

## B. Virtual audio cable

### What the base gives us

OpenVAC: one `src\` tree compiled into independent cable packages
(`CableConfig.h` per variant); render endpoint → per-cable `RingBuffer`
(16-bit stereo, prefill, overflow/underrun, rate-resampling between render and
capture streams) → capture endpoint. KMDF 1.15 + PortCls WaveRT. Ships
`tools\build.ps1` (build → validate → optionally sign → package), install /
uninstall cmd+ps1, a device tool, and a 16-check `OpenVACLoopbackTest.exe`
(loopback + cross-cable isolation, `OVERALL: PASS` when healthy).

### What we build ("OpenBorders Cable")

1. Fork OpenVAC; ship **one branded cable** first (`Speakers (OpenBorders)` /
   `Microphone (OpenBorders)`), keeping the multi-cable machinery available.
2. Reuse its build/sign/package/test pipeline as-is (MIT attribution kept in
   `THIRD-PARTY-NOTICE.md`).

### Wiring into grid audio (user mode — no driver changes)

Today `ScreenServer.AudioLoop` loopback-captures the **default render
endpoint** (NAudio `WasapiLoopbackCapture`). With a cable installed:

- **Host side — per-app audio to peers**: add an endpoint choice
  (`AppConfig.AudioSourceDeviceId`); when set, capture *that* render endpoint
  instead of the default. Point any app's output at `Speakers (OpenBorders)`
  and only that app's audio streams to the viewer. NAudio's
  `WasapiLoopbackCapture(device)` already accepts a target MMDevice — wiring is
  a config field + a device-picker combo in the viewer/Setup UI.
- **Viewer side — peer audio as a local source**: add
  `AppConfig.AudioSinkDeviceId`; play received audio into the cable's render
  endpoint, and other local apps (OBS, Discord, a DAW) capture
  `Microphone (OpenBorders)` to consume the peer's audio as a microphone.
- Self-test: a new step drives the cable endpoints when present (tone into
  cable render → assert PCM out of cable capture, mirrored of step 13's
  loopback trick), SKIPs gracefully when the driver isn't installed.

## Build system survey (dev box findings)

- **Toolchain**: VS 2022 BuildTools (MSVC 14.44) + WDK/SDK **10.0.26100**
  installed. The standalone WDK (winget `Microsoft.WindowsWDK.10.0.26100`) does
  **not** register the `WindowsUserModeDriver10.0` / `WindowsKernelModeDriver10.0` /
  `WindowsApplicationForDrivers10.0` MSBuild platform toolsets into BuildTools
  (MSB8020). The NuGet package mode (WDS `packages.config` →
  `Microsoft.Windows.WDK.x64 10.0.28000.3231`, wired by the repo's root
  `Directory.Build.props`) supplies `WindowsSdkDir`/`WDKContentRoot` but — verified
  by grep — has **no toolset-registration consumers**; it does not fix MSB8020
  either. The registered fix is the **WDK VS component**:
  `vs_installer.exe modify --add Component.Microsoft.Windows.DriverKit.BuildTools`
  (the same component the WDS `BuildEnvironment.ps1` probes via vswhere).
  Installer pitfalls (learned the hard way): a lingering `VBCSCompiler.exe` /
  MSBuild node trips the pre-check (**exit 8006, "VSProcessesRunning"**) — kill
  them first; and `--passive`/`--quiet` must be launched **elevated from the
  start** (**exit 5007** otherwise). `driverlab\add-wdk-component-admin.cmd`
  self-elevates and handles both — double-click + one UAC approval.
- **VDD repo** (`VirtualDrivers/Virtual-Display-Driver`, MIT): both drivers are
  MSBuild solutions using those same driver toolsets
  (`MttVDD.vcxproj` = UserMode, audio `Main.vcxproj` = KernelMode), so the same
  NuGet package unlock applies (props pointed at the restored `packages\` tree).
  Audio driver = MikeTheTech virtual speaker + virtual microphone pair with
  spatial sound / exclusive mode / volume; display driver = HDR/EDID/IddCx 1.11.
- **OpenVAC** builds with its own `tools\build.ps1` (PS 5.1) using a *portable*
  toolchain: `clang-cl` (LLVM — not installed on the dev box) + MSVC
  `link.exe` (lld-link produces images the kernel loader rejects) + WDK/SDK
  10.0.26100 trees + `signtool`/`Inf2Cat`/`InfVerif`/`stampinf` (all present in
  Windows Kits). Kept as the audio **fallback/cross-check** — its 16-check
  `OpenVACLoopbackTest.exe` is the best available loopback/isolation test rig.
- **Decision**: primary path = MSBuild + NuGet WDK packages for both drivers
  (one toolchain, one restore); fallback = OpenVAC portable toolchain
  (requires `winget install LLVM.LLM` + assembling `-ToolRoot`).

## Milestones

| # | Milestone | Status |
|---|---|---|
| M1 | Toolchain: WDK 10.0.26100 + BuildTools + sample/OpenVAC/VDD sources local | **done** |
| M2 | `IddSampleDriver` builds + test-signs unmodified | **done** (2026-12-30): VS component installed → artifacts `IddSampleDriver.dll` + `IddSampleApp.exe` + auto-catalog, `MSBUILD_EXIT=0`. Pitfalls fixed en route: NuGet-package props neutralized (package ships `Build.Tasks.18.0.dll`, targets want 17.0 under MSBuild17 → MSB4062; installed Kits 26100 has 17.0 ✓); toolsets land platform-scoped (`Platforms\x64\PlatformToolsets\…`, not top-level); Spectre libs absent → `-p:Driver_SpectreMitigation=false` (MSB8040) |
| M3 | OpenVAC builds + test-signs unmodified (`tools\build.ps1`) | **done (via VDD)** — `VirtualAudioDriver.sys` (KMDF audio; package INF+cat) and `MttVDD.dll` (IddCx 1.11 HDR display) build clean (`AUDIO_EXIT=0` / `DISPLAY_EXIT=0`) and are signed with the staged cert (consistent Inf2Cat catalogs). Gaps fixed en route: WDF submodule init; ATL component (`Microsoft.VisualStudio.Component.VC.ATL`); package-28000 `um\iddcx\1.11` headers (vcxproj include patch); `-p:IDDCX_LIB_PATH=<pkg>\c\Lib\10.0.28000.0\um\x64\iddcx\1.11\` (Kits 26100 has no 1.11 libs). OpenVAC itself still needs LLVM clang-cl |
| M4 | Virtual monitor loads & appears in Display settings (test-signing on) | pending — needs reboot |
| M5 | Frame export in `SwapChainProcessor` + user-mode reader proof | **both sides done + E2E proven** (driver: vdd branch `openborders-m5` @ 577a45a, built + test-signed + NULL-DACL fix; reader: `FrameExportReader` + config flag + Setup card; self-test steps 20–21, bar 21/21 — 2026-12-30). Real-hardware proof: install + test-signing reboot on this server in a user-timed maintenance window |
| M6 | `OpenBorders Cable` endpoints load; loopback test PASS | pending — needs reboot |
| M7 | Grid-audio endpoint selection (host source / viewer sink) + self-test step | **done** (71e686e): `AudioEndpoints` + config fields + SetupForm combos + device-aware capture/playback; self-test **step19** green (19/19 ALL PASSED) |
| M8 | Virtual screen served from swap-chain export (headless-host use case) | pending — rides M5 |
| M9 | Mirror re-display mode; attestation signing (production) | future |

M4/M6 need `testsigning on` + a reboot — a deliberate user decision, not
something this program does silently.

## M5 — Frame export design (v1, 2026-12-30)

**Tap point** (`MttVDD/Driver.cpp`, `SwapChainProcessor::RunCore` ~:3495–3553): the
acquire/release loop already holds every composited surface
(`IddCxSwapChainReleaseAndAcquireBuffer2` → `pD3D12Surface`/`pSurface` +
`PresentationFrameNumber`) and then *discards* it — the driver logs "VDD consumes the
surface without sending it to a device" and reports `IDDCX_FRAME_STATUS_DROPPED`.
The export taps between acquire and `IddCxSwapChainFinishedProcessingFrame`.

**Mechanism** (MttVDD is UMDF = user mode → Win32 named objects, no kernel tricks):

- When export is enabled, the driver creates per-processor-instance named objects:
  section `Global\OpenBorders.FrameExport.<n>` (64-byte header + w·h·4) and event
  `Global\OpenBorders.FrameExport.Ready.<n>`.
- Per frame: surface → `ID3D11Texture2D::GetDesc()` (w/h/format/stride) →
  `CopyResource` into a `D3D11_USAGE_STAGING` texture → `Map` → memcpy pixels into
  the mapped section → header update (magic `OBEX`, version, frameNumber, w, h,
  DXGI_FORMAT, stride, QPC timestamp) → `SetEvent(Ready)`.
- **v1 = D3D11 path only**: enabling export forces `d3d12SwapChain=false` (D3D12
  readback needs a readback heap + fences — v2).
- Gating: new setting `OpenBordersExport` via the existing config pattern
  (`EnabledQuery`, cf. `D3D12SwapChainEnabled`), default **off** → zero overhead
  when unused.
- Throttle: skip a copy when the QPC delta < `OpenBordersExportMinIntervalMs`
  (default 16 ms); the loop only wakes on new frames anyway, and TileDiffer
  dedupes unchanged tiles downstream regardless.

**Reader side (OpenBorders)**: new `Core/FrameExportReader.cs` — opens section +
event by name, waits, validates the header, and feeds pixels into the existing
capture pipeline as a screen source → TileDiffer → same `ob-screen-frame` stream
path (AAD unchanged); viewers render in `ScreenViewForm`. SetupForm gains a
"Virtual monitors (beta)" card listing detected `OpenBorders.FrameExport.*`
sections. This completes M8: a headless host runs MttVDD and the grid streams its
virtual monitor like any other screen.

**Risks / open items**: section-name collisions across adapters (suffix with the
render-adapter LUID); HDR formats (R10G10B10A2/scRGB) need a reader-side
conversion decision (v1: accept BGRA8/RGBA8 only); driver restart races (reader
re-opens on `ERROR_FILE_NOT_FOUND`, resets the event); multi-processor ordering
(one section per processor, reader picks by index).

### Driver-side implementation — DONE (2026-12-30)

Landed in the vdd clone, branch `openborders-m5`, commit `1155715` (Driver.h +
Driver.cpp + vdd_settings.xml; builds clean `DISPLAY_EXIT=0`, signed with the
test cert — dll + regenerated catalog). What shipped:

- `SwapChainProcessor` gained `InitExport / ExportFrame / EnsureExportSection /
  CloseExportSection / CloseExport`; the frame loop taps the acquired
  `dxgiSurface` right before the driver releases it.
- Config gate `OpenBordersExportEnabled` (settings map → registry
  `OPENBORDERSEXPORT` / xml `OpenBordersExport`); when **off** the loop pays
  exactly one boolean test per frame — zero behavior change.
- When **on**: forces the D3D11 swap-chain path (D3D12 readback deferred to v2),
  copies each surface through a `D3D11_USAGE_STAGING` texture into
  `Global\OpenBorders.FrameExport.<n>` (56-byte `OBEX` header at offset 0,
  payload at 64), then signals `Global\OpenBorders.FrameExport.Ready.<n>`.
  Throttled to ~60 fps via QPC interval. v1 accepts single-surface 2D
  BGRA8/RGBA8 only; every failure path logs and degrades to "export disabled"
  — the display itself is never broken by the export code.
- Destructor closes event/section/staging; section is recreated lazily at the
  first frame's real dimensions (and on geometry change).

**Enablement (after driver install + reboot)** — either:

- registry: `reg add HKLM\SOFTWARE\MikeTheTech\VirtualDisplayDriver /v OPENBORDERSEXPORT /t REG_DWORD /d 1 /f`
- or xml: `<OpenBordersExport>true</OpenBordersExport>` in `vdd_settings.xml`
  next to the driver (shipped default: `false`)

then restart the display adapter / reboot. The driver log gains
"OpenBorders frame export ENABLED (instance)." when the gate is on.

**DACL fix (2026-12-30 follow-up, vdd branch `openborders-m5` @ 577a45a)**:
the export section + event are created with a NULL-DACL security descriptor
(unrestricted). The UMDF host creates them in a service context while the
OpenBorders app runs interactive NON-elevated — a default service DACL can
deny the app access. advapi32 is loaded dynamically (no link-input changes).
Rebuilt + re-signed.

### Reader side — DONE (2026-12-30)

Shipped in OpenBorders (main):

- **`Core/FrameExportReader.cs`** — probes `Global\OpenBorders.FrameExport.Ready.0..7`
  and, for each live instance, runs a reader thread that waits on the event,
  maps the section, validates the `OBEX` header, and caches the full frame.
  `GrabLatest()` converts the cached BGRA8/RGBA8 payload into a fresh 24bpp
  `Bitmap` (both formats decode to identical pixels — asserted in step20).
  Event handles re-open every 10 s so driver restarts are picked up; every
  Win32 failure degrades to "no virtual monitors" and never touches the
  normal screen path.
- **`ScreenServer`** — `EffectiveMonitors()` appends detected virtual monitors
  after the physical ones (ack JSON + cmd1 bounds follow automatically);
  `Watch()` routes indices >= physical count to a `MonitorCapture` fed by the
  reader's `captureOverride` (fresh bitmap per call, as the capture contract
  requires). Virtual monitors are **view-only in v1**: input commands aimed at
  virtual indices are dropped (injecting would hit the real desktop, not the
  headless display).
- **Config** — `VirtualMonitorsEnabled` (default false; additive field, older
  configs omit it). **SetupForm** — "Virtual monitors (beta)" card: checkbox +
  live probe status (`#0: 1920x1080 (N frames)`, or guidance when nothing is
  exported yet).
- **Self-test step20** — synthetic OBEX section through parse + conversion for
  both formats (pixel-exact channel-order assertions), plus rejection of
  zeroed/truncated headers.
- **Self-test step21** — full E2E with NO driver: an in-process fake producer
  creates real named section + event and streams animated OBEX frames through
  `FrameExportReader` → `ScreenServer` → viewer (monitor list, dimensions,
  frame motion, and the view-only input guard all asserted). It uses
  session-local test names (`Local\…`) via a reader prefix hook because a
  non-elevated process cannot create `Global\` sections (err 5 —
  SeCreateGlobalPrivilege; `Global\` events are exempt).
  Full bar: **21/21 PASS** (2026-12-30).

The reader → screen-server → viewer pipeline is proven end-to-end by step21.
What remains is REAL-HARDWARE proof. This host is a production server (busy
with other tasks), so the install + test-signing reboot happens in a
user-timed maintenance window. Sequence when ready: run
`install-test-drivers.cmd` (one UAC click) → reboot → verify loads (M4/M6) →
enable the export gate and hot-restart the display adapter (no second reboot)
→ M5 hardware proof (virtual monitor in the viewer list + Settings card) →
M7 cable-pin verification.
