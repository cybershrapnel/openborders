using System.Runtime.InteropServices;

namespace OpenBorders.Input;

/// <summary>
/// Win32 interop for input capture/injection and screen geometry.
///
/// SendInput buffers are built as raw bytes (see Injector) instead of
/// marshaled structs — INPUT/KEYBDINPUT/MOUSEINPUT layout quirks between
/// x86/x64 are a classic source of SendInput failures, and byte-level
/// construction with explicit little-endian writes removes the guesswork.
/// Offsets below are for x64 (we publish win-x64 only).
/// </summary>
internal static class Native
{
    // ---- SendInput (x64 layout) ----
    // INPUT:  type u32 @0 | pad | union @8
    // MOUSEINPUT: dx i32 @8, dy i32 @12, mouseData u32 @16, dwFlags u32 @20,
    //             time u32 @24, pad, dwExtraInfo u64 @32          => size 40
    // KEYBDINPUT: wVk u16 @8, wScan u16 @10, dwFlags u32 @12, time u32 @16,
    //             pad, dwExtraInfo u64 @24                        => size 40 (padded)
    public const int InputSize = 40;
    public const uint InputMouse = 0;
    public const uint InputKeyboard = 1;

    public const uint MOUSEEVENTF_MOVE = 0x0001;
    public const uint MOUSEEVENTF_LEFTDOWN = 0x0002;
    public const uint MOUSEEVENTF_LEFTUP = 0x0004;
    public const uint MOUSEEVENTF_RIGHTDOWN = 0x0008;
    public const uint MOUSEEVENTF_RIGHTUP = 0x0010;
    public const uint MOUSEEVENTF_MIDDLEDOWN = 0x0020;
    public const uint MOUSEEVENTF_MIDDLEUP = 0x0040;
    public const uint MOUSEEVENTF_WHEEL = 0x0800;
    public const uint MOUSEEVENTF_XDOWN = 0x0080;
    public const uint MOUSEEVENTF_XUP = 0x0100;
    public const uint MOUSEEVENTF_ABSOLUTE = 0x8000;
    public const uint MOUSEEVENTF_VIRTUALDESK = 0x4000;

    public const uint KEYEVENTF_EXTENDEDKEY = 0x0001;
    public const uint KEYEVENTF_KEYUP = 0x0002;
    public const uint KEYEVENTF_UNICODE = 0x0004;
    public const uint KEYEVENTF_SCANCODE = 0x0008;

    [DllImport("user32.dll", SetLastError = true)]
    public static extern uint SendInput(uint nInputs, byte[] pInputs, int cbSize);

    // ---- Hooks ----
    public const int WH_MOUSE_LL = 14;
    public const int WH_KEYBOARD_LL = 13;
    public const int HC_ACTION = 0;
    public const uint WS_MIN = 0x8000; // WM_MOUSEMOVE = 0x0200, WM_LBUTTONDOWN = 0x0201 ...
    // (hook wParam for mouse = WM_MOUSE* message id; see MouseEventsMap)

    public delegate IntPtr LowLevelMouseProc(int nCode, IntPtr wParam, IntPtr lParam);
    public delegate IntPtr LowLevelKeyboardProc(int nCode, IntPtr wParam, IntPtr lParam);

    [DllImport("user32.dll", SetLastError = true)]
    public static extern IntPtr SetWindowsHookEx(int idHook, LowLevelMouseProc lpfn, IntPtr hMod, uint dwThreadId);

    [DllImport("user32.dll", SetLastError = true)]
    public static extern IntPtr SetWindowsHookEx(int idHook, LowLevelKeyboardProc lpfn, IntPtr hMod, uint dwThreadId);

    [DllImport("user32.dll", SetLastError = true)]
    public static extern bool UnhookWindowsHookEx(IntPtr hhk);

    [DllImport("user32.dll", SetLastError = true)]
    public static extern IntPtr CallNextHookEx(IntPtr hhk, int nCode, IntPtr wParam, IntPtr lParam);

    [StructLayout(LayoutKind.Sequential)]
    public struct POINT { public int x; public int y; }

    [StructLayout(LayoutKind.Sequential)]
    public struct MSLLHOOKSTRUCT
    {
        public POINT pt;
        public IntPtr hwnd;
        public uint mouseData;
        public uint flags;
        public uint time;
        public UIntPtr dwExtraInfo;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct KBDLLHOOKSTRUCT
    {
        public uint vkCode;
        public uint scanCode;
        public uint flags;
        public uint time;
        public UIntPtr dwExtraInfo;
    }

    // Keyboard hook WM_* messages (wParam of WH_KEYBOARD_LL)
    public const int WM_KEYDOWN = 0x0100;
    public const int WM_KEYUP = 0x0101;
    public const int WM_SYSKEYDOWN = 0x0104;
    public const int WM_SYSKEYUP = 0x0105;

    // ---- Cursor / screen ----
    [DllImport("user32.dll")]
    public static extern bool GetCursorPos(out POINT lpPoint);

    [DllImport("user32.dll")]
    public static extern bool SetCursorPos(int x, int y);

    [DllImport("user32.dll")]
    public static extern int ShowCursor(bool bShow);

    // ---- v2.6.23: real cursor hiding. The ShowCursor counter is per-process
    // here (proven: hide in one process, a second process reads it back visible),
    // so it never reaches the cursor actually drawn on screen. Blank the system
    // cursor IMAGES instead via SetSystemCursor — session-wide, counter-independent. ----
    [DllImport("user32.dll")]
    public static extern bool SetSystemCursor(IntPtr hcur, int id);

    [DllImport("user32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    public static extern IntPtr LoadCursor(IntPtr hInstance, string lpCursorName);

    [StructLayout(LayoutKind.Sequential)]
    public struct ICONINFO
    {
        public bool fIcon;          // false => cursor
        public int xHotspot;
        public int yHotspot;
        public IntPtr hbmMask;      // 1bpp: top half XOR (draw), bottom half AND (1=transparent)
        public IntPtr hbmColor;     // optional color bitmap
    }

    [DllImport("user32.dll")]
    public static extern IntPtr CreateIconIndirect(ref ICONINFO piconinfo);

    [DllImport("gdi32.dll")]
    public static extern IntPtr CreateBitmap(int nWidth, int nHeight, uint cPlanes, uint cBitsPerPel, IntPtr pvBits);

    [DllImport("gdi32.dll")]
    public static extern bool DeleteObject(IntPtr ho);

    [DllImport("user32.dll")]
    public static extern bool DestroyCursor(IntPtr hCursor);

    public const int SM_CXCURSOR = 13;
    public const int SM_CYCURSOR = 14;

    // System cursor resource IDs (MAKEINTRESOURCE). LoadCursor(NULL,"#<id>")
    // loads the scheme's default for that id (used to restore after blanking).
    public const int OCR_NORMAL = 32512;
    public const int OCR_IBEAM = 32513;
    public const int OCR_WAIT = 32514;
    public const int OCR_CROSS = 32515;
    public const int OCR_UP = 32516;
    public const int OCR_SIZENWSE = 32642;
    public const int OCR_SIZENESW = 32643;
    public const int OCR_SIZEWE = 32644;
    public const int OCR_SIZENS = 32645;
    public const int OCR_SIZEALL = 32646;
    public const int OCR_ICOCUR = 32647;
    public const int OCR_NO = 32648;
    public const int OCR_HAND = 32649;
    public const int OCR_APPSTARTING = 32650;
    public const int OCR_HELP = 32651;
    public const int OCR_PERSON = 32671;

    public static readonly int[] SystemCursorIds =
    {
        OCR_NORMAL, OCR_IBEAM, OCR_WAIT, OCR_CROSS, OCR_UP, OCR_SIZENWSE,
        OCR_SIZENESW, OCR_SIZEWE, OCR_SIZENS, OCR_SIZEALL, OCR_ICOCUR, OCR_NO,
        OCR_HAND, OCR_APPSTARTING, OCR_HELP, OCR_PERSON,
    };

    /// <summary>Build a fully transparent cursor (AND mask all-1s => invisible,
    /// XOR mask all-0s => draws nothing). Returns an HCURSOR the caller hands to
    /// SetSystemCursor (which takes ownership — do not destroy it).</summary>
    public static IntPtr CreateBlankCursor()
    {
        int w = GetSystemMetrics(SM_CXCURSOR);
        int h = GetSystemMetrics(SM_CYCURSOR);
        if (w <= 0) w = 32;
        if (h <= 0) h = 32;
        int stride = ((w + 31) / 32) * 4;          // 1bpp rows padded to 32-bit
        int maskSize = stride * h * 2;              // XOR (top) + AND (bottom)
        byte[] bits = new byte[maskSize];
        // CreateBitmap stores the mask BOTTOM-UP: the FIRST h rows of this buffer
        // become the bitmap's BOTTOM (AND) half, the LAST h rows become the TOP
        // (XOR) half. So fill the AND half with 0xFF (fully transparent) and leave
        // the XOR half 0x00 (draw nothing) => verified invisible (0 changed pixels
        // in the DrawIconEx pixel test). Putting 0xFF in the SECOND half instead
        // renders a solid box — that was the v2.6.23 white-box bug.
        for (int i = 0; i < h * stride; i++) bits[i] = 0xFF;
        GCHandle handle = GCHandle.Alloc(bits, GCHandleType.Pinned);
        try
        {
            IntPtr hbmMask = CreateBitmap(w, h * 2, 1, 1, handle.AddrOfPinnedObject());
            if (hbmMask == IntPtr.Zero) return IntPtr.Zero;
            ICONINFO ii = new ICONINFO
            {
                fIcon = false,
                xHotspot = w / 2,
                yHotspot = h / 2,
                hbmMask = hbmMask,
                hbmColor = IntPtr.Zero,
            };
            IntPtr hcur = CreateIconIndirect(ref ii);
            DeleteObject(hbmMask);                  // CreateIconIndirect copies it
            return hcur;
        }
        finally { handle.Free(); }
    }

    /// <summary>Blank every system cursor so nothing is drawn (the reliable
    /// "hide" — SetSystemCursor is session-wide, unlike the per-process
    /// ShowCursor counter).</summary>
    public static void BlankSystemCursors()
    {
        foreach (int id in SystemCursorIds)
        {
            IntPtr blank = CreateBlankCursor();
            if (blank != IntPtr.Zero)
                SetSystemCursor(blank, id);          // system owns it; don't destroy
        }
    }

    /// <summary>Restore the scheme's default cursors after blanking.</summary>
    public static void RestoreSystemCursors()
    {
        foreach (int id in SystemCursorIds)
        {
            IntPtr def = LoadCursor(IntPtr.Zero, "#" + id.ToString());
            if (def != IntPtr.Zero)
                SetSystemCursor(def, id);
        }
    }

    [DllImport("user32.dll")]
    public static extern int GetSystemMetrics(int nIndex);
    public const int SM_CXSCREEN = 0;
    public const int SM_CYSCREEN = 1;
    public const int SM_XVIRTUALSCREEN = 76;
    public const int SM_YVIRTUALSCREEN = 77;
    public const int SM_CXVIRTUALSCREEN = 78;
    public const int SM_CYVIRTUALSCREEN = 79;

    [DllImport("user32.dll")]
    public static extern IntPtr MonitorFromPoint(POINT pt, uint dwFlags);
    public const uint MONITOR_DEFAULTTONEAREST = 2;

    [StructLayout(LayoutKind.Sequential)]
    public struct RECT { public int left, top, right, bottom; }

    [StructLayout(LayoutKind.Sequential)]
    public struct MONITORINFO
    {
        public uint cbSize;
        public RECT rcMonitor;
        public RECT rcWork;
        public uint dwFlags;
    }

    [DllImport("user32.dll")]
    public static extern bool GetMonitorInfo(IntPtr hMonitor, ref MONITORINFO lpmi);

    // ---- Monitor enumeration (v2 topology / multi-monitor handoff) ----
    public delegate bool MonitorEnumProc(IntPtr hMonitor, IntPtr hdc, ref RECT lprcMonitor, IntPtr lParam);

    [DllImport("user32.dll")]
    public static extern bool EnumDisplayMonitors(IntPtr hdc, IntPtr lprcClip, MonitorEnumProc lpfnEnum, IntPtr dwData);

    [DllImport("user32.dll")]
    public static extern bool GetWindowRect(IntPtr hWnd, out RECT lpRect);

    // ---- Keyboard state / misc ----
    [DllImport("user32.dll")]
    public static extern short GetAsyncKeyState(int vKey);

    [DllImport("user32.dll")]
    public static extern ushort MapVirtualKey(uint uCode, uint uMapType);
    public const uint MAPVK_VK_TO_VSC = 0;

    [DllImport("user32.dll")]
    public static extern void keybd_event(byte bVk, byte bScan, uint dwFlags, UIntPtr dwExtraInfo);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    public static extern bool BlockInput(bool fBlockIt);

    [DllImport("user32.dll")]
    public static extern IntPtr OpenInputDesktop(uint dwFlags, bool fInherit, uint dwDesiredAccess);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    public static extern bool GetUserObjectInformation(IntPtr hObj, int nIndex, System.Text.StringBuilder pvInfo, uint nLength, out uint lpnLengthNeeded);

    [DllImport("user32.dll")]
    public static extern bool CloseDesktop(IntPtr hDesktop);

    const uint DESKTOP_READOBJECTS = 0x0001;
    const int UOI_NAME = 2;

    /// <summary>True while the secure (Winlogon) desktop owns input — the
    /// Ctrl+Alt+Del / UAC / logon screen. GDI capture and synthetic injection
    /// cannot reach the secure desktop from the normal one.</summary>
    public static bool IsOnSecureDesktop()
    {
        IntPtr h = OpenInputDesktop(0, false, DESKTOP_READOBJECTS);
        if (h == IntPtr.Zero) return false;
        try
        {
            System.Text.StringBuilder sb = new(256);
            return GetUserObjectInformation(h, UOI_NAME, sb, (uint)sb.Capacity, out _)
                && sb.ToString() == "Winlogon";
        }
        finally { CloseDesktop(h); }
    }

    /// <summary>Virtual-desktop bounds (all monitors combined, can have
    /// negative origins on multi-monitor setups).</summary>
    public static RECT GetVirtualDesktopBounds()
    {
        return new RECT
        {
            left = GetSystemMetrics(SM_XVIRTUALSCREEN),
            top = GetSystemMetrics(SM_YVIRTUALSCREEN),
            right = GetSystemMetrics(SM_XVIRTUALSCREEN) + GetSystemMetrics(SM_CXVIRTUALSCREEN),
            bottom = GetSystemMetrics(SM_YVIRTUALSCREEN) + GetSystemMetrics(SM_CYVIRTUALSCREEN),
        };
    }
}