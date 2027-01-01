using System.Diagnostics;
using System.Drawing.Imaging;
using System.Runtime.InteropServices;
using System.Text.Json;
using NAudio.CoreAudioApi;
using NAudio.Wave;
using OpenBorders.Core;
using OpenBorders.Input;
using OpenBorders.Net;
using OpenBorders.Protocol;

namespace OpenBorders;

/// <summary>Locally generated 100 Hz tone at low amplitude — self-test step 13
/// plays it into the default render endpoint so the WASAPI loopback always has
/// something to capture, even on an idle machine. Effectively inaudible.</summary>
file sealed class ToneProvider : IWaveProvider
{
    double _phase;
    public WaveFormat WaveFormat { get; }
    public ToneProvider() => WaveFormat = new WaveFormat(44100, 16, 2);
    public int Read(byte[] buffer, int offset, int count)
    {
        int frames = count / 4;
        for (int f = 0; f < frames; f++)
        {
            double v = Math.Sin(_phase) * 0.1;
            _phase += 2.0 * Math.PI * 100.0 / WaveFormat.SampleRate;
            if (_phase > 6.283185307179586) _phase -= 6.283185307179586;
            short s = (short)(v * 32767);
            int o = offset + f * 4;
            buffer[o] = (byte)(s & 255);
            buffer[o + 1] = (byte)((s >> 8) & 255);
            buffer[o + 2] = (byte)(s & 255);
            buffer[o + 3] = (byte)((s >> 8) & 255);
        }
        return frames * 4;
    }
}

/// <summary>
/// End-to-end self-test: runs TWO full sessions (machine A id=1, machine B
/// id=2) inside this process on loopback ports 15200/15201, with global
/// input hooks disabled, and exercises the real protocol:
///
///   1. link up (TCP + AES-GCM handshake + identity check)
///   2. edge handoff: A triggers a Right-side handoff -> B takes focus,
///      lands its cursor, acks; A becomes driven and parks its cursor
///   3. mouse forwarding: A sends synthetic relative moves -> B injects
///      them -> the REAL cursor must move by the expected delta
///   4. keyboard forwarding: A sends 'A' keydown/up -> B injects it
///   5. clipboard sync: A sets the clipboard -> B must apply the same content
///   6. take-back: A reclaims focus locally -> unparked, free again
///   7. ALL mode (Ctrl×4): everyone's input is broadcast to everyone —
///      A's synthetic moves reach B AND B's synthetic moves reach A
///      (regression cover for the host-only-forwarding lockout bug)
///   8. v2 topology: monitor layout wire round-trip, landing-monitor math
///      for side-by-side and stacked layouts, normalize/denormalize, and
///      garbage rejection (runs BEFORE the mesh — no cursor involved)
///   9. v2 pairing crypto: ECDH agreement, HKDF wrap-key symmetry,
///      AES-GCM round-trip, wrong-nonce/wrong-pairId/tamper rejection,
///      and the full JoinGrant JSON payload path
///  10. v2 LAN pairing E2E on loopback: open a real pairing window, join it
///      (key installed, id + side assigned), re-join a second machine (next
///      free id/side), and verify a WRONG pairId is denied with the joiner's
///      config untouched
///
/// Notes:
///  * The test moves/positions the real cursor of this machine (it is the
///    only screen both "machines" share). Run it when that's acceptable.
///  * Everything runs on the calling STA thread with a manual message pump
///    (Application.DoEvents) so the clipboard listener windows receive
///    WM_CLIPBOARDUPDATE without a full Application.Run.
///  * Exit code 0 = all steps passed.
/// </summary>
public static class SelfTest
{
    private const int PortA = 15200;
    private const int PortB = 15201;
    private const string Key = "selftes…4567";

    public static int Run()
    {
        Console.WriteLine("OpenBorders self-test: two sessions (A=id1:15200, B=id2:15201) on loopback");
        Console.WriteLine("NOTE: the real cursor will move during this test (~15 seconds).");

        AppConfig cfgA = MakeConfig(1, "SELFTEST-A", PortA, 2, "SELFTEST-B", PortB, NeighborSide.Right);
        AppConfig cfgB = MakeConfig(2, "SELFTEST-B", PortB, 1, "SELFTEST-A", PortA, NeighborSide.Left);

        Session sa = new(cfgA);
        Session sb = new(cfgB);

        List<string> failures = new();
        try
        {
            // ---- Step 8: v2 monitor topology (pure logic, no sessions) ----
            {
                List<string> step8 = new();
                // Synthetic peer layout: two monitors side by side, second is primary.
                List<MonitorRect> peer = new()
                {
                    new MonitorRect(0, 0, 1920, 1080, false),
                    new MonitorRect(1920, 0, 2560, 1440, true),
                };
                List<MonitorRect> back = MonitorTopology.Decode(MonitorTopology.Encode(peer));
                if (back.Count != 2 || !back[0].Equals(peer[0]) || !back[1].Equals(peer[1]))
                    step8.Add("wire round-trip changed the layout");

                // Exiting RIGHT lands on the peer's leftmost monitor...
                if (MonitorTopology.PickLandingIndex(peer, NeighborSide.Right, peer[1]) != 0)
                    step8.Add("Right handoff did not pick the leftmost peer monitor");
                // ...exiting LEFT lands on the rightmost.
                if (MonitorTopology.PickLandingIndex(peer, NeighborSide.Left, peer[0]) != 1)
                    step8.Add("Left handoff did not pick the rightmost peer monitor");
                // Up/DOWN use horizontal overlap: cursor in monitor 0's band -> 0,
                // cursor inside monitor 1's band -> 1.
                if (MonitorTopology.PickLandingIndex(peer, NeighborSide.Down, new MonitorRect(100, 100, 500, 400, false)) != 0)
                    step8.Add("Down handoff from band 0 did not pick monitor 0");
                if (MonitorTopology.PickLandingIndex(peer, NeighborSide.Up, new MonitorRect(2000, 100, 1000, 500, false)) != 1)
                    step8.Add("Up handoff from band 1 did not pick monitor 1");

                // Grid placement: exit-edge -> neighbor resolution for lines,
                // L-shapes and diagonals (aligned beats diagonal; the wrong
                // half-plane never fires).
                // Legacy v2.0.0 config migration: "side" -> grid cell.
                AppConfig mig = new();
                mig.Neighbors.Add(new NeighborConfig { LegacySide = NeighborSide.Up, MachineId = 7, Host = "h" });
                AppConfig.MigrateGrid(mig);
                if (mig.Neighbors[0].GridX != 0 || mig.Neighbors[0].GridY != -1 || mig.Neighbors[0].LegacySide != null)
                    step8.Add("legacy side migration wrong (expected Up -> (0,-1), legacy field dropped)");
                NeighborConfig derived = new() { GridX = 1, GridY = -1 };
                if (derived.Side != NeighborSide.Right)
                    step8.Add($"derived Side wrong for (1,-1): got {derived.Side}, expected Right");
                List<NeighborConfig> grid = new()
                {
                    new NeighborConfig { GridX = 1, GridY = 0, MachineId = 2, Host = "b" },  // right
                    new NeighborConfig { GridX = 1, GridY = -1, MachineId = 3, Host = "c" }, // up-right (diagonal)
                    new NeighborConfig { GridX = 0, GridY = 1, MachineId = 4, Host = "d" },  // below
                    new NeighborConfig { GridX = -1, GridY = 0, MachineId = 5, Host = "e" }, // left
                };
                if (MonitorTopology.PickNeighborForExit(grid, NeighborSide.Right)?.MachineId != 2)
                    step8.Add("exit Right must prefer the aligned (1,0) over the diagonal (1,-1)");
                if (MonitorTopology.PickNeighborForExit(grid, NeighborSide.Down)?.MachineId != 4)
                    step8.Add("exit Down must pick (0,1)");
                if (MonitorTopology.PickNeighborForExit(grid, NeighborSide.Left)?.MachineId != 5)
                    step8.Add("exit Left must pick (-1,0)");
                if (MonitorTopology.PickNeighborForExit(grid, NeighborSide.Up)?.MachineId != 3)
                    step8.Add("exit Up must fall back to the diagonal (1,-1) when nothing is aligned");
                List<NeighborConfig> lshape = new()
                {
                    new NeighborConfig { GridX = 1, GridY = 0, MachineId = 2, Host = "b" },
                    new NeighborConfig { GridX = 1, GridY = 1, MachineId = 3, Host = "c" },
                };
                if (MonitorTopology.PickNeighborForExit(lshape, NeighborSide.Right)?.MachineId != 2)
                    step8.Add("L-shape: exit Right must still prefer the aligned (1,0)");
                List<NeighborConfig> diagOnly = new()
                {
                    new NeighborConfig { GridX = 2, GridY = -1, MachineId = 6, Host = "f" },
                };
                if (MonitorTopology.PickNeighborForExit(diagOnly, NeighborSide.Up)?.MachineId != 6)
                    step8.Add("diagonal-only grid: exit Up must reach (2,-1)");
                if (MonitorTopology.PickNeighborForExit(diagOnly, NeighborSide.Down) != null)
                    step8.Add("diagonal fallback must not fire for the wrong half-plane");

                if (MonitorTopology.At(peer, 2000, 100) is not MonitorRect hit || hit.Left != 1920)
                    step8.Add("At() found the wrong monitor");
                if (MonitorTopology.At(peer, 5000, 5000) != null)
                    step8.Add("At() returned a monitor for an off-layout point");

                var (nx, ny) = MonitorTopology.NormalizeWithin(peer[0], 960, 540);
                var (px, py) = MonitorTopology.DenormalizeWithin(peer[0], nx, ny);
                if (Math.Abs(px - 960) > 1 || Math.Abs(py - 540) > 1)
                    step8.Add($"normalize/denormalize round-trip drifted: ({px},{py}) vs (960,540)");

                // Garbage rejection: truncated blob, zero count, negative size.
                if (MonitorTopology.Decode(new byte[] { 2, 0, 0, 0, 1, 2 }).Count != 0)
                    step8.Add("Decode accepted a truncated blob");
                if (MonitorTopology.Decode(new byte[] { 0, 0, 0, 0 }).Count != 0)
                    step8.Add("Decode accepted count=0");
                byte[] neg = MonitorTopology.Encode(new List<MonitorRect> { new(0, 0, -5, 10, false) });
                if (MonitorTopology.Decode(neg).Count != 0)
                    step8.Add("Decode accepted a negative-width monitor");

                // This machine's real layout must enumerate and round-trip too.
                List<MonitorRect> local = MonitorTopology.GetLocalMonitors();
                if (local.Count == 0) step8.Add("GetLocalMonitors returned nothing");
                else if (!MonitorTopology.Decode(MonitorTopology.Encode(local)).SequenceEqual(local))
                    step8.Add("local layout did not survive the wire round-trip");

                Console.WriteLine((step8.Count == 0 ? "PASS" : "FAIL") + "  step8: monitor topology (wire RT, landing math, mapping, garbage rejection)");
                failures.AddRange(step8.Select(s => "step8: " + s));
            }

            // ---- Step 9: v2 pairing crypto (pure logic, no sockets) ----
            {
                List<string> step9 = new();
                const string pairId = "a1b2c3d4e5f60718";
                string nonce = Convert.ToHexString(System.Security.Cryptography.RandomNumberGenerator.GetBytes(16)).ToLowerInvariant();

                using System.Security.Cryptography.ECDiffieHellman hostEx = PairingCrypto.NewEphemeral();
                using System.Security.Cryptography.ECDiffieHellman joinEx = PairingCrypto.NewEphemeral();
                byte[] hostPub = PairingCrypto.ExportPublic(hostEx);
                byte[] joinPub = PairingCrypto.ExportPublic(joinEx);

                // Public-key export/import round-trip.
                using System.Security.Cryptography.ECDiffieHellman reimported = PairingCrypto.ImportPublic(hostPub);
                if (!PairingCrypto.ExportPublic(reimported).SequenceEqual(hostPub))
                    step9.Add("public key export/import round-trip mismatch");

                // Both sides derive the SAME wrap key (ECDH + HKDF symmetry).
                byte[] wrapHost = PairingCrypto.DeriveWrapKey(hostEx, joinPub, pairId);
                byte[] wrapJoin = PairingCrypto.DeriveWrapKey(joinEx, hostPub, pairId);
                if (!wrapHost.SequenceEqual(wrapJoin))
                    step9.Add("wrap keys disagree between host and joiner");
                if (wrapHost.Length != 32)
                    step9.Add($"wrap key is {wrapHost.Length} bytes, expected 32");

                // The full wire payload path: JoinGrant JSON -> AES-GCM wrap
                // (AAD = pairId|nonce) -> unwrap -> JSON -> fields intact.
                var wireOpts = new System.Text.Json.JsonSerializerOptions
                {
                    PropertyNamingPolicy = System.Text.Json.JsonNamingPolicy.CamelCase,
                    DefaultIgnoreCondition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull,
                };
                JoinGrant grant = new()
                {
                    Key = "rotated-selftest-key-99887766",
                    HostId = 1,
                    HostName = "SELFTEST-HOST",
                    Port = 15200,
                    AssignedId = 7,
                    Rotated = true,
                };
                byte[] wrapped = PairingCrypto.Wrap(wrapHost, PairingCrypto.AadFor(pairId, nonce),
                    System.Text.Encoding.UTF8.GetBytes(System.Text.Json.JsonSerializer.Serialize(grant, wireOpts)));
                byte[]? plain = PairingCrypto.Unwrap(wrapJoin, PairingCrypto.AadFor(pairId, nonce), wrapped);
                if (plain == null) step9.Add("grant failed to unwrap with the joiner's key");
                else
                {
                    JoinGrant? got = System.Text.Json.JsonSerializer.Deserialize<JoinGrant>(plain, wireOpts);
                    if (got == null || got.Key != grant.Key || got.AssignedId != 7 || got.HostId != 1 ||
                        got.HostName != "SELFTEST-HOST" || got.Port != 15200 || !got.Rotated)
                        step9.Add("grant payload changed through the wrap/unwrap path");
                }

                // Replay/tamper/pairId-mismatch rejection.
                if (PairingCrypto.Unwrap(wrapJoin, PairingCrypto.AadFor(pairId, "deadbeef"), wrapped) != null)
                    step9.Add("unwrap succeeded with the WRONG nonce (replay not blocked)");
                byte[] wrongPairWrap = PairingCrypto.DeriveWrapKey(hostEx, joinPub, "ffffffffffffffff");
                if (PairingCrypto.Unwrap(wrongPairWrap, PairingCrypto.AadFor(pairId, nonce), wrapped) != null)
                    step9.Add("unwrap succeeded with the WRONG pairId");
                byte[] tampered = (byte[])wrapped.Clone();
                tampered[tampered.Length - 1] ^= 0xFF;
                if (PairingCrypto.Unwrap(wrapJoin, PairingCrypto.AadFor(pairId, nonce), tampered) != null)
                    step9.Add("unwrap succeeded on TAMPERED ciphertext");
                if (PairingCrypto.Unwrap(wrapJoin, PairingCrypto.AadFor(pairId, nonce), new byte[8]) != null)
                    step9.Add("unwrap succeeded on a truncated blob");

                Console.WriteLine((step9.Count == 0 ? "PASS" : "FAIL") + "  step9: pairing crypto (ECDH symmetry, grant RT, nonce/pairId/tamper rejection)");
                failures.AddRange(step9.Select(s => "step9: " + s));
            }

            // ---- Step 10: v2 LAN pairing end-to-end on loopback (no UI) ----
            {
                List<string> step10 = new();
                AppConfig hostCfg = new()
                {
                    MachineId = 1, MachineName = "SELFTEST-PAIRHOST", Port = 15200,
                    Key = "***", FirstRun = false,
                    SavePathOverride = TestConfigPath("pairhost"),
                };
                string newKey = "rotated-grid-key-e2e-1234567890";

                using PairingManager host = new(hostCfg);
                try
                {
                    host.StartHost(newKey, rotatesKey: true, windowSeconds: 20, log: _ => { });

                    PairOffer direct = new()
                    {
                        PairId = host.PairId,
                        Name = "SELFTEST-PAIRHOST",
                        HostId = 1,
                        Port = 15200,
                        ProtocolVer = Packet.ProtocolVersion,
                        Endpoint = new System.Net.IPEndPoint(System.Net.IPAddress.Loopback, PairingManager.UdpPort),
                    };

                    // 10a: fresh joiner — key installed, first free id + cell.
                    AppConfig joinCfg = new() { MachineId = 99, MachineName = "SELFTEST-JOINER", Port = 15300, Key = "", FirstRun = true, SavePathOverride = TestConfigPath("joiner") };
                    (bool ok, string message, JoinGrant? grant) res =
                        PairingManager.JoinAt(direct.Endpoint, direct, joinCfg, "SELFTEST-JOINER", 15300);
                    if (!res.ok) step10.Add("join failed: " + res.message);
                    else
                    {
                        if (joinCfg.Key != newKey) step10.Add($"key not installed (got '{joinCfg.Key}')");
                        if (joinCfg.MachineId != 2) step10.Add($"joiner assigned id {joinCfg.MachineId}, expected 2 (first free)");
                        if (joinCfg.Neighbors.Count != 1) step10.Add($"joiner has {joinCfg.Neighbors.Count} neighbors, expected 1");
                        else
                        {
                            NeighborConfig n = joinCfg.Neighbors[0];
                            // The host placed the joiner at its first-free cell
                            // (-1,0) = Left; from the joiner the host sits at
                            // the negated cell (1,0) = Right. (v2.0.0 had both
                            // machines claim "Left" — geometrically
                            // inconsistent; the grid model mirrors the views.)
                            if (n.MachineId != 1 || n.Host != "127.0.0.1" || n.Port != 15200 || n.GridX != 1 || n.GridY != 0)
                                step10.Add($"neighbor entry wrong: id={n.MachineId} host={n.Host}:{n.Port} cell=({n.GridX},{n.GridY})");
                        }
                        if (res.grant == null || !res.grant.Rotated || res.grant.HostName != "SELFTEST-PAIRHOST")
                            step10.Add("grant payload incomplete/wrong");
                    }

                    // 10b: re-pair from the SAME endpoint (the key-rotation
                    // scenario): the host must update that machine in place —
                    // same id, same cell, name refreshed — not mint a new slot.
                    // (On loopback both joiners share 127.0.0.1, so a genuinely
                    // new second machine can't be distinguished from a re-pair;
                    // 10e covers fresh-slot assignment against a seeded host.)
                    AppConfig join2 = new() { MachineId = 98, MachineName = "SELFTEST-JOINER2", Port = 15301, Key = "", FirstRun = true, SavePathOverride = TestConfigPath("joiner2") };
                    var res2 = PairingManager.JoinAt(direct.Endpoint, direct, join2, "SELFTEST-JOINER2", 15301);
                    if (!res2.ok) step10.Add("re-pair join failed: " + res2.message);
                    else if (join2.MachineId != 2 || join2.Neighbors.Count != 1
                        || join2.Neighbors[0].MachineId != 1 || join2.Neighbors[0].Name != "SELFTEST-PAIRHOST"
                        || join2.Key != newKey)
                        step10.Add($"re-pair did not update in place: id={join2.MachineId} neighbors={join2.Neighbors.Count} keyOk={join2.Key == newKey}");
                    // The HOST's record must show the refreshed name on the SAME cell.
                    NeighborConfig? hostSlot = hostCfg.Neighbors.FirstOrDefault(n => n.MachineId == 2);
                    if (hostCfg.Neighbors.Count != 1 || hostSlot == null || hostSlot.Name != "SELFTEST-JOINER2" || hostSlot.GridX != -1 || hostSlot.GridY != 0)
                        step10.Add($"host slot not refreshed in place: count={hostCfg.Neighbors.Count} name={(hostSlot?.Name ?? "?")} cell=({hostSlot?.GridX},{hostSlot?.GridY})");

                    // 10c: wrong pairId must be DENIED and leave the joiner's config untouched.
                    PairOffer bogus = new() { PairId = "deadbeefdeadbeef", Name = "X", Endpoint = direct.Endpoint };
                    AppConfig join3 = new() { MachineId = 97, Key = "", FirstRun = true, SavePathOverride = TestConfigPath("joiner3") };
                    var res3 = PairingManager.JoinAt(bogus.Endpoint, bogus, join3, "X", 15302);
                    if (res3.ok) step10.Add("join with WRONG pairId was accepted (must be denied)");
                    if (join3.Key != "" || join3.Neighbors.Count != 0 || join3.MachineId != 97)
                        step10.Add("denied joiner's config was modified");

                    // 10d: broadcast discovery (informational — subnet broadcast
                    // may not loop back on every network config; 10a-c are the
                    // authoritative checks since JoinAt itself is unicast).
                    List<PairOffer> offers = PairingManager.ScanForOffers(1500);
                    bool sawHost = offers.Any(o => o.PairId == host.PairId);
                    Console.WriteLine($"      (discovery scan: {offers.Count} window(s){(sawHost ? ", including the pairing host" : " — broadcast may not loop back here; unicast join above is authoritative")})");
                }
                finally { host.Dispose(); }

                Console.WriteLine((step10.Count == 0 ? "PASS" : "FAIL") + "  step10: LAN pairing E2E (join+key install, re-pair in place, wrong-pairId denial)");
                failures.AddRange(step10.Select(s => "step10: " + s));
            }

            // 10e: fresh-cell assignment with occupied ids/cells — a second
            // host window whose config already holds ids 2,3 on cells
            // (-1,0)/(1,0) (the old Left/Right sides) must hand the joiner
            // id 4 at cell (0,-1) (Up — next in preference order).
            {
                List<string> step10e = new();
                AppConfig host2Cfg = new()
                {
                    MachineId = 1, MachineName = "SELFTEST-PAIRHOST2", Port = 15200,
                    Key = "***", FirstRun = false,
                    SavePathOverride = TestConfigPath("pairhost2"),
                    Neighbors =
                    {
                        new NeighborConfig { GridX = -1, GridY = 0, MachineId = 2, Host = "10.88.0.2", Name = "TAKEN-2", Port = 15202 },
                        new NeighborConfig { GridX = 1, GridY = 0, MachineId = 3, Host = "10.88.0.3", Name = "TAKEN-3", Port = 15203 },
                    },
                };
                string newKey2 = "second-window-key-e2e-0987654321";
                using PairingManager host2 = new(host2Cfg);
                try
                {
                    host2.StartHost(newKey2, rotatesKey: false, windowSeconds: 20, log: _ => { });
                    PairOffer offer2 = new()
                    {
                        PairId = host2.PairId,
                        Name = "SELFTEST-PAIRHOST2",
                        HostId = 1,
                        Port = 15200,
                        ProtocolVer = Packet.ProtocolVersion,
                        Endpoint = new System.Net.IPEndPoint(System.Net.IPAddress.Loopback, PairingManager.UdpPort),
                    };
                    AppConfig join4 = new() { MachineId = 96, MachineName = "SELFTEST-JOINER4", Port = 15303, Key = "", FirstRun = true, SavePathOverride = TestConfigPath("joiner4") };
                    var res4 = PairingManager.JoinAt(offer2.Endpoint, offer2, join4, "SELFTEST-JOINER4", 15303);
                    if (!res4.ok) step10e.Add("join against seeded host failed: " + res4.message);
                    else
                    {
                        // The HOST assigned the joiner its id (first free: 4).
                        if (join4.MachineId != 4) step10e.Add($"expected host-assigned id 4 (2,3 taken), got {join4.MachineId}");
                        if (join4.Key != newKey2) step10e.Add("second window key not installed");
                        if (join4.Neighbors.Count != 1 || join4.Neighbors[0].MachineId != 1 || join4.Neighbors[0].Host != "127.0.0.1"
                            || join4.Neighbors[0].GridX != 0 || join4.Neighbors[0].GridY != 1)
                            step10e.Add($"joiner neighbor entry wrong: count={join4.Neighbors.Count} cell=({join4.Neighbors.FirstOrDefault()?.GridX},{join4.Neighbors.FirstOrDefault()?.GridY})");
                        // The HOST's record of the joiner must use the first
                        // FREE cell ((0,-1) = Up — (-1,0)/(1,0) were seeded).
                        NeighborConfig? hostView = host2Cfg.Neighbors.FirstOrDefault(n => n.MachineId == 4);
                        if (host2Cfg.Neighbors.Count != 3 || hostView == null)
                            step10e.Add($"host did not record the joiner (neighbors={host2Cfg.Neighbors.Count})");
                        else if (hostView.GridX != 0 || hostView.GridY != -1)
                            step10e.Add($"host assigned cell ({hostView.GridX},{hostView.GridY}), expected (0,-1) (Left,Right taken)");
                    }
                    Console.WriteLine((step10e.Count == 0 ? "PASS" : "FAIL") + "  step10e: id/cell assignment skips occupied cells (id 4, cell (0,-1))");
                    failures.AddRange(step10e.Select(s => "step10e: " + s));
                }
                finally { host2.Dispose(); }
            }

            // 11: virtual screens E2E — the host captures a real monitor and
            // streams encrypted JPEG frames to a loopback viewer; a wrong grid
            // key must be refused at the encrypted-hello gate.
            {
                List<string> step11 = new();
                AppConfig scrCfg = new()
                {
                    MachineId = 11, MachineName = "SELFTEST-SCREEN", Port = 15400,
                    Key = "***", FirstRun = false,
                    SavePathOverride = TestConfigPath("screen-host"),
                };
                ScreenServer? srv = null;
                try
                {
                    srv = new ScreenServer(scrCfg);
                    srv.Start();
                    Thread.Sleep(200); // listener up

                    ScreenClient cli = new("127.0.0.1", ScreenServer.PortFor(15400), scrCfg.Key);
                    ScreenClient.MonitorInfo[] mons = cli.Handshake(12);
                    if (mons.Length == 0) step11.Add("handshake returned no monitors");
                    int pick = Array.FindIndex(mons, m => m.IsPrimary);
                    if (pick < 0) pick = 0;
                    List<byte[]> frames = new();
                    object frameLock = new();
                    cli.Frame += f => { lock (frameLock) { if (frames.Count < 3) frames.Add(f); } };
                    cli.StartView(pick);
                    for (int i = 0; i < 50; i++) // first frame within ~5 s (20 fps capture)
                    {
                        lock (frameLock) { if (frames.Count > 0) break; }
                        Thread.Sleep(100);
                    }
                    if (frames.Count == 0) step11.Add("no frames received within 5 s");
                    else
                    {
                        using MemoryStream ms = new(frames[0]);
                        using Image img = Image.FromStream(ms);
                        if (img.Width <= 0 || img.Height <= 0) step11.Add("frame is not a decodable image");
                        else if (Math.Abs(img.Width - mons[pick].Width) > 2 || Math.Abs(img.Height - mons[pick].Height) > 2)
                            step11.Add($"frame {img.Width}x{img.Height} != requested monitor {mons[pick].Width}x{mons[pick].Height}");
                    }
                    cli.Dispose();

                    // 11b: click-to-control — viewer input commands must be
                    // injected on the host, and ignored while no monitor is
                    // being viewed (the auth gate is proven above/below).
                    List<string> injected = new();
                    object injLock = new();
                    srv.InputInjected += msg => { lock (injLock) injected.Add(msg); };
                    ScreenClient ctl = new("127.0.0.1", ScreenServer.PortFor(15400), scrCfg.Key);
                    ctl.Handshake(14);
                    ctl.SendMouseMove(32768, 32768);
                    ctl.SendKey(0x41, 0x1E, false, false);
                    Thread.Sleep(300);
                    lock (injLock)
                        if (injected.Count != 0) step11.Add("input accepted with no active view");
                    ctl.StartView(pick);
                    Thread.Sleep(200); // let the view command land before input
                    ctl.SendMouseMove(10000, 20000);
                    ctl.SendKey(0x41, 0x1E, false, false);
                    ctl.SendKey(0x41, 0x1E, true, false);
                    ctl.SendButton(0, true);
                    ctl.SendButton(0, false);
                    ctl.SendWheel(120);
                    ctl.SendReleaseAll();
                    for (int i = 0; i < 30; i++)
                    {
                        lock (injLock) { if (injected.Count >= 6) break; }
                        Thread.Sleep(100);
                    }
                    lock (injLock)
                    {
                        if (injected.Count < 6)
                            step11.Add($"expected >=6 injections, got {injected.Count}: [{string.Join(", ", injected)}]");
                        else
                        {
                            string all = string.Join("|", injected);
                            if (!all.Contains("move")) step11.Add("move injection missing");
                            if (!all.Contains("key 65 down") || !all.Contains("key 65 up")) step11.Add("key down/up pair missing");
                            if (!all.Contains("button 0 down") || !all.Contains("button 0 up")) step11.Add("button pair missing");
                            if (!all.Contains("wheel")) step11.Add("wheel missing");
                            if (!all.Contains("release")) step11.Add("release-all missing");
                        }
                    }
                    // Latency probe: the ping echo must come back (RTT sample).
                    try
                    {
                        ctl.SendPing();
                        for (int i = 0; i < 30 && ctl.LastRttMs < 0; i++) Thread.Sleep(100);
                        if (ctl.LastRttMs < 0) step11.Add("ping echo never came back");
                    }
                    catch (Exception ex) { step11.Add("ping failed: " + ex.Message); }
                    ctl.Dispose(); // disconnect => host must release any held input
                    Thread.Sleep(200);

                    // Wrong key: the encrypted-hello gate must refuse the peer.
                    ScreenClient bad = new("127.0.0.1", ScreenServer.PortFor(15400), "wrong-key-wrong-key-wrong-ke…");
                    try
                    {
                        bad.Handshake(13, 3000);
                        step11.Add("wrong key was ACCEPTED — hello gate is not enforcing");
                    }
                    catch { /* expected: refused */ }
                    bad.Dispose();
                }
                catch (Exception ex) { step11.Add("exception: " + ex.Message); }
                finally { srv?.Dispose(); }
                Console.WriteLine((step11.Count == 0 ? "PASS" : "FAIL") + "  step11: virtual screens (capture -> stream -> decode + wrong-key refusal)");
                foreach (string s in step11) Console.WriteLine("      - " + s);
                failures.AddRange(step11.Select(s => "step11: " + s));
            }

            // 12: file-drop relay — a viewer sends a file over the sideband;
            // the host must reassemble, SHA-256-verify and write it into the
            // (test-overridden) drop directory byte-for-byte, handle name
            // collisions, and never let a hostile name escape the directory.
            {
                List<string> step12 = new();
                string tmp = Path.Combine(Path.GetTempPath(), "openborders-selftest");
                string dropsDir = Path.Combine(tmp, "drops12");
                string srcPath = Path.Combine(tmp, "drop-src-12.bin");
                AppConfig fdCfg = new()
                {
                    MachineId = 15, MachineName = "SELFTEST-FILEDROP", Port = 15401,
                    Key = "selftest-filedrop-key-0987654321", FirstRun = false,
                    SavePathOverride = TestConfigPath("filedrop-host"),
                };
                ScreenServer? srv = null;
                try
                {
                    Directory.CreateDirectory(tmp);
                    if (Directory.Exists(dropsDir)) Directory.Delete(dropsDir, true);
                    Directory.CreateDirectory(dropsDir);

                    // 1 MiB + 12345 bytes: exercises multi-chunk assembly + a short tail chunk.
                    byte[] content = new byte[1024 * 1024 + 12345];
                    new Random(12345).NextBytes(content);
                    File.WriteAllBytes(srcPath, content);

                    srv = new ScreenServer(fdCfg) { FileDropDirectory = dropsDir };
                    srv.Start();
                    Thread.Sleep(200); // listener up

                    ScreenClient cli = new("127.0.0.1", ScreenServer.PortFor(15401), fdCfg.Key);
                    cli.Handshake(16);
                    (bool ok, string detail) = cli.SendFile(srcPath, 0, 30_000);
                    if (!ok) step12.Add($"SendFile failed: {detail}");

                    string dest = Path.Combine(dropsDir, "drop-src-12.bin");
                    if (!File.Exists(dest)) step12.Add("host never wrote the dropped file");
                    else
                    {
                        byte[] got = File.ReadAllBytes(dest);
                        if (got.Length != content.Length) step12.Add($"size {got.Length} != {content.Length}");
                        else if (!got.AsSpan().SequenceEqual(content)) step12.Add("bytes differ after relay");
                    }

                    // Collision: same name again => "name (1).ext"; first copy untouched.
                    (bool ok2, string detail2) = cli.SendFile(srcPath, 0, 30_000);
                    if (!ok2) step12.Add($"second SendFile failed: {detail2}");
                    if (!File.Exists(Path.Combine(dropsDir, "drop-src-12 (1).bin")))
                        step12.Add("collision copy 'drop-src-12 (1).bin' missing");
                    cli.Dispose();

                    // Sanitizer defenses (wire-level names never reach the disk
                    // unsanitized): traversal, backslash traversal, reserved name.
                    if (ScreenServer.SanitizeDropName("../../evil.txt") != "evil.txt")
                        step12.Add("sanitizer failed on forward-slash traversal");
                    if (ScreenServer.SanitizeDropName("..\\..\\windows\\system32\\x.txt") != "x.txt")
                        step12.Add("sanitizer failed on backslash traversal");
                    if (ScreenServer.SanitizeDropName("CON") != "_CON")
                        step12.Add("sanitizer failed on reserved device name");
                }
                catch (Exception ex) { step12.Add("exception: " + ex.Message); }
                finally { srv?.Dispose(); }
                Console.WriteLine((step12.Count == 0 ? "PASS" : "FAIL") + "  step12: file-drop relay (sideband transfer -> sha256 -> disk write + collisions + sanitizer)");
                foreach (string s in step12) Console.WriteLine("      - " + s);
                failures.AddRange(step12.Select(s => "step12: " + s));
            }

            // 13: grid audio ("the cable is the network") — the viewer turns
            // audio ON; the host's WASAPI loopback must stream normalized
            // 16-bit stereo PCM to it. No audio endpoint on this machine =>
            // SKIP loudly (a headless box must not fail the suite).
            {
                bool endpoint = true;
                try { using NAudio.Wave.WasapiLoopbackCapture probe = new(); }
                catch { endpoint = false; }
                if (!endpoint)
                {
                    Console.WriteLine("SKIP  step13: grid audio — no audio endpoint on this machine");
                }
                else
                {
                    List<string> step13 = new();
                    AppConfig adCfg = new()
                    {
                        MachineId = 16, MachineName = "SELFTEST-AUDIO", Port = 15402,
                        Key = "selftest-audio-key-1234567890ab", FirstRun = false,
                        SavePathOverride = TestConfigPath("audio-host"),
                    };
                    ScreenServer? srv = null;
                    try
                    {
                        srv = new ScreenServer(adCfg);
                        srv.Start();
                        Thread.Sleep(200); // listener up

                        // Locally generated tone: guarantees the loopback has
                        // something to capture even on an idle endpoint — and
                        // exercises the whole audio path end to end.
                        WasapiOut? tone = null;
                        try
                        {
                            tone = new WasapiOut(AudioClientShareMode.Shared, true, 100);
                            tone.Init(new ToneProvider());
                            tone.Play();
                        }
                        catch { tone = null; /* best effort — ambient audio may suffice */ }

                        ScreenClient cli = new("127.0.0.1", ScreenServer.PortFor(15402), adCfg.Key);
                        cli.Handshake(16);
                        int hdrs = 0;
                        long audioBytes = 0;
                        object lk = new();
                        cli.AudioFormat += _ => { lock (lk) hdrs++; };
                        cli.AudioData += pcm => { lock (lk) audioBytes += pcm.Length; };
                        cli.SendAudioStart();
                        for (int i = 0; i < 40; i++)
                        {
                            lock (lk) { if (hdrs > 0 && audioBytes > 4000) break; }
                            Thread.Sleep(100);
                        }
                        lock (lk)
                        {
                            if (hdrs == 0) step13.Add("no audio format header within 4 s");
                            else if (audioBytes == 0) step13.Add("header arrived but no PCM chunks");
                            else if (audioBytes < 4000) step13.Add($"only {audioBytes} PCM bytes in 4 s (expected >= ~4000 at 16-bit stereo)");
                        }
                        cli.SendAudioStop();
                        Thread.Sleep(300); // host must stop the capture
                        try { tone?.Stop(); } catch { }
                        try { tone?.Dispose(); } catch { }
                        cli.Dispose();
                    }
                    catch (Exception ex) { step13.Add("exception: " + ex.Message); }
                    finally { srv?.Dispose(); }
                    Console.WriteLine((step13.Count == 0 ? "PASS" : "FAIL") + "  step13: grid audio (loopback -> 16-bit stereo PCM -> viewer)");
                    foreach (string s in step13) Console.WriteLine("      - " + s);
                    failures.AddRange(step13.Select(s => "step13: " + s));
                }
            }

            // 14: remote file browser (pull side) — the viewer lists the
            // host's share root (its drop folder) and fetches a file back:
            // byte-identical after sha256 + disk write; traversal refused.
            {
                List<string> step14 = new();
                string shareDir = Path.Combine(Path.GetTempPath(), "openborders-selftest", "share14");
                string localDir = Path.Combine(Path.GetTempPath(), "openborders-selftest", "pulled14");
                try { Directory.Delete(shareDir, true); } catch { } // clean slate: stale files would collision-suffix and confuse the byte check
                try { Directory.Delete(localDir, true); } catch { }
                try { Directory.CreateDirectory(shareDir); Directory.CreateDirectory(localDir); } catch { }
                byte[] payload = new byte[300_000];
                System.Security.Cryptography.RandomNumberGenerator.Fill(payload);
                File.WriteAllBytes(Path.Combine(shareDir, "report.bin"), payload);
                File.WriteAllText(Path.Combine(shareDir, "note.txt"), "hello grid");
                AppConfig fbCfg = new()
                {
                    MachineId = 17, MachineName = "SELFTEST-FETCH", Port = 15403,
                    Key = "selftest-fetch-key-1234567890ab", FirstRun = false,
                    SavePathOverride = TestConfigPath("fetch-host"),
                };
                ScreenServer? srv = null;
                try
                {
                    srv = new ScreenServer(fbCfg);
                    srv.FileDropDirectory = shareDir; // the share root for this test
                    srv.Start();
                    Thread.Sleep(200);

                    ScreenClient cli = new("127.0.0.1", ScreenServer.PortFor(15403), fbCfg.Key);
                    cli.Handshake(17);

                    // listing: both seeded files visible with correct sizes
                    string json = cli.RequestFileList();
                    using (JsonDocument doc = JsonDocument.Parse(json))
                    {
                        var names = doc.RootElement.EnumerateArray()
                            .Select(e => (n: e.GetProperty("n").GetString(), s: e.GetProperty("s").GetInt64()))
                            .ToList();
                        var rep = names.FirstOrDefault(x => x.n == "report.bin");
                        var note = names.FirstOrDefault(x => x.n == "note.txt");
                        if (rep.n == null) step14.Add("report.bin missing from listing");
                        else if (rep.s != payload.Length) step14.Add($"report.bin size {rep.s} != {payload.Length}");
                        if (note.n == null) step14.Add("note.txt missing from listing");
                    }

                    // fetch: byte-identical roundtrip through sha256 + disk
                    var (ok, detail) = cli.FetchFile("report.bin", localDir);
                    if (!ok) step14.Add("fetch failed: " + detail);
                    else
                    {
                        string saved = Path.Combine(localDir, "report.bin");
                        if (!File.Exists(saved)) step14.Add("fetched file not on disk");
                        else if (!File.ReadAllBytes(saved).AsSpan().SequenceEqual(payload)) step14.Add("fetched bytes differ");
                    }

                    // traversal: the sanitizer strips directories, and anything
                    // that does not resolve inside the share root is refused
                    var (tok, _) = cli.FetchFile("../../Windows/win.ini", localDir);
                    if (tok) step14.Add("traversal fetch was NOT refused");

                    cli.Dispose();
                }
                catch (Exception ex) { step14.Add("exception: " + ex.Message); }
                finally { srv?.Dispose(); }
                Console.WriteLine((step14.Count == 0 ? "PASS" : "FAIL") + "  step14: remote file browser (list share root -> fetch -> sha256 -> disk + traversal refusal)");
                foreach (string s in step14) Console.WriteLine("      - " + s);
                failures.AddRange(step14.Select(s => "step14: " + s));
            }

            // 15: screen perf pass — TileDiffer dirty rects, FrameCombiner
            // compositing, and MonitorCapture's skip/delta/keyframe decisions,
            // all on synthetic frames (deterministic, desktop-independent).
            {
                List<string> step15 = new();
                try
                {
                    // --- TileDiffer: exact at tile granularity, adjacent tiles merge
                    using Bitmap big = new(128, 128, PixelFormat.Format24bppRgb);
                    using (Graphics g = Graphics.FromImage(big)) g.Clear(Color.Black);
                    TileDiffer differ = new();
                    Rectangle[] first = differ.Update(big);
                    if (!(first.Length == 1 && first[0] == new Rectangle(0, 0, 128, 128)))
                        step15.Add($"first update should be one full-frame rect, got [{string.Join(", ", first)}]");
                    if (differ.Update(big).Length != 0) step15.Add("identical frame reported dirty");
                    using (Graphics g = Graphics.FromImage(big)) g.FillRectangle(Brushes.White, 64, 0, 64, 64);
                    Rectangle[] d1 = differ.Update(big);
                    if (!(d1.Length == 1 && d1[0] == new Rectangle(64, 0, 64, 64)))
                        step15.Add($"single-tile delta wrong: [{string.Join(", ", d1)}]");
                    using (Graphics g = Graphics.FromImage(big))
                    {
                        g.FillRectangle(Brushes.White, 0, 64, 64, 64);
                        g.FillRectangle(Brushes.White, 64, 64, 64, 64);
                    }
                    Rectangle[] d2 = differ.Update(big);
                    if (!(d2.Length == 1 && d2[0] == new Rectangle(0, 64, 128, 64)))
                        step15.Add($"adjacent dirty tiles should merge into one rect: [{string.Join(", ", d2)}]");

                    // --- MonitorCapture: static screen -> exactly one keyframe,
                    // then skips; a changed region -> one delta with the right rect.
                    static double RegionMeanAbsDiff(Bitmap a, Bitmap b, Rectangle r)
                    {
                        int bpp = Image.GetPixelFormatSize(a.PixelFormat) / 8;
                        long sum = 0, n = 0;
                        BitmapData da = a.LockBits(r, ImageLockMode.ReadOnly, a.PixelFormat);
                        BitmapData db = b.LockBits(r, ImageLockMode.ReadOnly, b.PixelFormat);
                        try
                        {
                            for (int y = 0; y < r.Height; y++)
                            {
                                IntPtr pa = da.Scan0 + y * da.Stride;
                                IntPtr pb = db.Scan0 + y * db.Stride;
                                for (int x = 0; x < r.Width * bpp; x++)
                                {
                                    sum += Math.Abs(Marshal.ReadByte(pa, x) - Marshal.ReadByte(pb, x));
                                    n++;
                                }
                            }
                            return n == 0 ? 0 : (double)sum / n;
                        }
                        finally { a.UnlockBits(da); b.UnlockBits(db); }
                    }

                    static bool RegionEqual(Bitmap a, Bitmap b, Rectangle r)
                    {
                        int bpp = Image.GetPixelFormatSize(a.PixelFormat) / 8;
                        int rowBytes = r.Width * bpp;
                        BitmapData da = a.LockBits(r, ImageLockMode.ReadOnly, a.PixelFormat);
                        BitmapData db = b.LockBits(r, ImageLockMode.ReadOnly, b.PixelFormat);
                        try
                        {
                            for (int y = 0; y < r.Height; y++)
                            {
                                IntPtr pa = da.Scan0 + y * da.Stride;
                                IntPtr pb = db.Scan0 + y * db.Stride;
                                for (int i = 0; i < rowBytes; i++)
                                    if (Marshal.ReadByte(pa, i) != Marshal.ReadByte(pb, i)) return false;
                            }
                            return true;
                        }
                        finally { a.UnlockBits(da); b.UnlockBits(db); }
                    }

                    int[] phase = { 0 };
                    Bitmap Synth(int p)
                    {
                        Bitmap b = new(128, 128, PixelFormat.Format24bppRgb);
                        using Graphics g = Graphics.FromImage(b);
                        g.Clear(Color.Black);
                        if (p >= 1) g.FillRectangle(Brushes.White, 0, 0, 64, 64);
                        return b;
                    }

                    List<byte[]> payloads = new();
                    object payLock = new();
                    MonitorCapture cap = new(0, new MonitorRect(0, 0, 128, 128, true), () => Synth(phase[0]));
                    cap.AddViewer(1, payload => { lock (payLock) payloads.Add(payload); });
                    Thread.Sleep(450); // ~9 iterations at 20 fps, all static
                    int staticCount;
                    lock (payLock) staticCount = payloads.Count;
                    if (staticCount != 1) step15.Add($"static screen should send exactly 1 keyframe, got {staticCount}");
                    if (cap.FramesSkipped < 1) step15.Add($"static screen should skip frames, skipped={cap.FramesSkipped}");

                    phase[0] = 1;
                    Thread.Sleep(450);
                    byte[]? delta = null;
                    lock (payLock)
                    {
                        if (payloads.Count != 2) step15.Add($"expected keyframe+delta, got {payloads.Count} payloads");
                        else if (payloads[0][0] != 0) step15.Add("first frame is not a keyframe");
                        else if (payloads[1][0] != 1) step15.Add("second frame is not a delta");
                        else delta = payloads[1];
                    }
                    if (delta != null)
                    {
                        int n = delta[1] | (delta[2] << 8);
                        short dx = (short)(delta[3] | (delta[4] << 8));
                        short dy = (short)(delta[5] | (delta[6] << 8));
                        int dw = delta[7] | (delta[8] << 8);
                        int dh = delta[9] | (delta[10] << 8);
                        int jl = BitConverter.ToInt32(delta, 11);
                        if (n != 1) step15.Add($"delta rect count {n} != 1");
                        else if (dx != 0 || dy != 0 || dw != 64 || dh != 64)
                            step15.Add($"delta rect ({dx},{dy},{dw},{dh}) != (0,0,64,64)");
                        else if (jl <= 0 || delta.Length < 15 + jl) step15.Add("delta jpeg length inconsistent");
                        else
                        {
                            // --- FrameCombiner: keyframe + delta composites to the
                            // synthetic phase-1 frame (JPEG-tolerant inside the
                            // changed region; the untouched region must be exact).
                            byte[] kfJpeg = new byte[payloads[0].Length - 1];
                            Buffer.BlockCopy(payloads[0], 1, kfJpeg, 0, kfJpeg.Length);
                            using MemoryStream ms = new(kfJpeg);
                            using Image img = Image.FromStream(ms);
                            // Normalize to 24bpp: a JPEG-decoded Image copies as
                            // GDI+'s native 32bpp, which would shift the byte-wise
                            // comparison against the 24bpp Synth frames.
                            Rectangle all = new(0, 0, img.Width, img.Height);
                            using Bitmap src = new(img); // concrete copy: Clone(rect, format) is a Bitmap method
                            using Bitmap canvas = (Bitmap)src.Clone(all, PixelFormat.Format24bppRgb);
                            using Bitmap keyframe = (Bitmap)src.Clone(all, PixelFormat.Format24bppRgb); // independent copy: proves no bleed
                            FrameCombiner.Apply(canvas, new List<(Rectangle, byte[])>
                            {
                                (new Rectangle(0, 0, 64, 64), delta.AsSpan(15, jl).ToArray()),
                            });
                            using Bitmap expect = Synth(1);
                            double diff = RegionMeanAbsDiff(canvas, expect, new Rectangle(0, 0, 64, 64));
                            if (diff > 16) step15.Add($"composited delta region differs from expected (mean abs {diff:0.#})");
                            if (!RegionEqual(canvas, keyframe, new Rectangle(64, 0, 64, 64)))
                                step15.Add("delta bled outside its rect");
                        }
                    }

                    cap.RemoveViewer(1);
                    Thread.Sleep(150);
                    if (cap.ViewerCount != 0) step15.Add("RemoveViewer left viewers attached");
                    cap.Dispose();
                }
                catch (Exception ex) { step15.Add("exception: " + ex.Message); }
                Console.WriteLine((step15.Count == 0 ? "PASS" : "FAIL") + "  step15: screen perf (tile differ -> skip static, delta rects -> composite exact, no bleed)");
                foreach (string s in step15) Console.WriteLine("      - " + s);
                failures.AddRange(step15.Select(s => "step15: " + s));
            }

            // ---- Step 17: warp zones (pure logic + config round-trip) ----
            List<string> step17 = new();
            try
            {
                // Desktop rect 1920x1080 at origin; Right-side zone = 40..60% band along Y.
                WarpZone z = new() { Side = NeighborSide.Right, Enabled = true, StartPct = 40, EndPct = 60 };
                if (!WarpZoneLogic.InZone(z, NeighborSide.Right, 1919, 540, 0, 0, 1920, 1080))
                    step17.Add("mid-edge point (y=540, ~50%) should be inside the 40-60% band");
                if (WarpZoneLogic.InZone(z, NeighborSide.Right, 1919, 100, 0, 0, 1920, 1080))
                    step17.Add("y=100 (~9%) should be OUTSIDE the band");
                if (WarpZoneLogic.InZone(z, NeighborSide.Right, 1919, 900, 0, 0, 1920, 1080))
                    step17.Add("y=900 (~83%) should be OUTSIDE the band");

                // Left side: same along-axis (Y), different band.
                WarpZone zl = new() { Side = NeighborSide.Left, Enabled = true, StartPct = 0, EndPct = 50 };
                if (!WarpZoneLogic.InZone(zl, NeighborSide.Left, 0, 300, 0, 0, 1920, 1080))
                    step17.Add("left-edge y=300 (~28%) should be inside 0-50%");
                if (WarpZoneLogic.InZone(zl, NeighborSide.Left, 0, 800, 0, 0, 1920, 1080))
                    step17.Add("left-edge y=800 (~74%) should be outside 0-50%");

                // Up/Down bands run along X.
                WarpZone zu = new() { Side = NeighborSide.Up, Enabled = true, StartPct = 40, EndPct = 60 };
                if (!WarpZoneLogic.InZone(zu, NeighborSide.Up, 1000, 0, 0, 0, 1920, 1080))
                    step17.Add("top-edge x=1000 (~52%) should be inside the band");
                if (WarpZoneLogic.InZone(zu, NeighborSide.Up, 200, 0, 0, 0, 1920, 1080))
                    step17.Add("top-edge x=200 (~10%) should be outside the band");

                // Landing ratios: mirror leaves them alone; center and custom override.
                int rx = 512, ry = 12345;
                WarpZoneLogic.ApplyLanding(new WarpZone { DestMode = 0 }, ref rx, ref ry);
                if (rx != 512 || ry != 12345) step17.Add("mirror mode must not touch ratios");
                rx = 512; ry = 12345;
                WarpZoneLogic.ApplyLanding(new WarpZone { DestMode = 1 }, ref rx, ref ry);
                if (rx != 32768 || ry != 32768) step17.Add($"center mode should give 32768/32768, got {rx}/{ry}");
                rx = 0; ry = 0;
                WarpZoneLogic.ApplyLanding(new WarpZone { DestMode = 2, DestXPct = 25, DestYPct = 75 }, ref rx, ref ry);
                if (rx != 16383 || ry != 49151) step17.Add($"custom 25%/75% should give 16383/49151, got {rx}/{ry}");

                // Config round-trip: zones must survive JSON serialization.
                AppConfig rt = new() { MachineId = 20, MachineName = "SELFTEST-WARP", Port = 15409, Key = "selftest-warp-key", FirstRun = false };
                rt.WarpZones.Add(z);
                rt.WarpZones.Add(zl);
                string json = System.Text.Json.JsonSerializer.Serialize(rt);
                AppConfig? back = System.Text.Json.JsonSerializer.Deserialize<AppConfig>(json);
                if (back == null || back.WarpZones.Count != 2
                    || back.WarpZones[0].StartPct != 40 || back.WarpZones[0].EndPct != 60
                    || back.WarpZones[1].Side != NeighborSide.Left)
                    step17.Add("WarpZones did not survive config serialization");
                if (back?.ZoneFor(NeighborSide.Right) == null)
                    step17.Add("ZoneFor(Right) missed the deserialized zone");
            }
            catch (Exception ex) { step17.Add("exception: " + ex.Message); }
            Console.WriteLine((step17.Count == 0 ? "PASS" : "FAIL") + "  step17: warp zones (band gating per side + landing modes + config round-trip)");
            failures.AddRange(step17.Select(s => "step17: " + s));

            // ---- Step 18: SAS/UAC plumbing (no admin needed) ----
            List<string> step18 = new();
            try
            {
                // 1) secure-desktop detection must read false on the normal desktop.
                if (Native.IsOnSecureDesktop()) step18.Add("IsOnSecureDesktop() true on the normal desktop?!");

                // 2) viewer CAD button -> sideband cmd 12 -> server CadRequested.
                AppConfig sasCfg = new() { MachineId = 19, MachineName = "SELFTEST-SAS", Port = 15404, Key = "selftest-sas-key", FirstRun = false };
                ScreenServer? sasSrv = new(sasCfg);
                bool cadFired = false;
                sasSrv.CadRequested += () => cadFired = true;
                try
                {
                    sasSrv.Start();
                    using ScreenClient sasCli = new("127.0.0.1", ScreenServer.PortFor(15404), sasCfg.Key);
                    sasCli.Handshake(19);
                    sasCli.SendCad();
                    if (!PumpUntil(() => cadFired, 3_000)) step18.Add("cmd 12 never reached the server's CadRequested");
                }
                finally { sasSrv.Dispose(); }

                // 3) helper-service listener: graceful when not installed (ERR…),
                //    works when it is (OK). Never throws either way.
                (bool installed, bool running, string detail) = SasClient.QueryState();
                string ping = SasClient.SendCommand("PING", 1200);
                if (running)
                {
                    if (ping != "OK") step18.Add($"service running but PING reply was '{ping}'");
                }
                else if (!ping.StartsWith("ERR"))
                {
                    step18.Add($"service not running ({detail}) but PING returned '{ping}'");
                }
                Console.WriteLine($"DIAG step18: helper {detail}; PING -> {ping}");
            }
            catch (Exception ex) { step18.Add("exception: " + ex.Message); }
            Console.WriteLine((step18.Count == 0 ? "PASS" : "FAIL") + "  step18: SAS/UAC plumbing (desktop probe + cmd 12 CAD + helper listener graceful)");
            failures.AddRange(step18.Select(s => "step18: " + s));

            sa.Start(installInputHooks: false);
            sb.Start(installInputHooks: false);
            // Both sessions share one real system clipboard, so the poll loop
            // would clobber synthetic pushes with real-clipboard reads —
            // disable polling; SelfTestPush drives the announce path instead.
            sa.SetClipboardPolling(false);
            sb.SetClipboardPolling(false);

            // ---- Step 1: links come up ----
            bool step1Ok = PumpUntil(() => sa.IsNeighborConnected(2) && sb.IsNeighborConnected(1), 15_000);
            if (!step1Ok)
            {
                Console.WriteLine($"DIAG step1: A.conn(2)={sa.IsNeighborConnected(2)} B.conn(1)={sb.IsNeighborConnected(1)}");
                Console.WriteLine($"DIAG step1: A='{sa.GetStatusString()}' B='{sb.GetStatusString()}'");
                failures.Add("step1: links never came up");
            }

            if (step1Ok)
            {
                Console.WriteLine("PASS  step1: mesh links up (handshake + key proof)");

                // ---- Step 2: edge handoff A -> B ----
                // Verify B's landing via B's injection event (normX near 0 =
                // left edge). The shared cursor POSITION can't be used here:
                // both sessions share this one screen, and A's cursor-park
                // (center of desktop) happens right after B's landing.
                int landedNormX = -1;
                void WatchLanding(MouseEvents ev, int a, int b)
                {
                    if (ev == (MouseEvents.Move | MouseEvents.Absolute)) landedNormX = a;
                }
                sb.InjectedMouse += WatchLanding;
                bool triggered = sa.SelfTestTriggerHandoff(NeighborSide.Right);
                bool handoffDone = PumpUntil(() => sa.ControlledBy == 2 && sb.ControlledBy == 0 && landedNormX >= 0, 5_000);
                sb.InjectedMouse -= WatchLanding;
                if (!triggered || !handoffDone)
                {
                    failures.Add($"step2: handoff failed (triggered={triggered}, A.controlledBy={sa.ControlledBy}, landedNormX={landedNormX})");
                }
                else if (landedNormX > 2000)
                {
                    failures.Add($"step2: B landed at normX={landedNormX}, expected near left edge (<2000)");
                }
                else
                {
                    Console.WriteLine($"PASS  step2: handoff complete; B landed cursor at normalized x={landedNormX} (left edge)");
                    if (!sa.IsCursorParked) failures.Add("step2: A did not park its cursor after handoff");
                    // NOTE (v2.6.22): real-hide enforcement is verified in step35.
                    // This shared-screen test CANNOT assert cursor visibility here:
                    // A hides and B shows the SAME ShowCursor counter, so a raw
                    // counter probe is ambiguous. The flag check is the integration
                    // assertion; step35 isolates the mechanism deterministically.
                    else Console.WriteLine("PASS  step2b: A parked its cursor after handoff (hide enforcement: step35)");
                }

                // ---- Step 3: mouse forwarding (synthetic relative moves) ----
                if (failures.Count == 0)
                {
                    // Note: SendInput relative moves pass through the system's
                    // pointer-acceleration settings, so the exact pixel parity
                    // is machine-config dependent. We assert direction + that
                    // the events arrived, not an exact distance.
                    Native.GetCursorPos(out Native.POINT before);
                    int injected = 0;
                    void CountInjected(MouseEvents ev, int a, int b) { if ((ev & MouseEvents.Move) != 0) injected++; }
                    sb.InjectedMouse += CountInjected;
                    for (int i = 0; i < 5; i++)
                    {
                        sa.SelfTestSyntheticMove(30, 0);
                        Pump(60);
                    }
                    sb.InjectedMouse -= CountInjected;
                    PumpUntil(() => injected >= 5, 2_000);
                    Pump(200); // let injections land
                    Native.GetCursorPos(out Native.POINT after);
                    int movedX = after.x - before.x;
                    bool moveOk = injected >= 5 && movedX > 0;
                    Console.WriteLine($"{(moveOk ? "PASS" : "FAIL")}  step3: forwarded 5x(+30,0); B injected {injected} moves; cursor moved {movedX}px right (acceleration-dependent, must be > 0)");
                    if (!moveOk) failures.Add($"step3: mouse forwarding (injected={injected}, moved={movedX})");
                }

                // ---- Step 4: keyboard forwarding ----
                if (failures.Count == 0)
                {
                    int keyVk = 0;
                    void CountKey(MouseEvents ev, int a, int b) { if (ev == MouseEvents.None && b == 0x41) keyVk = b; }
                    sb.InjectedMouse += CountKey;
                    sa.OnKeyEventForward(0x41, Native.MapVirtualKey(0x41, Native.MAPVK_VK_TO_VSC), 0);
                    Pump(80);
                    sa.OnKeyEventForward(0x41, Native.MapVirtualKey(0x41, Native.MAPVK_VK_TO_VSC), 1);
                    PumpUntil(() => keyVk == 0x41, 2_000);
                    sb.InjectedMouse -= CountKey;
                    Console.WriteLine($"{(keyVk == 0x41 ? "PASS" : "FAIL")}  step4: key 'A' (VK 0x41) forwarded and injected by B");
                    if (keyVk != 0x41) failures.Add("step4: keyboard forwarding");
                }

                // ---- Step 5: clipboard sync ----
                if (failures.Count == 0)
                {
                    string marker = "OpenBorders-E2E-" + Guid.NewGuid().ToString("N")[..12];
                    // Push via the session hook (not Clipboard.SetText): both
                    // self-test sessions share this machine's single system
                    // clipboard, so a real SetText would make B "already have"
                    // the content without any network transfer, proving nothing.
                    sa.SelfTestClipboardPush(marker);
                    if (failures.Count == 0)
                    {
                        bool applied = PumpUntil(() => sb.ClipboardAppliedHash != 0 &&
                            sb.ClipboardAppliedHash == ClipboardHash(marker), 6_000);
                        string? got = null;
                        try { got = System.Windows.Forms.Clipboard.ContainsText() ? System.Windows.Forms.Clipboard.GetText() : null; } catch { }
                        bool textOk = got == marker;
                        Console.WriteLine($"{(applied && textOk ? "PASS" : "FAIL")}  step5: clipboard synced A->B (applied={applied}, text matches={textOk})");
                        if (!applied) failures.Add("step5: B never applied the announced clipboard");
                        if (!textOk) failures.Add("step5: clipboard text mismatch");
                    }
                }

                // ---- Step 6: take-back ----
                if (failures.Count == 0)
                {
                    bool took = sa.SelfTestTakeBack();
                    bool ok = took && PumpUntil(() => sa.ControlledBy == 0 && !sa.IsCursorParked, 2_000);
                    Console.WriteLine($"{(ok ? "PASS" : "FAIL")}  step6: A took focus back (controlledBy={sa.ControlledBy}, parked={sa.IsCursorParked})");
                    if (!ok) failures.Add("step6: take-back");
                }

                // ---- Step 7: ALL mode — input flows BOTH ways ----
                // MWB semantics: in ALL mode everyone's input is broadcast to
                // everyone and stays natively local. The old host-only gating
                // locked ALL-mode peers out completely; this step is the
                // regression cover (A→B and B→A must both inject).
                if (failures.Count == 0)
                {
                    sa.ToggleAllModeFromUi();
                    bool bothIn = PumpUntil(() => sa.IsAllMode && sb.IsAllMode && sa.AllHostId == 1 && sb.AllHostId == 1, 3_000);

                    int toB = 0;
                    void CountToB(MouseEvents ev, int a, int b) { if ((ev & MouseEvents.Move) != 0) toB++; }
                    sb.InjectedMouse += CountToB;
                    for (int i = 0; i < 3; i++) { sa.SelfTestSyntheticMove(20, 0); Pump(60); }
                    sb.InjectedMouse -= CountToB;
                    PumpUntil(() => toB >= 3, 2_000);

                    int toA = 0;
                    void CountToA(MouseEvents ev, int a, int b) { if ((ev & MouseEvents.Move) != 0) toA++; }
                    sa.InjectedMouse += CountToA;
                    for (int i = 0; i < 3; i++) { sb.SelfTestSyntheticMove(0, 20); Pump(60); }
                    sa.InjectedMouse -= CountToA;
                    PumpUntil(() => toA >= 3, 2_000);

                    sa.ToggleAllModeFromUi(); // off
                    bool bothOut = PumpUntil(() => !sa.IsAllMode && !sb.IsAllMode, 3_000);

                    bool allOk = bothIn && toB >= 3 && toA >= 3 && bothOut;
                    Console.WriteLine($"{(allOk ? "PASS" : "FAIL")}  step7: ALL mode broadcast both ways (A->B {toB}/3, B->A {toA}/3, joined={bothIn}, exited={bothOut})");
                    if (!allOk) failures.Add($"step7: ALL mode (joined={bothIn}, toB={toB}, toA={toA}, exited={bothOut})");
                }

                // ---- Step 16: focus lock — pin input grid-wide, block handoffs ----
                if (failures.Count == 0)
                {
                    // Cycle twice from B: first press locks to self (B=2), second
                    // moves the lock to A (=1). After that A owns input, B is
                    // driven by A, and NO handoff or directed focus request may
                    // change that until unlock.
                    sb.CycleFocusLockFromUi();
                    bool selfLocked = PumpUntil(() => sa.FocusLockedTo == 2 && sb.FocusLockedTo == 2, 3_000);
                    sb.CycleFocusLockFromUi();
                    bool routed = PumpUntil(() => sa.FocusLockedTo == 1 && sb.FocusLockedTo == 1
                        && sa.ControlledBy == 0 && sb.ControlledBy == 1, 6_000);

                    // Blocked while locked: edge handoffs + directed requests.
                    bool blockedA = !sa.SelfTestTriggerHandoff(NeighborSide.Right);
                    bool blockedB = !sb.SelfTestTriggerHandoff(NeighborSide.Left);
                    sa.RequestFocusTo(2);
                    Pump(500);
                    bool stateHeld = sa.ControlledBy == 0 && sb.ControlledBy == 1;

                    // Unlock re-arms: directed focus requests work again.
                    sa.ToggleFocusLockFromUi();
                    bool unlocked = PumpUntil(() => sa.FocusLockedTo == 0 && sb.FocusLockedTo == 0, 3_000);
                    sa.RequestFocusTo(2);
                    bool reArmed = PumpUntil(() => sa.ControlledBy == 2 && sb.ControlledBy == 0, 5_000);

                    bool lockOk = selfLocked && routed && blockedA && blockedB && stateHeld && unlocked && reArmed;
                    Console.WriteLine($"DIAG step16: selfLocked={selfLocked} routed={routed} blockedA={blockedA} blockedB={blockedB} held={stateHeld} unlocked={unlocked} reArmed={reArmed}");
                    Console.WriteLine((lockOk ? "PASS" : "FAIL") + "  step16: focus lock (cycle->pin input, handoffs+requests blocked, unlock re-arms)");
                    if (!lockOk)
                        failures.Add($"step16: focus lock (selfLocked={selfLocked}, routed={routed}, blockedA={blockedA}, blockedB={blockedB}, held={stateHeld}, unlocked={unlocked}, reArmed={reArmed})");
                }
            }
            else
            {
                Console.WriteLine("FAIL  step1: links never came up — cannot continue");
            }

            // ---- step19: grid-audio endpoint selection (virtual-cable ready) ----
            {
                List<string> step19 = new();
                List<AudioEndpoints.EndpointInfo> eps = new();
                try { eps = AudioEndpoints.ListRender(); }
                catch (Exception ex) { step19.Add("enumeration threw: " + ex.Message); }

                if (step19.Count == 0 && eps.Count == 0)
                {
                    Console.WriteLine("SKIP  step19: audio endpoint wiring — no render endpoints on this machine");
                }
                else
                {
                    if (eps.Count > 0)
                    {
                        string firstId = eps[0].Id;
                        // ids round-trip through the persisted config JSON
                        AppConfig a19 = new()
                        {
                            MachineId = 19, MachineName = "SELFTEST-AUDIOEP", Key = "",
                            FirstRun = false, SavePathOverride = TestConfigPath("audio-endpoints"),
                        };
                        a19.AudioCaptureEndpointId = firstId;
                        a19.AudioPlaybackEndpointId = firstId;
                        a19.Save();
                        AppConfig? back = JsonSerializer.Deserialize<AppConfig>(
                            File.ReadAllText(a19.SavePathOverride!));
                        if (back == null) step19.Add("config did not deserialize");
                        else
                        {
                            if (back.AudioCaptureEndpointId != firstId) step19.Add("capture id did not round-trip");
                            if (back.AudioPlaybackEndpointId != firstId) step19.Add("playback id did not round-trip");
                        }
                        // saved id resolves to a live device; empty id means "follow the default"
                        using (MMDevice? dev = AudioEndpoints.FindRender(firstId))
                            if (dev == null) step19.Add("saved id did not resolve to a live endpoint");
                        if (AudioEndpoints.FindRender("") != null) step19.Add("empty id must not resolve (default fallback)");
                        if (!AudioEndpoints.LooksVirtual("Speakers (OpenBorders Cable)")) step19.Add("LooksVirtual missed cable naming");
                    }
                    Console.WriteLine((step19.Count == 0 ? "PASS" : "FAIL")
                        + $"  step19: audio endpoint wiring ({eps.Count} render endpoints; ids round-trip + resolve)");
                    if (step19.Count > 0)
                        failures.Add("step19: audio endpoint wiring (" + string.Join("; ", step19) + ")");
                }
            }

            // ---- step20: frame-export (M5) OBEX parse + BGRA->24bpp conversion ----
            {
                List<string> step20 = new();
                try
                {
                    const int w = 4, h = 2;
                    // Both accepted formats must land on identical 24bpp pixels:
                    // B8G8R8A8 maps straight through, R8G8B8A8 swaps channels.
                    foreach (uint fmt in new uint[] { 87u, 28u })
                    {
                        byte[] section = FrameExportReader.BuildSyntheticFrame(w, h, fmt, seed: 7);
                        FrameExportReader.ParseResult p = FrameExportReader.ParseObex(section);
                        if (!p.Ok) { step20.Add($"format {fmt} did not parse"); continue; }
                        if (p.Width != w || p.Height != h || p.Stride != (uint)(w * 4) || p.PayloadSize != (uint)(w * h * 4))
                            step20.Add($"format {fmt} header fields wrong ({p.Width}x{p.Height} stride {p.Stride} payload {p.PayloadSize})");
                        using Bitmap bmp = FrameExportReader.ToBitmap24(section, p);
                        if (bmp.Width != w || bmp.Height != h) { step20.Add("bitmap dims wrong"); continue; }
                        BitmapData d = bmp.LockBits(new Rectangle(0, 0, w, h), ImageLockMode.ReadOnly, PixelFormat.Format24bppRgb);
                        byte b0 = Marshal.ReadByte(d.Scan0, 0);
                        byte g0 = Marshal.ReadByte(d.Scan0, 1);
                        byte r0 = Marshal.ReadByte(d.Scan0, 2);
                        bmp.UnlockBits(d);
                        byte eb = 7, eg = 14, er = 21; // pixel (0,0) with seed 7: B=7, G=14, R=21
                        if (b0 != eb || g0 != eg || r0 != er)
                            step20.Add($"format {fmt} pixel (0,0) = {b0},{g0},{r0} want {eb},{eg},{er}");
                    }
                    if (FrameExportReader.ParseObex(new byte[FrameExportReader.HeaderSize]).Ok)
                        step20.Add("zeroed header must not parse");
                    byte[] full = FrameExportReader.BuildSyntheticFrame(w, h, 87u, 7);
                    if (FrameExportReader.ParseObex(full[..40]).Ok)
                        step20.Add("short buffer must not parse");
                }
                catch (Exception ex) { step20.Add("threw: " + ex.Message); }
                Console.WriteLine((step20.Count == 0 ? "PASS" : "FAIL")
                    + "  step20: frame-export OBEX parse + channel conversion (both formats)");
                if (step20.Count > 0)
                    failures.Add("step20: frame-export reader (" + string.Join("; ", step20) + ")");
            }

            // ---- step21: frame-export E2E — a fake producer (real Win32
            // section + event, animated OBEX frames) through FrameExportReader
            // -> ScreenServer -> viewer stream. Proves the whole M5 path with
            // no driver installed; SKIPs when a real driver owns instance 0.
            {
                List<string> step21 = new();
                bool skipped = false;
                FakeExportProducer? producer = null;
                ScreenServer? srv = null;
                try
                {
                    const int vw = 640, vh = 360;
                    producer = FakeExportProducer.TryCreate(0, vw, vh);
                    if (producer == null) skipped = true;
                    else
                    {
                        // Session-local names for the test (non-elevated processes
                        // cannot create Global\ sections); restored in finally.
                        FrameExportReader.SectionPrefix = FakeExportProducer.TestSecPrefix;
                        FrameExportReader.EventPrefix = FakeExportProducer.TestEventPrefix;
                        AppConfig feCfg = new()
                        {
                            MachineId = 21, MachineName = "SELFTEST-FEEXPORT", Port = 15407,
                            Key = Guid.NewGuid().ToString("N"), FirstRun = false,
                            VirtualMonitorsEnabled = true,
                            SavePathOverride = TestConfigPath("frame-export"),
                        };
                        srv = new ScreenServer(feCfg);
                        srv.Start();
                        producer.Start();
                        Thread.Sleep(300); // producer publishes frame 0 immediately

                        ScreenClient cli = new("127.0.0.1", ScreenServer.PortFor(15407), feCfg.Key);
                        ScreenClient.MonitorInfo[] mons = cli.Handshake(18);
                        int phys = MonitorTopology.GetLocalMonitors().Count;
                        if (mons.Length != phys + 1)
                            step21.Add($"expected {phys + 1} monitors ({phys} physical + 1 virtual), got {mons.Length}");
                        else if (mons[^1].Width != vw || mons[^1].Height != vh)
                            step21.Add($"virtual monitor reports {mons[^1].Width}x{mons[^1].Height}, want {vw}x{vh}");
                        else
                        {
                            cli.StartView(mons.Length - 1);
                            List<byte[]> frames = new();
                            object fl = new();
                            cli.Frame += f => { lock (fl) { if (frames.Count < 4) frames.Add(f); } };
                            for (int i = 0; i < 60 && frames.Count < 2; i++) Thread.Sleep(100);
                            if (frames.Count < 2) step21.Add("fewer than 2 frames from the virtual monitor within 6 s");
                            else
                            {
                                using MemoryStream msA = new(frames[0]);
                                using Bitmap ba = (Bitmap)Image.FromStream(msA);
                                using MemoryStream msB = new(frames[frames.Count - 1]);
                                using Bitmap bb = (Bitmap)Image.FromStream(msB);
                                if (Math.Abs(ba.Width - vw) > 2 || Math.Abs(ba.Height - vh) > 2)
                                    step21.Add($"streamed frame {ba.Width}x{ba.Height} != {vw}x{vh}");
                                else
                                {
                                    // Producer animates (sweep bar + scrolling gradient):
                                    // sampled pixels must differ between first and last frame.
                                    bool differs = false;
                                    for (int yy = 16; yy < Math.Min(ba.Height, bb.Height) && !differs; yy += 23)
                                        for (int xx = 16; xx < Math.Min(ba.Width, bb.Width); xx += 29)
                                        {
                                            Color ca = ba.GetPixel(xx, yy), cb = bb.GetPixel(xx, yy);
                                            if (Math.Abs(ca.R - cb.R) + Math.Abs(ca.G - cb.G) + Math.Abs(ca.B - cb.B) > 16)
                                            { differs = true; break; }
                                        }
                                    if (!differs) step21.Add("virtual monitor frames look static — producer motion not visible");
                                }
                            }

                            // View-only guard: input aimed at the virtual monitor must be dropped.
                            List<string> inj = new();
                            object il = new();
                            srv.InputInjected += m => { lock (il) { inj.Add(m); } };
                            ScreenClient ctl = new("127.0.0.1", ScreenServer.PortFor(15407), feCfg.Key);
                            ctl.Handshake(19);
                            ctl.StartView(mons.Length - 1);
                            Thread.Sleep(200); // let the view command land before input
                            ctl.SendMouseMove(10000, 10000);
                            ctl.SendKey(0x42, 0x20, false, false);
                            Thread.Sleep(300);
                            lock (il) if (inj.Count != 0) step21.Add($"input reached a virtual monitor ({inj.Count} injections)");
                            ctl.Dispose();
                        }
                        cli.Dispose();
                    }
                }
                catch (Exception ex) { step21.Add("exception: " + ex.Message); }
                finally
                {
                    FrameExportReader.SectionPrefix = @"Global\OpenBorders.FrameExport.";
                    FrameExportReader.EventPrefix = @"Global\OpenBorders.FrameExport.Ready.";
                    srv?.Dispose();
                    producer?.Dispose();
                }
                if (skipped)
                    Console.WriteLine("SKIP  step21: frame-export E2E (test section unavailable, err=" + FakeExportProducer.LastError + ")");
                else
                {
                    Console.WriteLine((step21.Count == 0 ? "PASS" : "FAIL")
                        + "  step21: frame-export E2E (fake producer -> reader -> screen server -> viewer + view-only guard)");
                    foreach (string s in step21) Console.WriteLine("      - " + s);
                    failures.AddRange(step21.Select(s => "step21: " + s));
                }
            }

            // ---- step22: agent-mode endpoint — the in-process AgentServer
            // answers the JSON-lines protocol over loopback TCP: auth
            // (reject + accept), ping, list_monitors, capture (real PNG,
            // downscaled), shell echo, unknown-method rejection, and the
            // audit log (populated, and NEVER containing the raw token).
            // Input methods (click/type/key) are deliberately not fired here
            // — injection is covered by step11 and verified live via obctl.
            {
                List<string> step22 = new();
                string testToken = Guid.NewGuid().ToString("N") + Guid.NewGuid().ToString("N");
                string auditPath = System.IO.Path.Combine(
                    System.IO.Path.GetTempPath(), "ob-agent-audit-" + Guid.NewGuid().ToString("N") + ".log");
                AppConfig agentCfg = new()
                {
                    MachineId = 22,
                    MachineName = "SELFTEST-AGENT",
                    Port = 15499,
                    Key = Guid.NewGuid().ToString("N"),
                    AgentModeEnabled = true,
                    AgentPort = 0, // ephemeral; real port read back from ListenPort
                    AgentToken = testToken,
                };
                AgentServer? agent = null;
                try
                {
                    agent = new AgentServer(agentCfg) { AuditPathOverride = auditPath };
                    agent.Start();
                    int port = agent.ListenPort;
                    if (port <= 0) step22.Add("server did not pick a listen port");
                    else
                    {
                        // 1. wrong token -> auth failed (and the peer may hang
                        // up immediately; the helper tolerates that).
                        (string a1, _) = AgentAuthedCall(port, testToken + "x",
                            "{\"id\":1,\"method\":\"ping\",\"args\":{}}");
                        if (!a1.Contains("\"ok\":false") || !a1.Contains("auth failed"))
                            step22.Add("wrong token was not rejected: " + a1);

                        // 2. auth accept carries machine info.
                        (string a2, string r2) = AgentAuthedCall(port, testToken,
                            "{\"id\":2,\"method\":\"ping\",\"args\":{}}");
                        if (!a2.Contains("\"ok\":true")) step22.Add("auth failed with correct token: " + a2);
                        else if (!a2.Contains("SELFTEST-AGENT")) step22.Add("auth response lacks machine name: " + a2);

                        // 3. ping result.
                        if (!r2.Contains("\"ok\":true") || !r2.Contains("ob-agent/1"))
                            step22.Add("ping result wrong: " + r2);

                        // 4. list_monitors.
                        (_, string r4) = AgentAuthedCall(port, testToken,
                            "{\"id\":4,\"method\":\"list_monitors\",\"args\":{}}");
                        if (!r4.Contains("\"ok\":true") || !r4.Contains("\"width\""))
                            step22.Add("list_monitors wrong: " + r4);

                        // 5. capture -> real PNG, downscaled to <= 160 px.
                        (_, string r5) = AgentAuthedCall(port, testToken,
                            "{\"id\":5,\"method\":\"capture\",\"args\":{\"monitor\":0,\"max_width\":160}}");
                        try
                        {
                            System.Text.Json.Nodes.JsonNode? n5 = System.Text.Json.Nodes.JsonNode.Parse(r5);
                            string? b64 = n5?["result"]?["png_b64"]?.GetValue<string>();
                            int? w5 = n5?["result"]?["width"]?.GetValue<int>();
                            if (b64 == null)
                                step22.Add("capture returned no png_b64: " + r5.Substring(0, Math.Min(160, r5.Length)));
                            else
                            {
                                byte[] png = Convert.FromBase64String(b64);
                                if (png.Length < 8 || png[0] != 0x89 || png[1] != 'P' || png[2] != 'N' || png[3] != 'G')
                                    step22.Add("capture payload is not a PNG");
                                else if (w5 is null || w5 <= 0 || w5 > 160)
                                    step22.Add($"capture width {w5} not within 1..160");
                            }
                        }
                        catch (Exception ex) { step22.Add("capture parse failed: " + ex.Message); }

                        // 6. shell echo.
                        (_, string r6) = AgentAuthedCall(port, testToken,
                            "{\"id\":6,\"method\":\"shell\",\"args\":{\"command\":\"echo obagent22\",\"timeout_ms\":10000}}");
                        if (!r6.Contains("\"exit_code\":0") || !r6.Contains("obagent22"))
                            step22.Add("shell echo wrong: " + r6.Substring(0, Math.Min(200, r6.Length)));

                        // 7. unknown method rejected.
                        (_, string r7) = AgentAuthedCall(port, testToken,
                            "{\"id\":7,\"method\":\"nope\",\"args\":{}}");
                        if (!r7.Contains("\"ok\":false") || !r7.Contains("unknown method"))
                            step22.Add("unknown method not rejected: " + r7);

                        // 8. audit log: exists, populated, token NEVER in it.
                        if (!System.IO.File.Exists(auditPath)) step22.Add("audit log was not created");
                        else
                        {
                            string audit = System.IO.File.ReadAllText(auditPath);
                            if (!audit.Contains("ping") || !audit.Contains("shell") || !audit.Contains("auth"))
                                step22.Add("audit log missing expected entries");
                            if (audit.Contains(testToken)) step22.Add("audit log LEAKED the raw agent token");
                        }
                    }
                }
                catch (Exception ex) { step22.Add("exception: " + ex.Message); }
                finally
                {
                    agent?.Dispose();
                    try { if (System.IO.File.Exists(auditPath)) System.IO.File.Delete(auditPath); } catch { }
                }
                Console.WriteLine((step22.Count == 0 ? "PASS" : "FAIL")
                    + "  step22: agent-mode endpoint (auth, ping, monitors, capture PNG, shell, audit log)");
                foreach (string s in step22) Console.WriteLine("      - " + s);
                failures.AddRange(step22.Select(s => "step22: " + s));
            }
            // ---- step23: freefall-inspired agent extensions — dry-run gate
            // (the freefall DEFAULT mode: input methods are planned + logged,
            // never injected), list_windows (sees a real Form), wait, drag +
            // mouse holds (live), clipboard round-trip, capture region, and
            // the audit DRY marker (token still never logged).
            {
                List<string> step23 = new();
                string testToken = Guid.NewGuid().ToString("N") + Guid.NewGuid().ToString("N");
                string auditPath = System.IO.Path.Combine(
                    System.IO.Path.GetTempPath(), "ob-agent-audit23-" + Guid.NewGuid().ToString("N") + ".log");
                AppConfig agentCfg = new()
                {
                    MachineId = 23,
                    MachineName = "SELFTEST-AGENT23",
                    Port = 15498,
                    Key = Guid.NewGuid().ToString("N"),
                    AgentModeEnabled = true,
                    AgentPort = 0, // ephemeral; real port read back from ListenPort
                    AgentToken = testToken,
                    AgentDryRun = true, // freefall-style default
                };
                AgentServer? agent = null;
                try
                {
                    agent = new AgentServer(agentCfg) { AuditPathOverride = auditPath };
                    agent.Start();
                    int port = agent.ListenPort;
                    if (port <= 0) step23.Add("server did not pick a listen port");
                    else
                    {
                        // 1. dry-run gate: click is NOT injected; the response says so.
                        (_, string r1) = AgentAuthedCall(port, testToken,
                            "{\"id\":1,\"method\":\"click\",\"args\":{\"x\":5,\"y\":5}}");
                        if (!r1.Contains("\"dry_run\":true"))
                            step23.Add("dry-run click was not gated: " + r1.Substring(0, Math.Min(160, r1.Length)));

                        // 2. wait works even in dry mode.
                        (_, string r2) = AgentAuthedCall(port, testToken,
                            "{\"id\":2,\"method\":\"wait\",\"args\":{\"ms\":50}}");
                        if (!r2.Contains("\"slept_ms\":50"))
                            step23.Add("wait wrong: " + r2.Substring(0, Math.Min(160, r2.Length)));

                        // 3. list_windows sees a real Form title (with hwnd
                        // fields). The form lives on a dedicated STA thread
                        // that runs its own message pump: the self-test's
                        // main thread is blocked on AgentAuthedCall's socket
                        // read while the call is in flight, and a window
                        // whose owner thread does not pump cannot answer
                        // WM_GETTEXT - the enumerator would (correctly)
                        // treat it as hung and skip it.
                        System.Windows.Forms.Form f23 = new() { Text = "OBSELFTEST23-WINDOW", TopMost = true };
                        System.Threading.Thread formThread = new(() =>
                        {
                            try { System.Windows.Forms.Application.Run(f23); }
                            catch { }
                        });
                        formThread.SetApartmentState(System.Threading.ApartmentState.STA);
                        formThread.IsBackground = true;
                        try
                        {
                            formThread.Start();
                            for (int i = 0; i < 60 && !f23.IsHandleCreated; i++)
                                System.Threading.Thread.Sleep(50);
                            (_, string r3) = AgentAuthedCall(port, testToken,
                                "{\"id\":3,\"method\":\"list_windows\",\"args\":{}}");
                            if (!r3.Contains("\"ok\":true") || !r3.Contains("OBSELFTEST23-WINDOW"))
                                step23.Add("list_windows missing test window: " + r3.Substring(0, Math.Min(200, r3.Length)));
                            else if (!r3.Contains("\"hwnd\""))
                                step23.Add("list_windows entries lack hwnd");
                        }
                        finally
                        {
                            try
                            {
                                if (f23.IsHandleCreated && f23.InvokeRequired)
                                    f23.Invoke((Action)(() => f23.Close()));
                                else f23.Close();
                                formThread.Join(2000);
                            }
                            catch { }
                        }

                        // 4. flip the SAME config instance to live — the server
                        // reads AgentDryRun per call, no restart needed.
                        agentCfg.AgentDryRun = false;
                        (_, string r4) = AgentAuthedCall(port, testToken,
                            "{\"id\":4,\"method\":\"move\",\"args\":{\"x\":10,\"y\":10}}");
                        if (!r4.Contains("\"moved_to\"") || r4.Contains("dry_run"))
                            step23.Add("live move not executed: " + r4.Substring(0, Math.Min(160, r4.Length)));

                        // 5. drag (live): small 40x20 px drag in 5 steps.
                        (_, string r5) = AgentAuthedCall(port, testToken,
                            "{\"id\":5,\"method\":\"drag\",\"args\":{\"x1\":20,\"y1\":20,\"x2\":60,\"y2\":40,\"steps\":5}}");
                        if (!r5.Contains("\"ok\":true") || !r5.Contains("\"steps\":5"))
                            step23.Add("drag wrong: " + r5.Substring(0, Math.Min(160, r5.Length)));

                        // 6. mouse_down + mouse_up (live hold pair).
                        (_, string r6) = AgentAuthedCall(port, testToken,
                            "{\"id\":6,\"method\":\"mouse_down\",\"args\":{\"button\":\"left\"}}");
                        (_, string r6b) = AgentAuthedCall(port, testToken,
                            "{\"id\":7,\"method\":\"mouse_up\",\"args\":{\"button\":\"left\"}}");
                        if (!r6.Contains("\"sent\":true") || !r6b.Contains("\"sent\":true"))
                            step23.Add("mouse hold wrong: " + r6 + " / " + r6b);

                        // 8. clipboard round-trip (set then get; restore prev).
                        string prevClip = "";
                        try { prevClip = System.Windows.Forms.Clipboard.GetText(); } catch { }
                        (_, string r8) = AgentAuthedCall(port, testToken,
                            "{\"id\":8,\"method\":\"clipboard_set\",\"args\":{\"text\":\"obclip23\"}}");
                        (_, string r8b) = AgentAuthedCall(port, testToken,
                            "{\"id\":9,\"method\":\"clipboard_get\",\"args\":{}}");
                        if (!r8.Contains("\"set\":true") || !r8b.Contains("obclip23"))
                            step23.Add("clipboard round-trip wrong: " + r8 + " / " + r8b);
                        try { if (prevClip.Length > 0) System.Windows.Forms.Clipboard.SetText(prevClip); } catch { }

                        // 10. capture with a 16x16 region.
                        (_, string r10) = AgentAuthedCall(port, testToken,
                            "{\"id\":10,\"method\":\"capture\",\"args\":{\"monitor\":0,\"x\":0,\"y\":0,\"width\":16,\"height\":16}}");
                        if (!r10.Contains("\"width\":16") || !r10.Contains("\"height\":16"))
                            step23.Add("capture region wrong: " + r10.Substring(0, Math.Min(200, r10.Length)));

                        // 11. audit log: DRY marker + new-method entries; token NEVER in it.
                        if (!System.IO.File.Exists(auditPath)) step23.Add("audit log was not created");
                        else
                        {
                            string audit = System.IO.File.ReadAllText(auditPath);
                            if (!audit.Contains("[dry]")) step23.Add("audit log missing DRY marker");
                            if (!audit.Contains("list_windows") || !audit.Contains("drag"))
                                step23.Add("audit log missing new-method entries");
                            if (audit.Contains(testToken)) step23.Add("audit log LEAKED the raw agent token");
                        }
                    }
                }
                catch (Exception ex) { step23.Add("exception: " + ex.Message); }
                finally
                {
                    agent?.Dispose();
                    try { if (System.IO.File.Exists(auditPath)) System.IO.File.Delete(auditPath); } catch { }
                }
                Console.WriteLine((step23.Count == 0 ? "PASS" : "FAIL")
                    + "  step23: freefall-inspired agent extensions (dry-run gate, list_windows, drag/holds, wait, clipboard, capture region)");
                foreach (string s in step23) Console.WriteLine("      - " + s);
                failures.AddRange(step23.Select(s => "step23: " + s));
            }
            // ---- step24: batch calls (freefall act_batch parity) — a
            // dry-run batch is fully planned with nothing injected; a live
            // batch executes in order and stops early on the first failed
            // step; caps + nesting refused; audit hygiene holds.
            {
                List<string> step24 = new();
                string testToken = Guid.NewGuid().ToString("N") + Guid.NewGuid().ToString("N");
                string auditPath = System.IO.Path.Combine(
                    System.IO.Path.GetTempPath(), "ob-agent-audit24-" + Guid.NewGuid().ToString("N") + ".log");
                AppConfig agentCfg = new()
                {
                    MachineId = 24,
                    MachineName = "SELFTEST-AGENT24",
                    Port = 15497,
                    Key = Guid.NewGuid().ToString("N"),
                    AgentModeEnabled = true,
                    AgentPort = 0,
                    AgentToken = testToken,
                    AgentDryRun = true,
                };
                AgentServer? agent = null;
                try
                {
                    agent = new AgentServer(agentCfg) { AuditPathOverride = auditPath };
                    agent.Start();
                    int port = agent.ListenPort;
                    if (port <= 0) step24.Add("server did not pick a listen port");
                    else
                    {
                        // 1. dry batch: the click step is gated, the wait step runs.
                        (_, string r1) = AgentAuthedCall(port, testToken,
                            "{\"id\":1,\"method\":\"batch\",\"args\":{\"rationale\":\"probe\",\"steps\":[{\"method\":\"click\",\"args\":{\"x\":5,\"y\":5}},{\"method\":\"wait\",\"args\":{\"ms\":25}}]}}");
                        if (!r1.Contains("\"dry_run\":true"))
                            step24.Add("dry batch did not gate click: " + r1.Substring(0, Math.Min(200, r1.Length)));
                        if (!r1.Contains("\"slept_ms\":25"))
                            step24.Add("dry batch did not execute the wait step: " + r1.Substring(0, Math.Min(200, r1.Length)));
                        if (!r1.Contains("\"stopped_early\":false"))
                            step24.Add("dry batch stopped early: " + r1.Substring(0, Math.Min(200, r1.Length)));

                        // 2. flip to live: move + wait execute, no dry flags.
                        agentCfg.AgentDryRun = false;
                        (_, string r2) = AgentAuthedCall(port, testToken,
                            "{\"id\":2,\"method\":\"batch\",\"args\":{\"steps\":[{\"method\":\"move\",\"args\":{\"x\":12,\"y\":12}},{\"method\":\"wait\",\"args\":{\"ms\":10}}]}}");
                        if (!r2.Contains("\"moved_to\"") || r2.Contains("dry_run"))
                            step24.Add("live batch wrong: " + r2.Substring(0, Math.Min(200, r2.Length)));

                        // 3. more than 8 steps refused.
                        string nine = string.Join(",", Enumerable.Range(0, 9).Select(_ => "{\"method\":\"wait\",\"args\":{\"ms\":0}}"));
                        (_, string r3) = AgentAuthedCall(port, testToken,
                            "{\"id\":3,\"method\":\"batch\",\"args\":{\"steps\":[" + nine + "]}}");
                        if (!r3.Contains("max 8"))
                            step24.Add("9-step batch not refused: " + r3.Substring(0, Math.Min(160, r3.Length)));

                        // 4. nested batch refused.
                        (_, string r4) = AgentAuthedCall(port, testToken,
                            "{\"id\":4,\"method\":\"batch\",\"args\":{\"steps\":[{\"method\":\"batch\",\"args\":{\"steps\":[]}}]}}");
                        if (!r4.Contains("nested batch") && !r4.Contains("cannot contain"))
                            step24.Add("nested batch not refused: " + r4.Substring(0, Math.Min(160, r4.Length)));

                        // 5. a failed step stops the batch early (unknown method).
                        (_, string r5) = AgentAuthedCall(port, testToken,
                            "{\"id\":5,\"method\":\"batch\",\"args\":{\"steps\":[{\"method\":\"wait\",\"args\":{\"ms\":0}},{\"method\":\"no_such_method\",\"args\":{}},{\"method\":\"wait\",\"args\":{\"ms\":0}}]}}");
                        if (!r5.Contains("\"stopped_early\":true"))
                            step24.Add("failed step did not stop the batch: " + r5.Substring(0, Math.Min(200, r5.Length)));

                        // 6. audit hygiene: the batch entry is there, the token is not.
                        if (!System.IO.File.Exists(auditPath)) step24.Add("audit log was not created");
                        else
                        {
                            string audit = System.IO.File.ReadAllText(auditPath);
                            if (!audit.Contains("batch")) step24.Add("audit log missing batch entry");
                            if (audit.Contains(testToken)) step24.Add("audit log LEAKED the raw agent token");
                        }
                    }
                }
                catch (Exception ex) { step24.Add("exception: " + ex.Message); }
                finally
                {
                    agent?.Dispose();
                    try { if (System.IO.File.Exists(auditPath)) System.IO.File.Delete(auditPath); } catch { }
                }
                Console.WriteLine((step24.Count == 0 ? "PASS" : "FAIL")
                    + "  step24: batch calls (freefall act_batch parity — dry-run planning, ordered live execution, early stop, caps)");
                foreach (string s in step24) Console.WriteLine("      - " + s);
                failures.AddRange(step24.Select(s => "step24: " + s));
            }

            // ---- step25: physical-mouse override + driver-silence watchdog
            // (the 2026-12-31 trap: a driven machine's mouse was suppressed
            // with a dead or stuck driver and there was no escape). Covers
            // move-delta forwarding regression, desktop-edge reclaim while
            // driven, and stale-driver auto-reclaim.
            {
                List<string> step25 = new();
                try
                {
                    // Normalize: step16 leaves A driven by B; both start free.
                    if (sa.ControlledBy != 0) { sa.SelfTestTakeBack(); PumpUntil(() => sa.ControlledBy == 0, 2_000); }
                    if (sb.ControlledBy != 0) { sb.SelfTestTakeBack(); PumpUntil(() => sb.ControlledBy == 0, 2_000); }
                    Pump(200);

                    // 1. Handoff: A becomes driven by B.
                    sa.SelfTestTriggerHandoff(NeighborSide.Right);
                    bool driven = PumpUntil(() => sa.ControlledBy == 2, 5_000);
                    if (!driven) step25.Add("handoff did not make A driven by B");

                    // 2. Move-delta regression: driven A forwards real deltas,
                    //    owner B injects them (the zero-delta bug killed this).
                    int moves = 0, lastPA = 0, lastPB = 0;
                    void CountMove(MouseEvents ev, int a, int b)
                    {
                        if ((ev & MouseEvents.Move) != 0 && (ev & MouseEvents.Relative) != 0) { moves++; lastPA = a; lastPB = b; }
                    }
                    sb.InjectedMouse += CountMove;
                    sa.SelfTestSyntheticMove(23, -11);
                    Pump(150);
                    sa.SelfTestSyntheticMove(5, 7);
                    PumpUntil(() => moves >= 2, 2_000);
                    sb.InjectedMouse -= CountMove;
                    if (moves < 2) step25.Add($"forwarded moves lost ({moves}/2)");
                    else if (lastPA != 5 || lastPB != 7) step25.Add($"delta mismatch: got ({lastPA},{lastPB}), expected (5,7)");

                    // 3. Physical override: a mid-desktop move does NOT reclaim...
                    Native.RECT vd = Native.GetVirtualDesktopBounds();
                    int midX = (vd.left + vd.right) / 2, midY = (vd.top + vd.bottom) / 2;
                    if (sa.OnDrivenMouseMove(midX, midY)) step25.Add("mid-desktop move reclaimed focus (should not)");
                    // ...v2.6.2: the edge focus just exited is reclaim-GUARDED
                    // for 3 s - the same push that carried focus away must not
                    // snap it straight back (the boundary oscillation).
                    bool guarded = sa.OnDrivenMouseMove(vd.right - 1, midY);
                    if (guarded) step25.Add("exit-side reclaim fired during the guard window (should not)");
                    if (sa.ControlledBy != 2) step25.Add($"guard-window move changed focus state (driven={sa.ControlledBy}, expected 2)");
                    // ...any OTHER edge still reclaims immediately.
                    bool reclaimed = sa.OnDrivenMouseMove(midX, vd.bottom - 1);
                    if (!reclaimed) step25.Add("desktop-edge move did not reclaim focus");
                    if (!PumpUntil(() => sa.ControlledBy == 0 && !sa.IsCursorParked, 2_000)) step25.Add("A not free/unparked after reclaim");
                    if (sa.FocusMode != FocusMode.Owner) step25.Add($"focus mode after reclaim: {sa.FocusMode}, expected Owner");
                    if (!PumpUntil(() => sb.IsCursorParked, 2_000)) step25.Add("B did not park on Yield");
                    if (sa.OnDrivenMouseMove(midX, midY)) step25.Add("reclaim fired while already free");

                    // 4. Stale-driver watchdog: fresh rx => no reclaim; 11 s
                    //    silent => reclaimed (by the manual check or the timer).
                    sa.SelfTestTriggerHandoff(NeighborSide.Right);
                    driven = PumpUntil(() => sa.ControlledBy == 2, 5_000);
                    if (!driven) step25.Add("second handoff failed (watchdog setup)");
                    else
                    {
                        if (sa.CheckStaleDriver()) step25.Add("stale check fired on a fresh driver");
                        sa.SelfTestBackdateRx(2, 11_000);
                        bool manual = sa.CheckStaleDriver();
                        bool freed = manual || PumpUntil(() => sa.ControlledBy == 0, 1_500);
                        if (!freed) step25.Add("stale driver (11 s silent) was not reclaimed");
                    }

                    // 5. v2.6.2: the guard is time-boxed - expire it and the
                    // exit-side edge reclaims normally again.
                    sa.SelfTestTriggerHandoff(NeighborSide.Right);
                    driven = PumpUntil(() => sa.ControlledBy == 2, 5_000);
                    if (!driven) step25.Add("third handoff failed (guard expiry setup)");
                    else
                    {
                        sa.SelfTestExpireReclaimGuard();
                        bool reclaimed2 = sa.OnDrivenMouseMove(vd.right - 1, midY);
                        if (!reclaimed2) step25.Add("exit-side reclaim still blocked after guard expiry");
                        if (!PumpUntil(() => sa.ControlledBy == 0, 2_000)) step25.Add("A not free after expired-guard reclaim");
                    }
                }
                catch (Exception ex) { step25.Add("exception: " + ex.Message); }
                finally
                {
                    try { if (sa.ControlledBy != 0) sa.SelfTestTakeBack(); } catch { }
                    try { if (sb.ControlledBy != 0) sb.SelfTestTakeBack(); } catch { }
                }
                Console.WriteLine((step25.Count == 0 ? "PASS" : "FAIL")
                    + "  step25: physical-mouse override (desktop-edge reclaim) + driver-silence watchdog + move-delta regression");
                foreach (string s in step25) Console.WriteLine("      - " + s);
                failures.AddRange(step25.Select(s => "step25: " + s));
            }

            // ---- step26: brain mode (freefall variant) — AgentCred wire
            // round-trip, credential share over the live mesh pair, and the
            // brain endpoint: auth, dry-run default, routing to a peer agent
            // (double-gated by the peer's own dry-run), batch planning + early
            // stop, release, finish, fail-closed, audit hygiene.
            {
                List<string> step26 = new();
                string brainTok = Guid.NewGuid().ToString("N") + Guid.NewGuid().ToString("N");
                string wrongTok = Guid.NewGuid().ToString("N") + Guid.NewGuid().ToString("N");
                string shareTok = Guid.NewGuid().ToString("N") + Guid.NewGuid().ToString("N");
                string routeTok = Guid.NewGuid().ToString("N") + Guid.NewGuid().ToString("N");
                string brainAudit = System.IO.Path.Combine(
                    System.IO.Path.GetTempPath(), "ob-brain-audit26-" + Guid.NewGuid().ToString("N") + ".log");
                string peerAudit = System.IO.Path.Combine(
                    System.IO.Path.GetTempPath(), "ob-agent-audit26-" + Guid.NewGuid().ToString("N") + ".log");
                BrainServer? brain = null;
                BrainServer? brainNoToken = null;
                AgentServer? peerAgent = null;
                try
                {
                    // A. AgentCred wire round-trip (golden rule #1: a new packet
                    // type must serialize -> parse identically).
                    Packet cred = Packet.Create(PacketType.AgentCred, 2, 1);
                    cred.PData = 15411;
                    cred.CredBytes = System.Text.Encoding.UTF8.GetBytes(shareTok);
                    Packet back = Packet.Parse(cred.Serialize());
                    byte[]? gotBytes = back.CredBytes;
                    if (back.Type != PacketType.AgentCred || back.PData != 15411 || gotBytes == null
                        || System.Text.Encoding.UTF8.GetString(gotBytes) != shareTok)
                        step26.Add("AgentCred wire round-trip failed");

                    // B. Credential share over the LIVE mesh pair: sb opts in
                    // and shares to sa; sa resolves the peer ip from its mesh
                    // link and stores the cred for its brain.
                    cfgB.AgentModeEnabled = true;
                    cfgB.AgentPort = 15411;
                    cfgB.AgentToken = shareTok;
                    cfgB.AgentShareWithGrid = true;
                    sb.ShareAgentCredTo(1);
                    if (!PumpUntil(() => sa._peerCreds.ContainsKey(2), 8_000))
                        step26.Add("AgentCred share never reached the peer session");
                    else
                    {
                        Session.PeerCred c = sa._peerCreds[2];
                        if (c.Port != 15411 || c.Token != shareTok)
                            step26.Add("shared cred wrong: port=" + c.Port);
                        if (!c.Ip.StartsWith("127."))
                            step26.Add("shared cred ip not from the mesh link: " + c.Ip);
                    }

                    // C. Brain endpoint + a real peer AgentServer (dry-run ON,
                    // so live-routed input is double-gated and nothing injects).
                    peerAgent = new AgentServer(new AppConfig
                    {
                        MachineId = 26,
                        MachineName = "SELFTEST-PEER26",
                        Port = 15496,
                        Key = Guid.NewGuid().ToString("N"),
                        AgentModeEnabled = true,
                        AgentPort = 0,
                        AgentToken = routeTok,
                        AgentDryRun = true,
                        SavePathOverride = TestConfigPath("cfg-26"),
                    })
                    { AuditPathOverride = peerAudit };
                    peerAgent.Start();
                    int peerPort = peerAgent.ListenPort;
                    if (peerPort <= 0) step26.Add("peer agent did not pick a listen port");

                    AppConfig brainCfg = new()
                    {
                        MachineId = 77,
                        MachineName = "SELFTEST-BRAIN",
                        Port = 15498,
                        Key = Guid.NewGuid().ToString("N"),
                        BrainModeEnabled = true,
                        BrainPort = 0,
                        BrainToken = brainTok,
                        BrainBind = "127.0.0.1",
                        SavePathOverride = TestConfigPath("cfg-77"),
                    };
                    brain = new BrainServer(brainCfg) { AuditPathOverride = brainAudit };
                    brain.Start();
                    int bPort = brain.ListenPort;
                    if (bPort <= 0) step26.Add("brain did not pick a listen port");
                    else
                    {
                        brain.SetPeerAgent(26, "SELFTEST-PEER26", "127.0.0.1", peerPort, routeTok);

                        // 1. wrong token: auth refused, no call answer.
                        (string a1, string c1) = AgentAuthedCall(bPort, wrongTok,
                            "{\"id\":1,\"method\":\"ping\"}");
                        if (!a1.Contains("auth failed") || c1.Length > 0)
                            step26.Add("wrong-token auth not refused: " + a1.Substring(0, Math.Min(120, a1.Length)));

                        // 2. ping + status + machines.
                        (_, string p1) = AgentAuthedCall(bPort, brainTok, "{\"id\":2,\"method\":\"ping\"}");
                        if (!p1.Contains("\"pong\":true") || !p1.Contains("freefall-mesh"))
                            step26.Add("ping wrong: " + p1.Substring(0, Math.Min(160, p1.Length)));
                        (_, string s1) = AgentAuthedCall(bPort, brainTok, "{\"id\":3,\"method\":\"status\"}");
                        if (!s1.Contains("\"dry_run_default\":true") || !s1.Contains("self_agent"))
                            step26.Add("status wrong: " + s1.Substring(0, Math.Min(160, s1.Length)));
                        (_, string m1) = AgentAuthedCall(bPort, brainTok, "{\"id\":4,\"method\":\"machines\"}");
                        if (!m1.Contains("SELFTEST-PEER26") || !m1.Contains("\"agent_ready\":false"))
                            step26.Add("machines wrong: " + m1.Substring(0, Math.Min(200, m1.Length)));

                        // 3. dry-run default: a gated action is planned, never routed.
                        (_, string d1) = AgentAuthedCall(bPort, brainTok,
                            "{\"id\":5,\"method\":\"act\",\"args\":{\"machine\":26,\"method\":\"click\",\"args\":{\"x\":3,\"y\":4}}}");
                        if (!d1.Contains("\"dry_run\":true") || !d1.Contains("\"machine\":26"))
                            step26.Add("dry act not planned: " + d1.Substring(0, Math.Min(200, d1.Length)));
                        if (System.IO.File.Exists(peerAudit))
                            step26.Add("dry act routed anyway (peer audit exists)");

                        // 4. non-gated route (shell echo) executes through the brain,
                        // addressed BY NAME this time.
                        (_, string r1) = AgentAuthedCall(bPort, brainTok,
                            "{\"id\":6,\"method\":\"act\",\"args\":{\"machine\":\"SELFTEST-PEER26\",\"method\":\"shell\",\"args\":{\"command\":\"echo brain26ok\",\"shell_type\":\"cmd\"}}}");
                        if (!r1.Contains("\"routed\":true") || !r1.Contains("brain26ok"))
                            step26.Add("shell route failed: " + r1.Substring(0, Math.Min(240, r1.Length)));

                        // 5. live-routed gated action is DOUBLE-gated: brain live
                        // + peer AgentDryRun -> the peer plans it, nothing injects.
                        (_, string r2) = AgentAuthedCall(bPort, brainTok,
                            "{\"id\":7,\"method\":\"act\",\"args\":{\"machine\":26,\"method\":\"click\",\"args\":{\"x\":9,\"y\":9},\"live\":true}}");
                        if (!r2.Contains("\"routed\":true") || !r2.Contains("\"dry_run\":true"))
                            step26.Add("live click not double-gated: " + r2.Substring(0, Math.Min(240, r2.Length)));

                        // 6. unknown machine refused.
                        (_, string r3) = AgentAuthedCall(bPort, brainTok,
                            "{\"id\":8,\"method\":\"act\",\"args\":{\"machine\":999,\"method\":\"ping\"}}");
                        if (!r3.Contains("not a known peer"))
                            step26.Add("unknown machine not refused: " + r3.Substring(0, Math.Min(160, r3.Length)));

                        // 7. dry batch: fully planned, nothing routed (peer audit
                        // must not grow).
                        int peerLinesBefore = System.IO.File.Exists(peerAudit)
                            ? System.IO.File.ReadAllLines(peerAudit).Length : 0;
                        (_, string b2) = AgentAuthedCall(bPort, brainTok,
                            "{\"id\":9,\"method\":\"act_batch\",\"args\":{\"rationale\":\"probe\",\"steps\":[{\"machine\":26,\"method\":\"click\",\"args\":{\"x\":1,\"y\":1}},{\"machine\":26,\"method\":\"shell\",\"args\":{\"command\":\"echo never\",\"shell_type\":\"cmd\"}}]}}");
                        if (!b2.Contains("\"dry_run\":true") || !b2.Contains("\"planned\":2") || !b2.Contains("\"gated\":true"))
                            step26.Add("dry batch wrong: " + b2.Substring(0, Math.Min(240, b2.Length)));
                        int peerLinesAfter = System.IO.File.Exists(peerAudit)
                            ? System.IO.File.ReadAllLines(peerAudit).Length : 0;
                        if (peerLinesAfter != peerLinesBefore)
                            step26.Add("dry batch routed anyway (peer audit grew)");

                        // 8. live batch: ordered execution; early stop on failure.
                        (_, string b3) = AgentAuthedCall(bPort, brainTok,
                            "{\"id\":10,\"method\":\"act_batch\",\"args\":{\"live\":true,\"steps\":[{\"machine\":26,\"method\":\"shell\",\"args\":{\"command\":\"echo batchA\",\"shell_type\":\"cmd\"}},{\"machine\":26,\"method\":\"shell\",\"args\":{\"command\":\"echo batchB\",\"shell_type\":\"cmd\"}}]}}");
                        if (!b3.Contains("\"executed\":2") || !b3.Contains("batchA") || !b3.Contains("batchB"))
                            step26.Add("live batch wrong: " + b3.Substring(0, Math.Min(240, b3.Length)));
                        (_, string b4) = AgentAuthedCall(bPort, brainTok,
                            "{\"id\":11,\"method\":\"act_batch\",\"args\":{\"live\":true,\"steps\":[{\"machine\":26,\"method\":\"no_such_method\",\"args\":{}},{\"machine\":26,\"method\":\"shell\",\"args\":{\"command\":\"echo batchC\",\"shell_type\":\"cmd\"}}]}}");
                        if (!b4.Contains("\"executed\":1") || !b4.Contains("stop_note") || b4.Contains("batchC"))
                            step26.Add("batch early stop wrong: " + b4.Substring(0, Math.Min(240, b4.Length)));

                        // 9. batch cap (freefall act_batch parity).
                        string nine = string.Join(",", Enumerable.Range(0, 9)
                            .Select(_ => "{\"machine\":26,\"method\":\"shell\",\"args\":{\"command\":\"echo x\",\"shell_type\":\"cmd\"}}"));
                        (_, string b5) = AgentAuthedCall(bPort, brainTok,
                            "{\"id\":12,\"method\":\"act_batch\",\"args\":{\"steps\":[" + nine + "]}}");
                        if (!b5.Contains("max 8"))
                            step26.Add("9-step batch not refused: " + b5.Substring(0, Math.Min(160, b5.Length)));

                        // 10. release: panic brake routes and reports.
                        (_, string rel) = AgentAuthedCall(bPort, brainTok,
                            "{\"id\":13,\"method\":\"release\",\"args\":{\"machine\":26}}");
                        if (!rel.Contains("\"released\":true"))
                            step26.Add("release failed: " + rel.Substring(0, Math.Min(200, rel.Length)));

                        // 11. finish: session summary with counters.
                        (_, string fin) = AgentAuthedCall(bPort, brainTok, "{\"id\":14,\"method\":\"finish\"}");
                        if (!fin.Contains("\"summary\"") || !fin.Contains("\"actions\"") || !fin.Contains("\"dry_planned\""))
                            step26.Add("finish wrong: " + fin.Substring(0, Math.Min(200, fin.Length)));

                        // 12. audit hygiene: routes logged on both ends, tokens
                        // never present raw anywhere.
                        if (!System.IO.File.Exists(brainAudit)) step26.Add("brain audit log was not created");
                        else
                        {
                            string ba = System.IO.File.ReadAllText(brainAudit);
                            if (!ba.Contains("route[26].shell")) step26.Add("brain audit missing route entry");
                            if (ba.Contains(brainTok) || ba.Contains(routeTok)) step26.Add("brain audit LEAKED a token");
                        }
                        if (!System.IO.File.Exists(peerAudit)) step26.Add("peer audit log was not created");
                        else
                        {
                            string pa = System.IO.File.ReadAllText(peerAudit);
                            if (!pa.Contains("shell")) step26.Add("peer audit missing shell entry");
                            if (pa.Contains(routeTok) || pa.Contains(brainTok)) step26.Add("peer audit LEAKED a token");
                        }
                    }

                    // 13. fail closed: an empty brain token refuses to start.
                    brainNoToken = new BrainServer(new AppConfig
                    {
                        MachineId = 78,
                        MachineName = "SELFTEST-BRAIN-NOTOKEN",
                        Port = 15499,
                        Key = Guid.NewGuid().ToString("N"),
                        BrainModeEnabled = true,
                        BrainPort = 0,
                        BrainToken = "",
                        SavePathOverride = TestConfigPath("cfg-78"),
                    })
                    { AuditPathOverride = System.IO.Path.Combine(
                        System.IO.Path.GetTempPath(), "ob-brain-audit26b-" + Guid.NewGuid().ToString("N") + ".log") };
                    brainNoToken.Start();
                    if (brainNoToken.Running) step26.Add("brain started with an EMPTY token (not fail-closed)");
                }
                catch (Exception ex) { step26.Add("exception: " + ex.Message); }
                finally
                {
                    brain?.Dispose();
                    brainNoToken?.Dispose();
                    peerAgent?.Dispose();
                    foreach (string ap in new[] { brainAudit, peerAudit })
                        try { if (System.IO.File.Exists(ap)) System.IO.File.Delete(ap); } catch { }
                }
                Console.WriteLine((step26.Count == 0 ? "PASS" : "FAIL")
                    + "  step26: brain mode (freefall variant — AgentCred round-trip + mesh share, dry-run default, routed shell, double-gated input, batch planning/early stop, release, finish, fail-closed, audit hygiene)");
                foreach (string s in step26) Console.WriteLine("      - " + s);
                failures.AddRange(step26.Select(s => "step26: " + s));
            }

            // ---- step27: hot rollover (v2.5 self-update) — stage / verify /
            // sha-refuse / http-policy / gate paths against a local raw-HTTP
            // source. The spawn+exit path is deliberately NOT exercised here
            // (it would kill the test process); it is proven live on the real
            // grid instead.
            {
                List<string> step27 = new();
                string updAudit = Path.Combine(Path.GetTempPath(), "ob-agent-audit27-" + Guid.NewGuid().ToString("N") + ".log");
                string dryAudit = Path.Combine(Path.GetTempPath(), "ob-agent-audit27d-" + Guid.NewGuid().ToString("N") + ".log");
                string dryAudit2 = Path.Combine(Path.GetTempPath(), "ob-agent-audit27e-" + Guid.NewGuid().ToString("N") + ".log");
                string brainAudit = Path.Combine(Path.GetTempPath(), "ob-brain-audit27-" + Guid.NewGuid().ToString("N") + ".log");
                string? stagedFile = null;
                AgentServer? updAgent = null;
                AgentServer? dryAgent = null;
                AgentServer? dryAgent2 = null;
                BrainServer? updBrain = null;
                System.Net.Sockets.TcpListener? httpSrc = null;
                CancellationTokenSource? httpCts = null;
                try
                {
                    // Local HTTP source serving a dummy "build" (MZ-prefixed).
                    byte[] blob = new byte[4096];
                    new Random(27).NextBytes(blob);
                    blob[0] = (byte)'M'; blob[1] = (byte)'Z';
                    string blobSha = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(blob)).ToLowerInvariant();
                    httpSrc = new System.Net.Sockets.TcpListener(System.Net.IPAddress.Loopback, 0);
                    httpSrc.Start();
                    int httpPort = ((System.Net.IPEndPoint)httpSrc.LocalEndpoint).Port;
                    httpCts = new CancellationTokenSource();
                    CancellationToken ct = httpCts.Token;
                    _ = Task.Run(async () =>
                    {
                        while (!ct.IsCancellationRequested)
                        {
                            System.Net.Sockets.TcpClient c;
                            try { c = await httpSrc.AcceptTcpClientAsync(ct); }
                            catch { break; }
                            _ = Task.Run(async () =>
                            {
                                using (c)
                                {
                                    try
                                    {
                                        System.Net.Sockets.NetworkStream ns = c.GetStream();
                                        byte[] buf = new byte[8192];
                                        await ns.ReadAsync(buf, ct); // request head; body ignored
                                        string head = "HTTP/1.1 200 OK\r\nContent-Type: application/octet-stream\r\nContent-Length: "
                                            + blob.Length + "\r\nConnection: close\r\n\r\n";
                                        await ns.WriteAsync(System.Text.Encoding.ASCII.GetBytes(head), ct);
                                        await ns.WriteAsync(blob, ct);
                                        await ns.FlushAsync(ct);
                                    }
                                    catch { }
                                }
                            });
                        }
                    });
                    string srcUrl = "http://127.0.0.1:" + httpPort + "/test.exe";

                    // Agent endpoint (dry-run OFF) for the stage/refuse tests.
                    string aTok = Guid.NewGuid().ToString("N");
                    updAgent = new AgentServer(new AppConfig
                    {
                        MachineId = 27,
                        MachineName = "SELFTEST-UPD27",
                        Port = 15501,
                        Key = Guid.NewGuid().ToString("N"),
                        AgentModeEnabled = true,
                        AgentPort = 0,
                        AgentToken = aTok,
                        AgentDryRun = false,
                        SavePathOverride = TestConfigPath("cfg-27"),
                    })
                    { AuditPathOverride = updAudit };
                    updAgent.Start();
                    int aPort = updAgent.ListenPort;
                    if (aPort <= 0) step27.Add("update-test agent did not pick a listen port");

                    // 1. confirm:true is mandatory (an update stops the app).
                    (_, string c1) = AgentAuthedCall(aPort, aTok,
                        "{\"id\":1,\"method\":\"update\",\"args\":{\"url\":\"" + srcUrl + "\"}}");
                    if (!c1.Contains("confirm:true"))
                        step27.Add("update without confirm not refused: " + c1.Substring(0, Math.Min(160, c1.Length)));

                    // 2. plain http to a non-loopback host is refused.
                    (_, string c2) = AgentAuthedCall(aPort, aTok,
                        "{\"id\":2,\"method\":\"update\",\"args\":{\"url\":\"http://example.invalid/test.exe\",\"confirm\":true}}");
                    if (!c2.Contains("https"))
                        step27.Add("non-loopback http not refused: " + c2.Substring(0, Math.Min(160, c2.Length)));

                    // 3. stage_only downloads + verifies without touching the process.
                    (_, string c3) = AgentAuthedCall(aPort, aTok,
                        "{\"id\":3,\"method\":\"update\",\"args\":{\"url\":\"" + srcUrl + "\",\"confirm\":true,\"stage_only\":true,\"sha256\":\"" + blobSha + "\"}}");
                    if (!c3.Contains("\"staged\":true") || !c3.Contains(blobSha))
                        step27.Add("stage_only failed: " + c3.Substring(0, Math.Min(200, c3.Length)));
                    else
                    {
                        try { stagedFile = System.Text.Json.Nodes.JsonNode.Parse(c3)?["result"]?["path"]?.GetValue<string>(); } catch { }
                        if (stagedFile == null || !File.Exists(stagedFile))
                            step27.Add("stage_only left no staged file");
                        else if (new FileInfo(stagedFile).Length != blob.Length)
                            step27.Add("staged file size wrong");
                    }

                    // 4. sha mismatch: refused (staged file deleted by design).
                    (_, string c4) = AgentAuthedCall(aPort, aTok,
                        "{\"id\":4,\"method\":\"update\",\"args\":{\"url\":\"" + srcUrl + "\",\"confirm\":true,\"stage_only\":true,\"sha256\":\"" + new string('0', 64) + "\"}}");
                    if (!c4.Contains("sha256 mismatch"))
                        step27.Add("wrong sha not refused: " + c4.Substring(0, Math.Min(160, c4.Length)));

                    // 5. AgentDryRun gates update (destructive, like input).
                    string dTok = Guid.NewGuid().ToString("N");
                    dryAgent = new AgentServer(new AppConfig
                    {
                        MachineId = 29,
                        MachineName = "SELFTEST-DRY29",
                        Port = 15502,
                        Key = Guid.NewGuid().ToString("N"),
                        AgentModeEnabled = true,
                        AgentPort = 0,
                        AgentToken = dTok,
                        AgentDryRun = true,
                        SavePathOverride = TestConfigPath("cfg-29"),
                    })
                    { AuditPathOverride = dryAudit };
                    dryAgent.Start();
                    (_, string c5) = AgentAuthedCall(dryAgent.ListenPort, dTok,
                        "{\"id\":5,\"method\":\"update\",\"args\":{\"url\":\"" + srcUrl + "\",\"confirm\":true,\"stage_only\":true}}");
                    if (!c5.Contains("dry_run"))
                        step27.Add("update not gated by AgentDryRun: " + c5.Substring(0, Math.Min(160, c5.Length)));

                    // 6. Brain double-gate: dry plan (not routed) + live routed
                    //    into a peer whose own dry-run stops it.
                    string pTok = Guid.NewGuid().ToString("N");
                    string bTok = Guid.NewGuid().ToString("N");
                    dryAgent2 = new AgentServer(new AppConfig
                    {
                        MachineId = 28,
                        MachineName = "SELFTEST-DRY28",
                        Port = 15503,
                        Key = Guid.NewGuid().ToString("N"),
                        AgentModeEnabled = true,
                        AgentPort = 0,
                        AgentToken = pTok,
                        AgentDryRun = true,
                        SavePathOverride = TestConfigPath("cfg-28"),
                    })
                    { AuditPathOverride = dryAudit2 };
                    dryAgent2.Start();
                    updBrain = new BrainServer(new AppConfig
                    {
                        MachineId = 79,
                        MachineName = "SELFTEST-BRAIN27",
                        Port = 15504,
                        Key = Guid.NewGuid().ToString("N"),
                        BrainModeEnabled = true,
                        BrainPort = 0,
                        BrainToken = bTok,
                        BrainBind = "127.0.0.1",
                        SavePathOverride = TestConfigPath("cfg-79"),
                    })
                    { AuditPathOverride = brainAudit };
                    updBrain.Start();
                    updBrain.SetPeerAgent(28, "SELFTEST-DRY28", "127.0.0.1", dryAgent2.ListenPort, pTok);

                    (_, string c6) = AgentAuthedCall(updBrain.ListenPort, bTok,
                        "{\"id\":6,\"method\":\"act\",\"args\":{\"machine\":28,\"method\":\"update\",\"args\":{\"url\":\"" + srcUrl + "\",\"confirm\":true}}}");
                    if (!c6.Contains("dry_run") || !c6.Contains("SELFTEST-DRY28"))
                        step27.Add("brain update not planned: " + c6.Substring(0, Math.Min(200, c6.Length)));
                    if (File.Exists(dryAudit2) && File.ReadAllText(dryAudit2).Contains("update"))
                        step27.Add("brain dry update routed anyway");

                    (_, string c7) = AgentAuthedCall(updBrain.ListenPort, bTok,
                        "{\"id\":7,\"method\":\"act\",\"args\":{\"machine\":28,\"method\":\"update\",\"args\":{\"url\":\"" + srcUrl + "\",\"confirm\":true},\"live\":true}}");
                    if (!c7.Contains("routed") || !c7.Contains("dry_run"))
                        step27.Add("update not double-gated: " + c7.Substring(0, Math.Min(200, c7.Length)));

                    // 7. version reports 2.5 (the rollover-observable bump).
                    (_, string c8) = AgentAuthedCall(aPort, aTok, "{\"id\":8,\"method\":\"ping\"}");
                    if (!c8.Contains("\"version\":\"2."))
                        step27.Add("version not 2.x: " + c8.Substring(0, Math.Min(120, c8.Length)));
                }
                catch (Exception ex) { step27.Add("exception: " + ex.Message); }
                finally
                {
                    httpCts?.Cancel();
                    try { httpSrc?.Stop(); } catch { }
                    updAgent?.Dispose();
                    dryAgent?.Dispose();
                    dryAgent2?.Dispose();
                    updBrain?.Dispose();
                    try { if (stagedFile != null && File.Exists(stagedFile)) File.Delete(stagedFile); } catch { }
                    try
                    {
                        foreach (string f in Directory.GetFiles(Path.Combine(Path.GetTempPath(), "OpenBorders-update"), "*.exe"))
                            File.Delete(f);
                    }
                    catch { }
                    foreach (string ap in new[] { updAudit, dryAudit, dryAudit2, brainAudit })
                        try { if (File.Exists(ap)) File.Delete(ap); } catch { }
                }
                Console.WriteLine((step27.Count == 0 ? "PASS" : "FAIL")
                    + "  step27: hot rollover (stage/verify/sha-refuse/http-policy/dry-run gate/brain double-gate/version)");
                foreach (string s in step27) Console.WriteLine("      - " + s);
                failures.AddRange(step27.Select(s => "step27: " + s));
            }

            // ---- step28: static peer credentials (v2.5.1) — config-seeded
            // brain routing. (1) InjectStaticPeers filtering semantics.
            // (2) Production E2E: a headless Session whose brain routes LIVE
            // to a local agent with ZERO mesh sharing (the operator seeded
            // the credential in config), plus the gated-method double-gate
            // through a static peer.
            {
                List<string> step28 = new();
                Session? sc = null;
                AgentServer? staticAgent = null;
                try
                {
                    // 1. Injection semantics: the valid entry lands; invalid
                    //    ones (id 0, own id, empty token, port 0) are skipped.
                    var store = new Dictionary<uint, Session.PeerCred>();
                    var cfgI = new AppConfig { MachineId = 1 };
                    cfgI.StaticPeerAgents.Add(new StaticPeerAgent { MachineId = 42, Name = "TEST42", Ip = "127.0.0.1", Port = 1234, Token = "t" });
                    cfgI.StaticPeerAgents.Add(new StaticPeerAgent { MachineId = 0, Token = "x" });
                    cfgI.StaticPeerAgents.Add(new StaticPeerAgent { MachineId = 1, Token = "y" });
                    cfgI.StaticPeerAgents.Add(new StaticPeerAgent { MachineId = 7, Token = "" });
                    cfgI.StaticPeerAgents.Add(new StaticPeerAgent { MachineId = 8, Port = 0, Token = "z" });
                    List<uint> seeded = Session.InjectStaticPeers(cfgI, store);
                    if (seeded.Count != 1 || seeded[0] != 42 || store.Count != 1)
                        step28.Add("InjectStaticPeers filtering wrong: seeded=" + seeded.Count + " store=" + store.Count);
                    else if (store[42].Name != "TEST42" || store[42].Port != 1234 || store[42].Token != "t")
                        step28.Add("InjectStaticPeers field mismatch");

                    // 2. Production E2E through a real Session + brain.
                    string aTok = Guid.NewGuid().ToString("N");
                    staticAgent = new AgentServer(new AppConfig
                    {
                        MachineId = 42,
                        MachineName = "SELFTEST-STATIC42",
                        Port = 15506,
                        Key = Guid.NewGuid().ToString("N"),
                        AgentModeEnabled = true,
                        AgentPort = 0,
                        AgentToken = aTok,
                        AgentDryRun = false,
                        SavePathOverride = TestConfigPath("cfg-42"),
                    });
                    staticAgent.Start();
                    int aPort = staticAgent.ListenPort;
                    if (aPort <= 0) step28.Add("static-test agent did not pick a listen port");

                    var cfgC = new AppConfig
                    {
                        MachineId = 30,
                        MachineName = "SELFTEST-SC30",
                        Port = 15505,
                        Key = Guid.NewGuid().ToString("N"),
                        ShareClipboard = false,
                        AgentModeEnabled = false,
                        BrainModeEnabled = true,
                        BrainPort = 15605,
                        BrainToken = Guid.NewGuid().ToString("N"),
                        BrainBind = "127.0.0.1",
                        SavePathOverride = TestConfigPath("cfg-30"),
                    };
                    cfgC.StaticPeerAgents.Add(new StaticPeerAgent
                    {
                        MachineId = 42,
                        Name = "SELFTEST-STATIC42",
                        Ip = "127.0.0.1",
                        Port = aPort,
                        Token = aTok,
                    });
                    sc = new Session(cfgC);
                    sc.Start(installInputHooks: false);
                    Thread.Sleep(400); // listener backlog margin

                    string bTok = cfgC.BrainToken;
                    (_, string m1) = AgentAuthedCall(15605, bTok, "{\"id\":1,\"method\":\"machines\"}");
                    if (!m1.Contains("SELFTEST-STATIC42"))
                        step28.Add("static peer missing from brain machines: " + m1.Substring(0, Math.Min(220, m1.Length)));

                    (_, string p1) = AgentAuthedCall(15605, bTok,
                        "{\"id\":2,\"method\":\"act\",\"args\":{\"machine\":42,\"method\":\"ping\",\"live\":true}}");
                    if (!p1.Contains("routed") || !p1.Contains("\"version\":\"2."))
                        step28.Add("static-peer live route failed: " + p1.Substring(0, Math.Min(220, p1.Length)));

                    (_, string p2) = AgentAuthedCall(15605, bTok,
                        "{\"id\":3,\"method\":\"act\",\"args\":{\"machine\":42,\"method\":\"update\",\"args\":{\"url\":\"http://127.0.0.1:1/x.exe\",\"confirm\":true}}}");
                    if (!p2.Contains("dry_run"))
                        step28.Add("static peer not double-gated: " + p2.Substring(0, Math.Min(160, p2.Length)));
                }
                catch (Exception ex) { step28.Add("exception: " + ex.Message); }
                finally
                {
                    try { sc?.Stop(); } catch { }
                    try { staticAgent?.Dispose(); } catch { }
                }
                Console.WriteLine((step28.Count == 0 ? "PASS" : "FAIL")
                    + "  step28: static peer credentials (injection filtering + headless-Session brain route + double-gate)");
                foreach (string s in step28) Console.WriteLine("      - " + s);
                failures.AddRange(step28.Select(s => "step28: " + s));
            }

            // ---- step29: swarm roster (v2.6) - codec round-trip + the pure
            // layout math that drives unified-grid adoption (hermetic).
            {
                List<string> step29 = new();
                try
                {
                    var members = new List<SwarmMember>
                    {
                        new() { Id = 1, Name = "master", Ip = "192.168.7.1", Port = 15200, GridX = 0, GridY = 0,
                                Flags = (byte)(SwarmRosterCodec.FMaster | SwarmRosterCodec.FSyncEnabled) },
                        new() { Id = 2, Name = "left", Ip = "192.168.7.2", Port = 15200, GridX = -1, GridY = 0,
                                Flags = SwarmRosterCodec.FAgentReady },
                        new() { Id = 3, Name = "up", Ip = "192.168.7.3", Port = 15200, GridX = 0, GridY = -1, Flags = 0 },
                        new() { Id = 4, Name = "corner", Ip = "192.168.7.4", Port = 15200, GridX = 1, GridY = -1,
                                Flags = SwarmRosterCodec.FCanTakeFocus },
                    };
                    byte[] wire = SwarmRosterCodec.Build(1, members);
                    var back = SwarmRosterCodec.Parse(wire);
                    if (back == null || back.Value.MasterId != 1 || back.Value.Members.Count != 4)
                        step29.Add("roster round-trip failed");
                    else
                    {
                        List<SwarmMember> bm = back.Value.Members;
                        if (bm[1].Name != "left" || bm[1].Ip != "192.168.7.2" || bm[1].GridX != -1 || bm[1].Port != 15200)
                            step29.Add("roster round-trip field mismatch");
                        if (bm[3].Flags != SwarmRosterCodec.FCanTakeFocus) step29.Add("roster flags mismatch");
                        if (bm[0].Name != "master") step29.Add("roster name decode mismatch");
                    }
                    if (SwarmRosterCodec.Parse(null) != null || SwarmRosterCodec.Parse(new byte[] { 1, 2 }) != null)
                        step29.Add("roster parse accepted garbage");
                    byte[] badVer = (byte[])wire.Clone();
                    badVer[0] ^= 0xFF;
                    if (SwarmRosterCodec.Parse(badVer) != null) step29.Add("roster version not enforced");

                    // PeerViews (v2.6.7): cells stay ABSOLUTE (canonical) — every
                    // machine's UI shows the SAME grid, master centered (machine 3
                    // sits at (0,-1) and still sees master at (0,0), corner at (1,-1)).
                    List<NeighborConfig>? views = SwarmRosterCodec.PeerViews(3, members);
                    if (views == null || views.Count != 3) step29.Add("PeerViews count wrong");
                    else
                    {
                        NeighborConfig v1 = views.First(v => v.MachineId == 1);
                        NeighborConfig v4 = views.First(v => v.MachineId == 4);
                        if (v1.GridX != 0 || v1.GridY != 0) step29.Add("PeerViews abs cell wrong (master)");
                        if (v4.GridX != 1 || v4.GridY != -1) step29.Add("PeerViews abs cell wrong (corner)");
                        if (!views.All(v => v.IsConfigured && v.Port == 15200)) step29.Add("PeerViews fields wrong");
                    }
                    if (SwarmRosterCodec.PeerViews(99, members) != null) step29.Add("PeerViews must be null when I'm absent");
                    var sc3 = SwarmRosterCodec.SelfCell(3, members);
                    if (sc3 == null || sc3.Value.X != 0 || sc3.Value.Y != -1) step29.Add("SelfCell wrong");
                    if (SwarmRosterCodec.SelfCell(99, members) != null) step29.Add("SelfCell must be null when I'm absent");

                    // Unchanged diff guard (convergence): same -> true; cell/endpoint/membership change -> false.
                    // NOTE: deep copies - List<T>(other) is SHALLOW and mutating a copy's
                    // elements would mutate the original (caught in review, v2.6.0).
                    List<NeighborConfig> Clone(List<NeighborConfig> src) =>
                        src.Select(v => new NeighborConfig
                        {
                            MachineId = v.MachineId, Name = v.Name, Host = v.Host,
                            Port = v.Port, GridX = v.GridX, GridY = v.GridY,
                        }).ToList();
                    List<NeighborConfig> same = SwarmRosterCodec.PeerViews(1, members)!;
                    if (!SwarmRosterCodec.Unchanged(same, same)) step29.Add("Unchanged(self) must be true");
                    List<NeighborConfig> moved = Clone(same);
                    moved[0].GridX += 1;
                    if (SwarmRosterCodec.Unchanged(same, moved)) step29.Add("Unchanged must detect cell change");
                    List<NeighborConfig> rehost = Clone(same);
                    rehost.First(m => m.MachineId == 3).Host = "10.0.0.9";
                    if (SwarmRosterCodec.Unchanged(same, rehost)) step29.Add("Unchanged must detect endpoint change");
                    List<NeighborConfig> shrunk = same.Where(v => v.MachineId != 2).ToList();
                    if (SwarmRosterCodec.Unchanged(same, shrunk)) step29.Add("Unchanged must detect membership change");
                }
                catch (Exception ex) { step29.Add("exception: " + ex.Message); }
                Console.WriteLine((step29.Count == 0 ? "PASS" : "FAIL")
                    + "  step29: swarm roster (codec round-trip + relative-layout math + convergence diff)");
                foreach (string s in step29) Console.WriteLine("      - " + s);
                failures.AddRange(step29.Select(s => "step29: " + s));
            }

            // ---- step30: void-edge fallback (v2.6.1) - the exit half-plane can
            // hold no usable neighbor; the fallback must then pick the nearest
            // CONNECTED neighbor in any direction (hermetic, no mesh).
            {
                List<string> step30 = new();
                try
                {
                    static NeighborConfig N(uint id, int x, int y) =>
                        new() { MachineId = id, GridX = x, GridY = y, Host = "10.0.0." + id, Name = "m" + id, Port = 15200 };

                    // Half-plane void: nothing right of me -> null (the old dead end).
                    List<NeighborConfig> leftOnly = new() { N(2, -1, 0) };
                    if (OpenBorders.Input.MonitorTopology.PickNeighborForExit(leftOnly, NeighborSide.Right) != null)
                        step30.Add("PickNeighborForExit must be null in an empty half-plane");
                    if (OpenBorders.Input.MonitorTopology.PickNeighborForExit(leftOnly, NeighborSide.Left)?.MachineId != 2)
                        step30.Add("PickNeighborForExit lost the aligned neighbor");

                    // Fallback selection: self excluded, disconnected skipped,
                    // nearest manhattan wins, tie -> lower id.
                    List<NeighborConfig> grid = new() { N(1, 0, 0), N(5, 1, 0), N(6, 2, 0), N(3, -1, -1), N(4, 0, 1) };
                    HashSet<uint> up1 = new() { 1, 5, 3, 4 };   // 6 disconnected
                    NeighborConfig? pick = OpenBorders.Input.MonitorTopology.NearestConnectedNeighbor(grid, 1, id => up1.Contains(id));
                    // 5 (score 1) vs 4 (score 1) tie -> lower id 4; 6 skipped (disconnected); 3 is score 2.
                    if (pick == null || pick.MachineId != 4) step30.Add("fallback tie-break/lower-id wrong");
                    HashSet<uint> up2 = new() { 1, 5, 3 };
                    NeighborConfig? pick2 = OpenBorders.Input.MonitorTopology.NearestConnectedNeighbor(grid, 1, id => up2.Contains(id));
                    if (pick2 == null || pick2.MachineId != 5) step30.Add("fallback nearest-connected wrong");
                    if (pick2 != null && pick2.Side != NeighborSide.Right) step30.Add("fallback landing side wrong");
                    if (OpenBorders.Input.MonitorTopology.NearestConnectedNeighbor(grid, 1, _ => false) != null)
                        step30.Add("fallback must be null when nothing is connected");
                }
                catch (Exception ex) { step30.Add("exception: " + ex.Message); }
                Console.WriteLine((step30.Count == 0 ? "PASS" : "FAIL")
                    + "  step30: void-edge fallback (half-plane nulls + nearest-connected selection + tie-break)");
                foreach (string s in step30) Console.WriteLine("      - " + s);
                failures.AddRange(step30.Select(s => "step30: " + s));
            }

            // ---- step31: direction-aware edge resolution (v2.6.2) - travel
            // direction must match the edge; moving AWAY never fires; zero
            // movement clamped at an edge keeps the legacy ambiguous fallback.
            {
                List<string> step31 = new();
                try
                {
                    // moving toward -> fires
                    if (OpenBorders.Input.MonitorTopology.EdgeSideForTravel(10, 0, true, false, false, false) != NeighborSide.Right)
                        step31.Add("dx>0 at right edge must fire Right");
                    if (OpenBorders.Input.MonitorTopology.EdgeSideForTravel(-10, 0, false, true, false, false) != NeighborSide.Left)
                        step31.Add("dx<0 at left edge must fire Left");
                    if (OpenBorders.Input.MonitorTopology.EdgeSideForTravel(0, 10, false, false, true, false) != NeighborSide.Down)
                        step31.Add("dy>0 at bottom edge must fire Down");
                    if (OpenBorders.Input.MonitorTopology.EdgeSideForTravel(0, -10, false, false, false, true) != NeighborSide.Up)
                        step31.Add("dy<0 at top edge must fire Up");
                    // moving AWAY -> must NOT fire (the v2.6.2 fix)
                    if (OpenBorders.Input.MonitorTopology.EdgeSideForTravel(-10, 0, true, false, false, false) != null)
                        step31.Add("dx<0 at right edge must NOT fire Right");
                    if (OpenBorders.Input.MonitorTopology.EdgeSideForTravel(10, 0, false, true, false, false) != null)
                        step31.Add("dx>0 at left edge must NOT fire Left");
                    if (OpenBorders.Input.MonitorTopology.EdgeSideForTravel(0, -10, false, false, true, false) != null)
                        step31.Add("dy<0 at bottom edge must NOT fire Down");
                    if (OpenBorders.Input.MonitorTopology.EdgeSideForTravel(0, 10, false, false, false, true) != null)
                        step31.Add("dy>0 at top edge must NOT fire Up");
                    // clamped at edge (zero movement) -> ambiguous fallback kept
                    if (OpenBorders.Input.MonitorTopology.EdgeSideForTravel(0, 0, false, true, false, false) != NeighborSide.Left)
                        step31.Add("dx==0 at left edge must fire Left (clamped)");
                    if (OpenBorders.Input.MonitorTopology.EdgeSideForTravel(0, 0, false, false, false, true) != null)
                        step31.Add("zero travel at top edge: horizontal branch wins (matches legacy)");
                    // diagonal: dominant axis decides
                    if (OpenBorders.Input.MonitorTopology.EdgeSideForTravel(20, 5, true, false, false, false) != NeighborSide.Right)
                        step31.Add("dominant-axis horizontal must fire Right");
                    if (OpenBorders.Input.MonitorTopology.EdgeSideForTravel(5, 20, false, false, true, false) != NeighborSide.Down)
                        step31.Add("dominant-axis vertical must fire Down");
                    // no edge hit -> null
                    if (OpenBorders.Input.MonitorTopology.EdgeSideForTravel(10, 0, false, false, false, false) != null)
                        step31.Add("no edge hit must be null");
                }
                catch (Exception ex) { step31.Add("exception: " + ex.Message); }
                Console.WriteLine((step31.Count == 0 ? "PASS" : "FAIL")
                    + "  step31: direction-aware edge resolution (toward fires / away never / clamped fallback)");
                foreach (string s in step31) Console.WriteLine("      - " + s);
                failures.AddRange(step31.Select(s => "step31: " + s));
            }

            // ---- step32: P1 regression (v2.6.3) - the grant/ack race that
            // produced MUTUALLY DRIVEN machines (every move/click/key mirrored
            // across the swarm). Two crossed grants must never leave both
            // sides driven, and the normal single handoff must keep working.
            {
                List<string> step32 = new();
                try
                {
                    // baseline: both free
                    if (sa.ControlledBy != 0) { sa.SelfTestTakeBack(); PumpUntil(() => sa.ControlledBy == 0, 3_000); }
                    if (sb.ControlledBy != 0) { sb.SelfTestTakeBack(); PumpUntil(() => sb.ControlledBy == 0, 3_000); }

                    // crossed grants: A offers focus right, B offers focus left, same instant
                    bool t1 = sa.SelfTestTriggerHandoff(NeighborSide.Right);
                    bool t2 = sb.SelfTestTriggerHandoff(NeighborSide.Left);
                    Pump(400);
                    bool mutual = sa.ControlledBy == 2 && sb.ControlledBy == 1;
                    if (mutual)
                        step32.Add($"MUTUALLY DRIVEN after crossed grants (sa.by={sa.ControlledBy}, sb.by={sb.ControlledBy}) - the mirroring bug");
                    Console.WriteLine($"DIAG step32: after race sa.ControlledBy={sa.ControlledBy} sb.ControlledBy={sb.ControlledBy} (t1={t1} t2={t2})");

                    // normal single handoff must still work after the fix
                    if (sa.ControlledBy != 0) { sa.SelfTestTakeBack(); PumpUntil(() => sa.ControlledBy == 0, 3_000); }
                    if (sb.ControlledBy != 0) { sb.SelfTestTakeBack(); PumpUntil(() => sb.ControlledBy == 0, 3_000); }
                    bool trig = sa.SelfTestTriggerHandoff(NeighborSide.Right);
                    bool ok = PumpUntil(() => sa.ControlledBy == 2 && sb.ControlledBy == 0, 5_000);
                    if (!trig || !ok)
                        step32.Add($"normal handoff broken by the fix (trig={trig}, sa.by={sa.ControlledBy}, sb.by={sb.ControlledBy})");

                    // leave both free for the shutdown steps
                    if (sa.ControlledBy != 0) { sa.SelfTestTakeBack(); PumpUntil(() => sa.ControlledBy == 0, 3_000); }
                }
                catch (Exception ex) { step32.Add("exception: " + ex.Message); }
                Console.WriteLine((step32.Count == 0 ? "PASS" : "FAIL")
                    + "  step32: crossed-grant race cannot produce mutually driven machines (v2.6.3 mirroring fix)");
                foreach (string s in step32) Console.WriteLine("      - " + s);
                failures.AddRange(step32.Select(s => "step32: " + s));

                // ---- step33: CONTINUOUS boundary sweep — the real OnLocalMouseMove
                // path with every guard live. This is the blind spot that let the
                // v2.6.20 storm through: every existing handoff test calls
                // SelfTestTriggerHandoff, which force-fires at an edge and CLEARS
                // debounce+suppress, so no test ever swept a cursor across an edge
                // the way a hand does. 33a = deliberate cross must fire; 33b = a
                // hand working the boundary must stay damped and never mutually
                // driven; 33c = the LEFT direction must cross too (the user's
                // "won't leave to the left" complaint). ----
                List<string> step33 = new();
                try
                {
                    Native.RECT d = Native.GetVirtualDesktopBounds();
                    int cy = (d.top + d.bottom) / 2;
                    int sbLandings = 0, saLandings = 0;
                    void WatchSB(MouseEvents ev, int a, int b) { if (ev == (MouseEvents.Move | MouseEvents.Absolute)) sbLandings++; }
                    void WatchSA(MouseEvents ev, int a, int b) { if (ev == (MouseEvents.Move | MouseEvents.Absolute)) saLandings++; }
                    sb.InjectedMouse += WatchSB;
                    sa.InjectedMouse += WatchSA;
                    void Free()
                    {
                        if (sa.ControlledBy != 0) { sa.SelfTestTakeBack(); PumpUntil(() => sa.ControlledBy == 0, 3_000); }
                        if (sb.ControlledBy != 0) { sb.SelfTestTakeBack(); PumpUntil(() => sb.ControlledBy == 0, 3_000); }
                    }
                    Free();

                    // 33a: deliberate continuous sweep, center -> right edge, crossing over.
                    int startX = (d.left + d.right) / 2;
                    for (int x = startX; x <= d.right - 1; x += 40) { sa.OnLocalMouseMove(x, cy); System.Threading.Thread.Sleep(8); }
                    sa.OnLocalMouseMove(d.right - 1, cy);
                    bool crossedR = PumpUntil(() => sa.ControlledBy == 2, 3_000);
                    if (!crossedR) step33.Add($"33a: deliberate RIGHT sweep never crossed (sa.ControlledBy={sa.ControlledBy}) — the 'won't cross' bug");

                    // 33b: hand works the boundary — push sb (now owner) back toward sa
                    // over and over. The grant-back window must damp it; never mutually driven.
                    int mutual = 0;
                    for (int i = 0; i < 6; i++)
                    {
                        for (int x = d.left + 240; x >= d.left + 1; x -= 40) { sb.OnLocalMouseMove(x, cy); System.Threading.Thread.Sleep(6); if (sa.ControlledBy != 0 && sb.ControlledBy != 0) mutual++; }
                        for (int x = d.left + 1; x <= d.left + 240; x += 40) { sb.OnLocalMouseMove(x, cy); System.Threading.Thread.Sleep(6); if (sa.ControlledBy != 0 && sb.ControlledBy != 0) mutual++; }
                    }
                    if (mutual > 0) step33.Add($"33b: mutually-driven state hit {mutual}x during boundary oscillation (mirroring bug)");

                    // 33c: deliberate LEFT sweep after the grant-back window expires —
                    // the direction the user says won't cross.
                    Free();
                    System.Threading.Thread.Sleep(800); // let the post-landing grant-back window lapse
                    for (int x = startX; x >= d.left + 1; x -= 40) { sb.OnLocalMouseMove(x, cy); System.Threading.Thread.Sleep(8); }
                    sb.OnLocalMouseMove(d.left + 1, cy);
                    bool crossedL = PumpUntil(() => sb.ControlledBy == 1, 3_000);
                    if (!crossedL) step33.Add($"33c: deliberate LEFT sweep never crossed (sb.ControlledBy={sb.ControlledBy}) — left-side 'won't cross' bug");

                    sb.InjectedMouse -= WatchSB;
                    sa.InjectedMouse -= WatchSA;
                    Free();
                    Console.WriteLine($"DIAG step33: crossedR={crossedR} crossedL={crossedL} sbLandings={sbLandings} saLandings={saLandings} mutual={mutual}");
                }
                catch (Exception ex) { step33.Add("exception: " + ex.Message); }
                Console.WriteLine((step33.Count == 0 ? "PASS" : "FAIL")
                    + "  step33: continuous boundary sweep (real move path: both directions cross, oscillation damped, no mutual drive)");
                foreach (string s in step33) Console.WriteLine("      - " + s);
                failures.AddRange(step33.Select(s => "step33: " + s));

                // ---- step34: 3-machine focus-chain storm probe. The user's live
                // topology is a 3-PC line: laptop(2) - ripper(1) - .109(3). step33's
                // 2-machine grid cannot reach the storm: it is a focus-hop feedback
                // loop between three machines, propagated by owner-took retargeting
                // (HandleOwnerTook re-aims every driven machine at the new owner with
                // no damping). This drives a hand working the whole desk — cross right
                // to machine 3, pull back so machine 3 chains home, cross left to
                // machine 2, pull back — sampling swarm state to see whether the flips
                // run away (the storm / mirroring) or settle. ----
                List<string> step34 = new();
                Session? m3a = null, m3b = null, m3c = null;
                try
                {
                    const int PA = 15220, PB = 15221, PC = 15222;
                    AppConfig M3(uint id, int port, params (uint nid, int gx, int nport)[] nbrs)
                    {
                        AppConfig cfg = new()
                        {
                            MachineId = id,
                            MachineName = "M3-" + id,
                            Port = port,
                            Key = "***",
                            ShareClipboard = false,
                            FirstRun = false,
                        };
                        foreach (var (nid, gx, nport) in nbrs)
                            cfg.Neighbors.Add(new NeighborConfig { MachineId = nid, Name = "M3-" + nid, Host = "127.0.0.1", Port = (uint)nport, GridX = gx, GridY = 0 });
                        cfg.SavePathOverride = TestConfigPath("m3-" + id);
                        return cfg;
                    }
                    // ripper(1) hub: laptop(2) left, .109(3) right — same relative fixture
                    // convention as the 2-machine pair (SelfGrid stays (0,0)).
                    m3a = new Session(M3(1, PA, (2, -1, PB), (3, 1, PC)));
                    m3b = new Session(M3(2, PB, (1, 1, PA)));
                    m3c = new Session(M3(3, PC, (1, -1, PA)));
                    m3a.Start(installInputHooks: false);
                    m3b.Start(installInputHooks: false);
                    m3c.Start(installInputHooks: false);
                    m3a.SetClipboardPolling(false); m3b.SetClipboardPolling(false); m3c.SetClipboardPolling(false);

                    bool links = PumpUntil(() =>
                        m3a.IsNeighborConnected(2) && m3a.IsNeighborConnected(3) &&
                        m3b.IsNeighborConnected(1) && m3c.IsNeighborConnected(1), 15_000);
                    if (!links)
                        step34.Add($"3-machine links never came up (a2={m3a.IsNeighborConnected(2)} a3={m3a.IsNeighborConnected(3)} b1={m3b.IsNeighborConnected(1)} c1={m3c.IsNeighborConnected(1)})");

                    int landA = 0, landB = 0, landC = 0;
                    void WA(MouseEvents e, int x, int y) { if (e == (MouseEvents.Move | MouseEvents.Absolute)) landA++; }
                    void WB(MouseEvents e, int x, int y) { if (e == (MouseEvents.Move | MouseEvents.Absolute)) landB++; }
                    void WC(MouseEvents e, int x, int y) { if (e == (MouseEvents.Move | MouseEvents.Absolute)) landC++; }
                    m3a.InjectedMouse += WA; m3b.InjectedMouse += WB; m3c.InjectedMouse += WC;

                    int flips = 0, mutual = 0;
                    uint prevA = 0, prevB = 0, prevC = 0;
                    bool sampled = false;
                    void Sample()
                    {
                        uint a = m3a.ControlledBy, b = m3b.ControlledBy, c = m3c.ControlledBy;
                        if (sampled)
                        {
                            if (a != prevA) flips++;
                            if (b != prevB) flips++;
                            if (c != prevC) flips++;
                        }
                        // invalid focus state (mirroring / double-drive): mutual drive
                        // (X controlled by Y AND Y controlled by X) or two machines
                        // sharing one non-zero driver — either means two live cursors.
                        bool bad = (a == 2 && b == 1) || (a == 3 && c == 1) || (b == 3 && c == 2)
                            || (a != 0 && a == b) || (a != 0 && a == c) || (b != 0 && b == c);
                        if (bad) mutual++;
                        prevA = a; prevB = b; prevC = c; sampled = true;
                    }

                    if (links)
                    {
                        Native.RECT d = Native.GetVirtualDesktopBounds();
                        int cy = (d.top + d.bottom) / 2;
                        int startX = (d.left + d.right) / 2;

                        // Stress BOTH handoff directions on the 3-machine line: each
                        // round reclaims to free, crosses RIGHT to machine 3, reclaims,
                        // crosses LEFT to machine 2, reclaims. Sampling throughout watches
                        // for runaway flips / mutual drive. (The earlier pull-back variant
                        // leaned on SelfTestSyntheticMove to fire the chain, which never
                        // landed — so cross-left never ran; reclaim is the reliable reset.)
                        void Reset() { if (m3a.ControlledBy != 0) { m3a.SelfTestTakeBack(); PumpUntil(() => m3a.ControlledBy == 0, 2_000); } Sample(); }
                        for (int round = 0; round < 4; round++)
                        {
                            Reset();
                            for (int x = startX; x <= d.right - 1; x += 40) { m3a.OnLocalMouseMove(x, cy); Sample(); Thread.Sleep(6); }
                            m3a.OnLocalMouseMove(d.right - 1, cy);
                            PumpUntil(() => m3a.ControlledBy == 3, 1_500); Sample();
                            Reset();
                            for (int x = startX; x >= d.left + 1; x -= 40) { m3a.OnLocalMouseMove(x, cy); Sample(); Thread.Sleep(6); }
                            m3a.OnLocalMouseMove(d.left + 1, cy);
                            PumpUntil(() => m3a.ControlledBy == 2, 1_500); Sample();
                            Reset();
                        }

                        // let any in-flight churn settle, then count residual flips
                        for (int i = 0; i < 20; i++) { Sample(); Thread.Sleep(25); }

                        if (mutual > 0) step34.Add($"mutually-driven state hit {mutual}x during 3-machine churn (mirroring bug)");
                        Console.WriteLine($"DIAG step34: flips={flips} mutual={mutual} landA={landA} landB={landB} landC={landC} final a={m3a.ControlledBy} b={m3b.ControlledBy} c={m3c.ControlledBy}");
                    }
                }
                catch (Exception ex) { step34.Add("exception: " + ex.Message); }
                finally
                {
                    try { m3a?.Stop(); } catch { }
                    try { m3b?.Stop(); } catch { }
                    try { m3c?.Stop(); } catch { }
                }
                Console.WriteLine((step34.Count == 0 ? "PASS" : "FAIL")
                    + "  step34: 3-machine churn cannot produce mutually driven machines (focus-chain storm probe)");
                foreach (string s in step34) Console.WriteLine("      - " + s);
                failures.AddRange(step34.Select(s => "step34: " + s));

                // ---- step35: park-hide ENFORCEMENT mechanism (v2.6.22). The bug
                // this guards: the originator's parked cursor stayed VISIBLE and
                // "mirrored the hand on two screens" because the ShowCursor counter
                // is shared system-wide — one external ShowCursor(true) (browsers /
                // Electron / games) reveals it and nothing re-hid it. step2b can't
                // assert this on the shared screen (A hides + B shows the same
                // counter), so isolate the mechanism on a free machine (sa/sb are
                // back to Owner here => no enforcement-timer interference):
                //   ParkCursor hides -> external ShowCursor(true) reveals ->
                //   EnsureCursorHidden (the timer's re-assert) hides again. ----
                List<string> step35 = new();
                try
                {
                    int Peek()
                    {
                        int r = Native.ShowCursor(false);   // C -> C-1, returns C-1
                        Native.ShowCursor(true);            // restore (net zero)
                        return r + 1;                       // original counter value
                    }
                    Native.GetCursorPos(out Native.POINT savedPt);
                    for (int i = 0; i < 3; i++) Native.ShowCursor(true);  // known-visible baseline
                    InputHooks.ParkCursor();                                 // force-hide + center
                    int afterPark = Peek();
                    for (int i = 0; i < 3; i++) Native.ShowCursor(true);    // external app re-shows
                    int afterReshow = Peek();
                    InputHooks.EnsureCursorHidden();                         // enforcement re-assert
                    int afterEnforce = Peek();
                    Native.SetCursorPos(savedPt.x, savedPt.y);              // restore position
                    for (int i = 0; i < 3; i++) Native.ShowCursor(true);    // leave it visible
                    if (afterPark >= 0) step35.Add($"ParkCursor left the cursor VISIBLE (counter={afterPark})");
                    if (afterReshow < 0) step35.Add($"external ShowCursor(true) failed to reveal (probe anomaly, counter={afterReshow})");
                    if (afterEnforce >= 0) step35.Add($"EnsureCursorHidden did not re-hide (counter={afterEnforce}) — this is the mirroring bug");
                }
                catch (Exception ex) { step35.Add("exception: " + ex.Message); }
                Console.WriteLine((step35.Count == 0 ? "PASS" : "FAIL")
                    + "  step35: park-hide enforcement (ParkCursor hides, external re-show reveals, EnsureCursorHidden re-hides)");
                foreach (string s in step35) Console.WriteLine("      - " + s);
                failures.AddRange(step35.Select(s => "step35: " + s));
            }
        }
        catch (Exception ex)
        {
            failures.Add("exception: " + ex);
            Console.WriteLine("EXCEPTION: " + ex);
        }
        finally
        {
            sa.Stop();
            sb.Stop();
            try { while (Native.ShowCursor(true) < 0) { } } catch { } // force-show: cursor definitely visible again
        }

        Console.WriteLine();
        if (failures.Count == 0)
        {
            Console.WriteLine("SELF-TEST: ALL STEPS PASSED");
            return 0;
        }
        Console.WriteLine("SELF-TEST: FAILURES:");
        foreach (string f in failures) Console.WriteLine("  - " + f);
        return 1;
    }

    /// <summary>step22 helper: one authed agent call over loopback TCP.
    /// Returns (authResponse, callResponse) as raw JSON lines; a peer that
    /// hangs up after a failed auth yields an empty call response.</summary>
    private static (string, string) AgentAuthedCall(int port, string token, string callLine)
    {
        System.Net.Sockets.TcpClient c = new System.Net.Sockets.TcpClient();
        c.Connect(System.Net.IPAddress.Loopback, port);
        c.ReceiveTimeout = 15000;
        System.IO.Stream s = c.GetStream();
        using System.IO.StreamWriter w = new(s, System.Text.Encoding.UTF8) { AutoFlush = true };
        using System.IO.StreamReader r = new(s, System.Text.Encoding.UTF8);
        w.WriteLine("{\"method\":\"auth\",\"token\":\"" + token + "\"}");
        string authResp = r.ReadLine() ?? "";
        string callResp = "";
        try
        {
            w.WriteLine(callLine);
            callResp = r.ReadLine() ?? "";
        }
        catch { /* server closed after auth failure - expected for the reject test */ }
        return (authResp, callResp);
    }

    private static AppConfig MakeConfig(uint id, string name, int port, uint neighborId, string neighborName, int neighborPort, NeighborSide side)
    {
        (int gx, int gy) = NeighborConfig.CellForSide(side);
        AppConfig cfg = new()
        {
            MachineId = id,
            MachineName = name,
            Port = port,
            Key = "***",
            ShareClipboard = true,
            FirstRun = false,
            Neighbors =
            {
                new NeighborConfig { GridX = gx, GridY = gy, MachineId = neighborId, Host = "127.0.0.1", Name = neighborName, Port = (uint)neighborPort },
            },
        };
        cfg.SavePathOverride = TestConfigPath($"cfg-{id}");
        return cfg;
    }

    /// <summary>Self-test configs save HERE (temp dir), never to the real
    /// %APPDATA%\OpenBorders\config.json — a pairing self-test once clobbered
    /// the user's real config with test data. Non-negotiable for every
    /// AppConfig the self-test creates.</summary>
    private static string TestConfigPath(string name)
    {
        string dir = System.IO.Path.GetTempPath();
        dir = System.IO.Path.Combine(dir, "openborders-selftest");
        Directory.CreateDirectory(dir);
        return System.IO.Path.Combine(dir, name + ".json");
    }

    private static ulong ClipboardHash(string text)
    {
        byte[] hash = System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.Unicode.GetBytes(text));
        return System.BitConverter.ToUInt64(hash, 0);
    }

    /// <summary>Pump messages until condition or timeout; returns condition result.</summary>
    private static bool PumpUntil(Func<bool> condition, int timeoutMs)
    {
        Stopwatch sw = Stopwatch.StartNew();
        while (!condition() && sw.ElapsedMilliseconds < timeoutMs)
        {
            Application.DoEvents();
            Thread.Sleep(25);
        }
        return condition();
    }

    private static void Pump(int ms)
    {
        Stopwatch sw = Stopwatch.StartNew();
        while (sw.ElapsedMilliseconds < ms)
        {
            Application.DoEvents();
            Thread.Sleep(15);
        }
    }
}

/// <summary>Self-test-only fake MttVDD export tap: creates the real named
/// section + event (Global\OpenBorders.FrameExport.N / .Ready.N) and streams
/// animated OBEX frames into them, so step21 can exercise the full reader →
/// screen-server → viewer path without a driver installed. TryCreate returns
/// null when the instance is already taken (a real driver owns it) — the step
/// then SKIPs.</summary>
file sealed class FakeExportProducer : IDisposable
{
    // Session-local names: a non-elevated process cannot create Global\
    // sections (err 5). step21 points FrameExportReader at these too.
    public const string TestSecPrefix = @"Local\OpenBorders.FrameExport.Test.";
    public const string TestEventPrefix = @"Local\OpenBorders.FrameExport.Test.Ready.";
    public static int LastError;

    const uint PageReadWrite = 0x04;
    const uint FileMapWrite = 0x02;
    const uint ErrorAlreadyExists = 183;
    const uint ObexMagic = 0x5845424F;

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    static extern IntPtr CreateFileMappingW(IntPtr file, IntPtr attrs, uint protect, uint maxHigh, uint maxLow, string name);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    static extern IntPtr CreateEventW(IntPtr attrs, bool manualReset, bool initialState, string name);

    [DllImport("kernel32.dll")]
    static extern IntPtr MapViewOfFile(IntPtr mapping, uint access, uint offsetHigh, uint offsetLow, UIntPtr numberOfBytes);

    [DllImport("kernel32.dll")]
    static extern bool UnmapViewOfFile(IntPtr address);

    [DllImport("kernel32.dll")]
    static extern bool CloseHandle(IntPtr handle);

    [DllImport("kernel32.dll")]
    static extern bool SetEvent(IntPtr handle);

    readonly IntPtr _section, _event, _view;
    readonly byte[] _frame;
    Thread? _thread;
    volatile bool _stop;

    FakeExportProducer(IntPtr section, IntPtr eventHandle, IntPtr view, int width, int height)
    {
        _section = section;
        _event = eventHandle;
        _view = view;
        _frame = new byte[64 + width * height * 4];
        Width = width;
        Height = height;
    }

    public int Width { get; }
    public int Height { get; }

    public static FakeExportProducer? TryCreate(int index, int width, int height)
    {
        LastError = 0;
        IntPtr sec = CreateFileMappingW(new IntPtr(-1), IntPtr.Zero, PageReadWrite, 0,
            (uint)(64 + width * height * 4), TestSecPrefix + index);
        if (sec == IntPtr.Zero) { LastError = Marshal.GetLastWin32Error(); return null; }
        int gle = Marshal.GetLastWin32Error();
        if (gle == ErrorAlreadyExists) { LastError = gle; CloseHandle(sec); return null; }
        IntPtr ev = CreateEventW(IntPtr.Zero, false, false, TestEventPrefix + index);
        if (ev == IntPtr.Zero) { LastError = Marshal.GetLastWin32Error(); CloseHandle(sec); return null; }
        IntPtr view = MapViewOfFile(sec, FileMapWrite, 0, 0, UIntPtr.Zero);
        if (view == IntPtr.Zero) { LastError = Marshal.GetLastWin32Error(); CloseHandle(ev); CloseHandle(sec); return null; }
        return new FakeExportProducer(sec, ev, view, width, height);
    }

    public void Start()
    {
        _thread = new Thread(Loop) { IsBackground = true, Name = "FakeExportProducer" };
        _thread.Start();
    }

    void Loop()
    {
        int f = 0;
        while (!_stop)
        {
            int t = f * 8;
            // OBEX header (mirrors MttVDD ObexFrameHeader, little-endian).
            Array.Clear(_frame, 0, 64);
            BitConverter.GetBytes(ObexMagic).CopyTo(_frame, 0);
            BitConverter.GetBytes((uint)1).CopyTo(_frame, 4);
            BitConverter.GetBytes((uint)Width).CopyTo(_frame, 8);
            BitConverter.GetBytes((uint)Height).CopyTo(_frame, 12);
            BitConverter.GetBytes((uint)87).CopyTo(_frame, 16);           // B8G8R8A8_UNORM
            BitConverter.GetBytes((uint)(Width * 4)).CopyTo(_frame, 20);  // stride
            BitConverter.GetBytes((ulong)f).CopyTo(_frame, 24);
            BitConverter.GetBytes((ulong)Environment.TickCount64).CopyTo(_frame, 32);
            BitConverter.GetBytes((ulong)64).CopyTo(_frame, 40);
            BitConverter.GetBytes((uint)(Width * Height * 4)).CopyTo(_frame, 48);
            BitConverter.GetBytes((uint)0).CopyTo(_frame, 52);
            // Payload: scrolling gradient + fast white sweep bar — motion stays
            // obvious between JPEG-decoded frames.
            int bar = (f * 16) % (Width + 96) - 48;
            int o = 64;
            for (int y = 0; y < Height; y++)
                for (int x = 0; x < Width; x++)
                {
                    byte b = (byte)((x * 3 + t) & 0xFF);
                    byte g = (byte)((y * 5 + t * 2) & 0xFF);
                    byte r = (byte)((x + y * 2 + t * 3) & 0xFF);
                    if (x >= bar && x < bar + 48) { b = 255; g = 255; r = 255; }
                    _frame[o++] = b;
                    _frame[o++] = g;
                    _frame[o++] = r;
                    _frame[o++] = 255;
                }
            Marshal.Copy(_frame, 0, _view, _frame.Length);
            SetEvent(_event);
            f++;
            Thread.Sleep(40); // ~25 fps
        }
    }

    public void Dispose()
    {
        _stop = true;
        try { _thread?.Join(1000); } catch { }
        UnmapViewOfFile(_view);
        CloseHandle(_event);
        CloseHandle(_section);
    }
}