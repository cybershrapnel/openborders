using System.Runtime.InteropServices;

namespace OpenBorders.Input;

/// <summary>
/// Input injection via SendInput, with an echo marker so our own hooks
/// (and other instances' hooks) can tell remote-driven events from real user
/// input. Same technique the original uses (it stamps a RealData flag;
/// dwExtraInfo is the robust cross-thread variant).
///
/// INPUT buffer layout (x64): the union starts at offset 8 (DWORD type at 0,
/// 4 bytes padding for union alignment), NOT 4 — writing the union at 4 is
/// the classic x86/x64 mistake that silently corrupts every event. Offsets
/// below are for PlatformTarget=x64; if you ever build x86, re-derive them
/// (union at 4, MOUSEINPUT/KEYBDINPUT fields shift by -4).
/// </summary>
public static class Injector
{
    public const uint MarkerValue = 0x4F424D4B; // "OBMK"

    // INPUT: type @0, union @8.
    private const int OffType = 0;
    // MOUSEINPUT within the union (absolute offsets in INPUT):
    private const int OffMiDx = 8;
    private const int OffMiDy = 12;
    private const int OffMiMouseData = 16;
    private const int OffMiFlags = 20;
    private const int OffMiTime = 24;
    private const int OffMiExtra = 32; // MOUSEINPUT: dx,dy,mouseData,flags,time + 4 pad + extra(u64)
    // KEYBDINPUT within the union:
    private const int OffKbVk = 8;
    private const int OffKbScan = 10;
    private const int OffKbFlags = 12;   // WORD
    private const int OffKbTime = 16;
    private const int OffKbExtra = 24;

    private const int INPUT_SIZE_X64 = 40; // 4 (type) + 4 (pad) + 32 (largest union member)

    [DllImport("user32.dll", SetLastError = true)]
    private static extern uint SendInput(uint nInputs, byte[] pInputs, int cbSize);

    private static uint Send(byte[] buf) => SendInput(1, buf, INPUT_SIZE_X64);

    private static void WriteU32(byte[] b, int off, uint v) =>
        BitConverter.TryWriteBytes(b.AsSpan(off, 4), v);

    private static void WriteU16(byte[] b, int off, ushort v) =>
        BitConverter.TryWriteBytes(b.AsSpan(off, 2), v);

    private static void WriteU64(byte[] b, int off, ulong v) =>
        BitConverter.TryWriteBytes(b.AsSpan(off, 8), v);

    /// <summary>Relative cursor move (used for driven-machine forwarding).</summary>
    public static bool MoveRelative(int dx, int dy)
    {
        byte[] buf = new byte[INPUT_SIZE_X64];
        WriteU32(buf, OffType, Native.InputMouse);
        WriteU32(buf, OffMiDx, unchecked((uint)dx));
        WriteU32(buf, OffMiDy, unchecked((uint)dy));
        WriteU32(buf, OffMiFlags, Native.MOUSEEVENTF_MOVE);
        WriteU64(buf, OffMiExtra, MarkerValue);
        return Send(buf) == 1;
    }

    /// <summary>Absolute cursor move; coordinates normalized to 0..65535 over the virtual desktop.</summary>
    public static bool MoveAbsolute(int normX, int normY)
    {
        byte[] buf = new byte[INPUT_SIZE_X64];
        WriteU32(buf, OffType, Native.InputMouse);
        WriteU32(buf, OffMiDx, unchecked((uint)normX));
        WriteU32(buf, OffMiDy, unchecked((uint)normY));
        WriteU32(buf, OffMiMouseData, 0);
        WriteU32(buf, OffMiFlags, Native.MOUSEEVENTF_MOVE | Native.MOUSEEVENTF_ABSOLUTE | Native.MOUSEEVENTF_VIRTUALDESK);
        WriteU64(buf, OffMiExtra, MarkerValue);
        return Send(buf) == 1;
    }

    /// <summary>Unmarked absolute move: identical to <see cref="MoveAbsolute"/> but
    /// does NOT stamp the echo-prevention marker, so the local edge hook treats it as
    /// real user input. The freefall agent uses this to simulate a physical mouse
    /// crossing an edge (the marked MoveAbsolute is deliberately invisible to the hook,
    /// which is why agent moves alone can never trigger a handoff).</summary>
    public static bool MoveAbsoluteUnmarked(int normX, int normY)
    {
        byte[] buf = new byte[INPUT_SIZE_X64];
        WriteU32(buf, OffType, Native.InputMouse);
        WriteU32(buf, OffMiDx, unchecked((uint)normX));
        WriteU32(buf, OffMiDy, unchecked((uint)normY));
        WriteU32(buf, OffMiMouseData, 0);
        WriteU32(buf, OffMiFlags, Native.MOUSEEVENTF_MOVE | Native.MOUSEEVENTF_ABSOLUTE | Native.MOUSEEVENTF_VIRTUALDESK);
        WriteU64(buf, OffMiExtra, 0); // no marker -> hook processes as real input
        return Send(buf) == 1;
    }

    /// <summary>Button down/up. wheelDelta applies to wheel events only.</summary>
    public static bool Button(uint flags, int wheelDelta = 0)
    {
        byte[] buf = new byte[INPUT_SIZE_X64];
        WriteU32(buf, OffType, Native.InputMouse);
        WriteU32(buf, OffMiMouseData, unchecked((uint)wheelDelta));
        WriteU32(buf, OffMiFlags, flags);
        WriteU64(buf, OffMiExtra, MarkerValue);
        return Send(buf) == 1;
    }

    // Convenience wrappers (Session dispatches MouseEvents through these).
    public static bool LeftDown() => Button(Native.MOUSEEVENTF_LEFTDOWN);
    public static bool LeftUp() => Button(Native.MOUSEEVENTF_LEFTUP);
    public static bool RightDown() => Button(Native.MOUSEEVENTF_RIGHTDOWN);
    public static bool RightUp() => Button(Native.MOUSEEVENTF_RIGHTUP);
    public static bool MiddleDown() => Button(Native.MOUSEEVENTF_MIDDLEDOWN);
    public static bool MiddleUp() => Button(Native.MOUSEEVENTF_MIDDLEUP);
    public static bool Wheel(int delta) => Button(Native.MOUSEEVENTF_WHEEL, delta);
    public static bool XButton(bool down, int data) =>
        Button(down ? Native.MOUSEEVENTF_XDOWN : Native.MOUSEEVENTF_XUP, data);

    /// <summary>Key down/up. vk = virtual key code, scan = hardware scan code,
    /// keyFlags = KEYEVENTF_* (0 = down, KEYEVENTF_KEYUP = up).</summary>
    public static bool Key(int vk, int scan, int keyFlags)
    {
        byte[] buf = new byte[INPUT_SIZE_X64];
        WriteU32(buf, OffType, Native.InputKeyboard);
        WriteU16(buf, OffKbVk, unchecked((ushort)vk));
        WriteU16(buf, OffKbScan, unchecked((ushort)scan));
        WriteU32(buf, OffKbFlags, unchecked((uint)keyFlags));
        WriteU64(buf, OffKbExtra, MarkerValue);
        return Send(buf) == 1;
    }

    /// <summary>Release every button/known modifier we could be holding
    /// (used when focus leaves us so the remote machine doesn't keep a
    /// stuck button). Unknown held keys can't be enumerated by design;
    /// the common modifiers cover the practical stuck-key cases.</summary>
    public static void ReleaseAll()
    {
        LeftUp(); RightUp(); MiddleUp();
        foreach (int vk in new[] { 0x11, 0x12, 0x5B, 0x5C, 0x14, 0x20, 0x90, 0x91 }) // Ctrl, Alt, Win, Shift x2, Caps, NumLock, ScrollLock
            Key(vk, 0, (int)Native.KEYEVENTF_KEYUP);
    }

    /// <summary>True if this event was injected by OpenBorders (echo marker).</summary>
    public static bool IsInjected(IntPtr extraInfo) =>
        (uint)extraInfo.ToInt64() == MarkerValue;
}