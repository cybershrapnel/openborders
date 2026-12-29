using System.Diagnostics;
using OpenBorders.Core;
using OpenBorders.Input;
using OpenBorders.Protocol;

namespace OpenBorders;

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
            sa.Start(installInputHooks: false);
            sb.Start(installInputHooks: false);
            // Both sessions share one real system clipboard, so the poll loop
            // would clobber synthetic pushes with real-clipboard reads —
            // disable polling; SelfTestPush drives the announce path instead.
            sa.SetClipboardPolling(false);
            sb.SetClipboardPolling(false);

            // ---- Step 1: links come up ----
            if (!PumpUntil(() => sa.IsNeighborConnected(2) && sb.IsNeighborConnected(1), 15_000))
                failures.Add("step1: links never came up");

            if (failures.Count == 0)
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
                    else Console.WriteLine("PASS  step2b: A parked its cursor (hidden, centered) after handoff");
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
            }
            else
            {
                Console.WriteLine("FAIL  step1: links never came up — cannot continue");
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
            try { Native.ShowCursor(true); } catch { } // make sure the cursor is visible again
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

    private static AppConfig MakeConfig(uint id, string name, int port, uint neighborId, string neighborName, int neighborPort, NeighborSide side) => new()
    {
        MachineId = id,
        MachineName = name,
        Port = port,
        Key = Key,
        ShareClipboard = true,
        FirstRun = false,
        Neighbors =
        {
            new NeighborConfig { Side = side, MachineId = neighborId, Host = "127.0.0.1", Name = neighborName, Port = (uint)neighborPort },
        },
    };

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