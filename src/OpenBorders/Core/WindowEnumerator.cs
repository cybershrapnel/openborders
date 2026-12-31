using System.Runtime.InteropServices;
using System.Text;
using OpenBorders.Input;

namespace OpenBorders.Core;

/// <summary>
/// Top-level window enumeration for the agent's list_windows method —
/// the Win32 stand-in for freefall's ax.query capability (macOS
/// Accessibility): visible, titled, non-tool windows in Z-order with
/// class name, pid and screen rect.
/// </summary>
internal static class WindowEnumerator
{
    private delegate bool EnumWindowsProc(IntPtr hWnd, IntPtr lParam);

    [DllImport("user32.dll")]
    private static extern bool EnumWindows(EnumWindowsProc lpEnumFunc, IntPtr lParam);

    // Title queries go through SendMessageTimeout(SMTO_ABORTIFHUNG):
    // GetWindowTextW blocks indefinitely on a window whose owning thread
    // is not pumping messages (hung app, or a thread blocked on a socket
    // read), which would stall the whole enumeration.
    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern IntPtr SendMessageTimeoutW(IntPtr hWnd, uint msg, IntPtr wParam, StringBuilder lParam, uint fuFlags, uint uTimeout, out IntPtr lpdwResult);

    [DllImport("user32.dll")]
    private static extern bool IsWindowVisible(IntPtr hWnd);

    [DllImport("user32.dll")]
    private static extern IntPtr GetWindowLongPtrW(IntPtr hWnd, int nIndex);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern int GetClassNameW(IntPtr hWnd, StringBuilder lpClassName, int nMaxCount);

    [DllImport("user32.dll")]
    private static extern uint GetWindowThreadProcessId(IntPtr hWnd, out uint lpdwProcessId);

    private const int GWL_EXSTYLE = -20;
    private const long WS_EX_TOOLWINDOW = 0x00000080;
    private const uint WM_GETTEXT = 0x000D;
    private const uint WM_GETTEXTLENGTH = 0x000E;
    private const uint SMTO_ABORTIFHUNG = 0x0002;
    private const uint TextQueryTimeoutMs = 250;

    public sealed record WindowInfo(IntPtr Hwnd, string Title, string Class, uint Pid, Native.RECT Rect);

    /// <summary>
    /// Hang-resistant enumeration: runs on a background thread with a hard
    /// timeout. GetWindowText* can block for seconds on a window whose owning
    /// thread is hung (it sends WM_GETTEXT cross-thread), so a plain
    /// EnumWindows can stall the caller indefinitely. On timeout the partial
    /// snapshot is returned with timedOut:true (the stuck thread stays
    /// background and unwinds whenever the window wakes up; the stop flag
    /// ends it at the next window boundary otherwise).
    /// </summary>
    public static List<WindowInfo> ListSafe(int cap, int timeoutMs, out bool timedOut)
    {
        var results = new List<WindowInfo>();
        bool stop = false;
        using System.Threading.ManualResetEventSlim done = new(false);
        System.Threading.Thread t = new(() =>
        {
            try
            {
                EnumWindows((hWnd, _) =>
                {
                    if (stop || results.Count >= cap) return false;
                    try
                    {
                        if (!IsWindowVisible(hWnd)) return true;
                        if ((GetWindowLongPtrW(hWnd, GWL_EXSTYLE).ToInt64() & WS_EX_TOOLWINDOW) != 0) return true;

                        // Hung-window-resistant title query: unresponsive
                        // windows return 0 after the timeout and are
                        // skipped instead of blocking the enumeration.
                        var lenBuf = new StringBuilder(2);
                        SendMessageTimeoutW(hWnd, WM_GETTEXTLENGTH, IntPtr.Zero, lenBuf, SMTO_ABORTIFHUNG, TextQueryTimeoutMs, out IntPtr lenRes);
                        int len = (int)lenRes.ToInt64();
                        if (len <= 0 || len > 4096) return true;

                        var titleBuf = new StringBuilder(len + 2);
                        SendMessageTimeoutW(hWnd, WM_GETTEXT, (IntPtr)(len + 1), titleBuf, SMTO_ABORTIFHUNG, TextQueryTimeoutMs, out _);
                        string title = titleBuf.ToString();
                        if (string.IsNullOrWhiteSpace(title)) return true;

                        var classBuf = new StringBuilder(256);
                        GetClassNameW(hWnd, classBuf, classBuf.Capacity);
                        GetWindowThreadProcessId(hWnd, out uint pid);
                        Native.GetWindowRect(hWnd, out Native.RECT rect);

                        lock (results) results.Add(new WindowInfo(hWnd, title, classBuf.ToString(), pid, rect));
                    }
                    catch { /* a window that throws is skipped; enumeration continues */ }
                    return true;
                }, IntPtr.Zero);
            }
            catch { }
            finally { done.Set(); }
        });
        t.IsBackground = true;
        t.Start();
        bool finished = done.Wait(timeoutMs);
        stop = true;
        timedOut = !finished;
        lock (results) return results.ToList();
    }
}
