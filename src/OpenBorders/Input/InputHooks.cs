using System.Runtime.InteropServices;
using OpenBorders.Protocol;

namespace OpenBorders.Input;

/// <summary>
/// Who owns input right now, from this machine's point of view.
/// Session computes it; the hooks consult it to decide
/// pass-through vs suppress-and-forward.
/// </summary>
public enum FocusMode
{
    Owner,    // this machine holds input focus; local input is native
    Driven,   // a peer holds focus; local input is suppressed and forwarded
    AllHost,  // ALL mode: input stays local + broadcast copies to all peers
    AllPeer,  // legacy alias: ALL mode is now uniform (Session reports AllHost)
}

/// <summary>Callbacks the hooks use to talk to the session brain.</summary>
public interface IInputSink
{
    FocusMode FocusMode { get; }

    /// <summary>Local mouse move while we own focus — used for edge detection.</summary>
    void OnLocalMouseMove(int x, int y);

    /// <summary>A local mouse event to forward to the focus owner (or broadcast
    /// in ALL mode). Local suppression already happened in the hook.
    /// cursorX/cursorY = the local cursor position at event time: the session
    /// turns moves into relative deltas (driven mode) or normalized absolute
    /// coordinates (ALL mode).</summary>
    void OnMouseEventForward(MouseEvents ev, int wheelData, int cursorX, int cursorY);

    /// <summary>A local physical mouse MOVE while this machine is DRIVEN.
    /// Moves pass through the hook (the hidden parked cursor follows the
    /// physical mouse so deltas stay real); the session reclaims focus when
    /// the cursor reaches a desktop edge — the physical mouse ALWAYS
    /// overrides remote control. Returns true when focus was reclaimed and
    /// the event should pass through natively.</summary>
    bool OnDrivenMouseMove(int x, int y);

    /// <summary>A local key event to forward to the focus owner (or broadcast).</summary>
    void OnKeyEventForward(ushort vk, ushort scan, byte keyFlags);

    /// <summary>A hotkey was recognized. param: neighbor slot for SwitchToNeighbor.</summary>
    void OnHotkey(HotkeyAction action, int param);
}

public enum HotkeyAction
{
    None = 0,
    SwitchToNeighbor,   // param = neighbor slot 0..3 (Ctrl+Alt+F1..F4)
    ToggleAllMode,      // quadruple-Ctrl tap
    ToggleSettings,     // Ctrl+Alt+S
    Quit,               // Ctrl+Alt+Q
    TakeBackAndLock,    // Win+L while driven: regain focus, then lock locally
    ToggleFocusLock,    // Ctrl+Alt+L: lock focus to this PC (or unlock)
    CycleFocusLock,     // Ctrl+Alt+Shift+L: move the lock to the next machine
}

/// <summary>
/// Global low-level hooks: capture real user input for forwarding, detect
/// screen edges for focus handoff, and recognize hotkeys.
///
/// Design notes (vs. the original MWB — see docs/RE-FINDINGS.md):
///  * Our own injected events are tagged with dwExtraInfo = "OBMK" and are
///    always passed through without processing (no echo, no self-edge-trigger).
///  * When this machine is DRIVEN, its cursor is parked (hidden, moved to the
///    desktop center). Moves are NOT suppressed — the hidden cursor follows
///    the physical mouse so hook positions yield real deltas; suppressing them
///    froze every delta at zero (the driven mouse moved nothing). Buttons and
///    wheel ARE suppressed and forwarded. Pushing the hidden cursor to a
///    desktop edge reclaims focus locally (physical-mouse override), and the
///    session's watchdog reclaims focus from a driver that goes silent.
///  * Skip-processing windows cover SetCursorPos side effects (SetCursorPos
///    events carry no marker).
/// </summary>
public static class InputHooks
{
    private static IntPtr _mouseHook = IntPtr.Zero;
    private static IntPtr _keyHook = IntPtr.Zero;
    private static IInputSink? _sink;

    // Keep-alive: the hook proc delegate must not be collected.
    private static Native.LowLevelMouseProc? _mouseProc;
    private static Native.LowLevelKeyboardProc? _keyProc;

    private static long _skipMouseUntilTicks;
    private static readonly object _hotkeyLock = new();
    private static int _ctrlTapCount;
    private static long _lastCtrlTapMs;

    public static bool IsInstalled => _mouseHook != IntPtr.Zero || _keyHook != IntPtr.Zero;

    public static void Install(IInputSink sink)
    {
        _sink = sink;
        _mouseProc = MouseHookProc;
        _keyProc = KeyHookProc;
        // hMod=0, threadId=0 => global WH_MOUSE_LL / WH_KEYBOARD_LL on this
        // thread's message pump (must be called on the UI thread).
        _mouseHook = Native.SetWindowsHookEx(Native.WH_MOUSE_LL, _mouseProc, IntPtr.Zero, 0);
        _keyHook = Native.SetWindowsHookEx(Native.WH_KEYBOARD_LL, _keyProc, IntPtr.Zero, 0);
        if (_mouseHook == IntPtr.Zero || _keyHook == IntPtr.Zero)
            throw new InvalidOperationException("failed to install input hooks (error " +
                Marshal.GetLastWin32Error() + ")");
    }

    public static void Uninstall()
    {
        if (_mouseHook != IntPtr.Zero) { Native.UnhookWindowsHookEx(_mouseHook); _mouseHook = IntPtr.Zero; }
        if (_keyHook != IntPtr.Zero) { Native.UnhookWindowsHookEx(_keyHook); _keyHook = IntPtr.Zero; }
    }

    /// <summary>Skip our own processing of mouse events for a short window —
    /// used around SetCursorPos/ShowCursor side effects that carry no marker.</summary>
    public static void SkipMouseProcessing(int milliseconds)
    {
        Interlocked.Exchange(ref _skipMouseUntilTicks,
            DateTime.UtcNow.Ticks + TimeSpan.FromMilliseconds(milliseconds).Ticks);
    }

    private static bool IsOurEvent(UIntPtr extraInfo) =>
        (uint)extraInfo.ToUInt64() == Injector.MarkerValue;

    private static bool InSkipWindow => DateTime.UtcNow.Ticks < Interlocked.Read(ref _skipMouseUntilTicks);

    // ------------------------------------------------------------------
    // Mouse hook
    // ------------------------------------------------------------------
    private static IntPtr MouseHookProc(int nCode, IntPtr wParam, IntPtr lParam)
    {
        if (nCode != Native.HC_ACTION || _sink == null)
            return Native.CallNextHookEx(_mouseHook, nCode, wParam, lParam);

        Native.MSLLHOOKSTRUCT info = Marshal.PtrToStructure<Native.MSLLHOOKSTRUCT>(lParam);

        // Our own injected input: let the OS deliver it, do nothing else.
        if (IsOurEvent(info.dwExtraInfo) || InSkipWindow)
            return Native.CallNextHookEx(_mouseHook, nCode, wParam, lParam);

        FocusMode mode = _sink.FocusMode;
        int wm = (int)wParam;

        // High word of mouseData = signed wheel delta (±120/notch) or X button #.
        int data = unchecked((short)((info.mouseData >> 16) & 0xFFFF));

        switch (mode)
        {
            case FocusMode.Owner:
                if (wm == 0x200) // WM_MOUSEMOVE: edge detection
                    _sink.OnLocalMouseMove(info.pt.x, info.pt.y);
                return Native.CallNextHookEx(_mouseHook, nCode, wParam, lParam);

            case FocusMode.AllHost:
            case FocusMode.AllPeer:
                // ALL mode (uniform, MWB semantics): everything stays local
                // AND a copy goes to every peer. No suppression on any machine.
                // (AllPeer is kept as a defensive alias — Session.FocusMode now
                // reports AllHost for everyone while ALL mode is on.)
                if (wm == 0x200)
                    _sink.OnLocalMouseMove(info.pt.x, info.pt.y); // no-op edge-wise in ALL mode
                _sink.OnMouseEventForward(WmToMouseEvents(wm), data, info.pt.x, info.pt.y);
                return Native.CallNextHookEx(_mouseHook, nCode, wParam, lParam);

            case FocusMode.Driven:
                // Moves PASS THROUGH: the hidden parked cursor follows the
                // physical mouse, so hook positions yield real deltas. (The
                // old blanket suppression froze the cursor at the park point:
                // every delta computed to zero and the driven machine's mouse
                // moved nothing on the peer — the 2026-12-31 "cursor stuck in
                // place, local mouse dead" trap.) If the session reclaims
                // focus at a desktop edge (physical override), the move also
                // passes through natively; OnMouseEventForward is a no-op then.
                if (wm == 0x200)
                {
                    _sink.OnDrivenMouseMove(info.pt.x, info.pt.y);
                    _sink.OnMouseEventForward(MouseEvents.Move, 0, info.pt.x, info.pt.y);
                    return Native.CallNextHookEx(_mouseHook, nCode, wParam, lParam);
                }
                // Buttons and wheel: suppress locally; forward to the owner.
                _sink.OnMouseEventForward(WmToMouseEvents(wm), data, info.pt.x, info.pt.y);
                return (IntPtr)1;
        }
        return Native.CallNextHookEx(_mouseHook, nCode, wParam, lParam);
    }

    /// <summary>Map WM_MOUSE* hook codes to our wire event codes.</summary>
    public static MouseEvents WmToMouseEvents(int wm) => wm switch
    {
        0x200 => MouseEvents.Move,
        0x201 => MouseEvents.LeftDown,
        0x202 => MouseEvents.LeftUp,
        0x204 => MouseEvents.RightDown,
        0x205 => MouseEvents.RightUp,
        0x207 => MouseEvents.MiddleDown,
        0x208 => MouseEvents.MiddleUp,
        0x20A => MouseEvents.Wheel,
        0x20B => MouseEvents.XDown,
        0x20C => MouseEvents.XUp,
        _ => MouseEvents.None,
    };

    // ------------------------------------------------------------------
    // Keyboard hook + hotkeys
    // ------------------------------------------------------------------
    private static IntPtr KeyHookProc(int nCode, IntPtr wParam, IntPtr lParam)
    {
        if (nCode != Native.HC_ACTION || _sink == null)
            return Native.CallNextHookEx(_keyHook, nCode, wParam, lParam);

        Native.KBDLLHOOKSTRUCT info = Marshal.PtrToStructure<Native.KBDLLHOOKSTRUCT>(lParam);

        if (IsOurEvent(info.dwExtraInfo))
            return Native.CallNextHookEx(_keyHook, nCode, wParam, lParam);

        int wm = (int)wParam;
        bool isDown = wm is Native.WM_KEYDOWN or Native.WM_SYSKEYDOWN;
        bool isUp = wm is Native.WM_KEYUP or Native.WM_SYSKEYUP;
        bool isSys = wm is Native.WM_SYSKEYDOWN or Native.WM_SYSKEYUP;
        ushort vk = (ushort)info.vkCode;
        byte flags = 0;
        if (isUp) flags |= 1;
        if (isSys || ((info.flags & 0x01) != 0)) flags |= 2; // extended

        // Hotkeys are evaluated on the machine the user is physically typing
        // on, regardless of who owns focus (same as the original).
        HotkeyAction hotkey = EvaluateHotkeys(vk, isDown);
        if (hotkey != HotkeyAction.None)
        {
            _sink.OnHotkey(hotkey, hotkey == HotkeyAction.SwitchToNeighbor ? vk - 0x70 : 0);
            if (hotkey == HotkeyAction.TakeBackAndLock && _sink.FocusMode == FocusMode.Owner)
                return Native.CallNextHookEx(_keyHook, nCode, wParam, lParam); // let Win+L lock natively
            return (IntPtr)1; // consume the hotkey itself
        }

        // Ctrl×4 bookkeeping happens inside EvaluateHotkeys.
        switch (_sink.FocusMode)
        {
            case FocusMode.Owner:
                return Native.CallNextHookEx(_keyHook, nCode, wParam, lParam);

            case FocusMode.AllHost:
            case FocusMode.AllPeer:
                // ALL mode: forward BOTH down and up events. (Up events used to
                // be dropped for the host — stuck keys on every peer, the exact
                // bug class the original MWB suffers from; see RE-FINDINGS §7.)
                _sink.OnKeyEventForward(vk, (ushort)info.scanCode, flags);
                return Native.CallNextHookEx(_keyHook, nCode, wParam, lParam);

            case FocusMode.Driven:
                if (isDown || isUp)
                    _sink.OnKeyEventForward(vk, (ushort)info.scanCode, flags);
                return (IntPtr)1; // suppress locally
        }
        return Native.CallNextHookEx(_keyHook, nCode, wParam, lParam);
    }

    /// <summary>
    /// Hotkey table. Returns the action for key-down events; tracks the
    /// quadruple-Ctrl tap state. Keys: any modifier combination is checked
    /// with GetAsyncKeyState so order doesn't matter.
    /// </summary>
    private static HotkeyAction EvaluateHotkeys(ushort vk, bool isDown)
    {
        lock (_hotkeyLock)
        {
            long now = DateTime.UtcNow.Ticks / TimeSpan.TicksPerMillisecond;

            // Quadruple-Ctrl tap toggles ALL mode (any key resets the count).
            if (vk == 0x11 && isDown) // VK_CONTROL
            {
                _ctrlTapCount = (now - _lastCtrlTapMs <= 700) ? _ctrlTapCount + 1 : 1;
                _lastCtrlTapMs = now;
                if (_ctrlTapCount >= 4)
                {
                    _ctrlTapCount = 0;
                    return HotkeyAction.ToggleAllMode;
                }
                return HotkeyAction.None;
            }
            if (vk is not (0xA0 or 0xA1 or 0xA2 or 0xA3)) // ignore plain modifier taps for reset purposes
                _ctrlTapCount = 0;

            if (!isDown) return HotkeyAction.None;

            bool ctrl = (Native.GetAsyncKeyState(0x11) & 0x8000) != 0;
            bool alt = (Native.GetAsyncKeyState(0x12) & 0x8000) != 0;
            bool win = (Native.GetAsyncKeyState(0x5B) & 0x8000) != 0 || (Native.GetAsyncKeyState(0x5C) & 0x8000) != 0;
            bool shift = (Native.GetAsyncKeyState(0x10) & 0x8000) != 0;

            if (ctrl && alt && shift && vk == 0x4C) // Ctrl+Alt+Shift+L: cycle lock target
                return HotkeyAction.CycleFocusLock;
            if (ctrl && alt && !shift && vk == 0x4C) // Ctrl+Alt+L: lock here / unlock
                return HotkeyAction.ToggleFocusLock;
            if (ctrl && alt && vk is >= 0x70 and <= 0x73) // Ctrl+Alt+F1..F4
                return HotkeyAction.SwitchToNeighbor;
            if (ctrl && alt && vk == 0x53) // Ctrl+Alt+S: settings
                return HotkeyAction.ToggleSettings;
            if (ctrl && alt && vk == 0x51) // Ctrl+Alt+Q: quit
                return HotkeyAction.Quit;
            if (win && vk == 0x4C && !ctrl && !alt) // Win+L
                return HotkeyAction.TakeBackAndLock;

            return HotkeyAction.None;
        }
    }

    // ------------------------------------------------------------------
    // Cursor parking (used when this machine becomes the driven one)
    // ------------------------------------------------------------------

    /// <summary>
    /// Hide the local cursor and park it at the desktop center.
    /// Why: while driven, our forwarded movement comes from hook deltas
    /// (pt - lastPt). A cursor clamped at a screen edge reports zero delta
    /// forever; a cursor parked mid-screen keeps reporting real movement.
    /// The cursor is hidden so the teleport is invisible.
    /// </summary>
    public static void ParkCursor()
    {
        SkipMouseProcessing(300);
        // v2.6.23: the REAL hide. The ShowCursor counter is per-process here and
        // never reaches the drawn cursor, so blank the system cursor images
        // (session-wide, counter-independent). Keep the ShowCursor decrement too
        // (harmless; helps in any context where the counter does apply).
        Native.BlankSystemCursors();
        while (Native.ShowCursor(false) >= 0) { }
        Native.RECT d = Native.GetVirtualDesktopBounds();
        Native.SetCursorPos((d.left + d.right) / 2, (d.top + d.bottom) / 2);
    }

    /// <summary>v2.6.22: drift-free re-assert of the park hide. The ShowCursor
    /// counter is SHARED system-wide: ANY app calling ShowCursor(true) once
    /// (browsers, Electron apps, games — they routinely ensure cursor visibility)
    /// flips the parked cursor back to VISIBLE at the park point, where it then
    /// tracks the physical hand (moves pass through the hook for real deltas) —
    /// the "originator's mouse mirrors the hand on two screens" bug. Call this
    /// periodically while parked (Session's enforcement timer). Net-zero probe
    /// first: no counter drift when already hidden; force-hide only when the
    /// counter says visible.</summary>
    public static void EnsureCursorHidden()
    {
        int ret = Native.ShowCursor(false);  // C -> C-1, returns C-1
        Native.ShowCursor(true);             // C-1 -> C (restored, net zero)
        if (ret >= -1)                       // original C >= 0 => visible
            while (Native.ShowCursor(false) >= 0) { }
    }

    /// <summary>Restore the cursor after regaining focus. The caller then
    /// injects the landing position; until then the cursor stays wherever
    /// it was parked (hidden until ShowCursor(true) here).</summary>
    public static void UnparkCursor()
    {
        SkipMouseProcessing(300);
        // v2.6.23: restore the real (blanked) system cursors, plus the ShowCursor
        // counter in case any context still honours it.
        Native.RestoreSystemCursors();
        while (Native.ShowCursor(true) < 0) { }
    }
}