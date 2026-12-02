using System.Diagnostics;
using System.IO;
using System.Text;

namespace WindowBouncer.Win32;

public static class WindowEnumerator
{
    private static readonly string OwnProcessName = Path.GetFileNameWithoutExtension(Environment.ProcessPath) ?? string.Empty;

    public static IReadOnlyList<WindowInfo> GetVisibleWindows()
    {
        var windows = new List<WindowInfo>();

        NativeMethods.EnumWindows((hWnd, _) =>
        {
            if (!IsTaskbarWindow(hWnd))
                return true;

            var title = GetWindowTitle(hWnd);
            if (string.IsNullOrWhiteSpace(title))
                return true;

            NativeMethods.GetWindowThreadProcessId(hWnd, out uint pid);
            var processName = GetProcessName(pid);
            // Never list WindowBouncer itself (this instance, or the tray instance during /CLOSE):
            // closing our own windows would shut the app down or discard open settings.
            if (string.Equals(processName, OwnProcessName, StringComparison.OrdinalIgnoreCase))
                return true;
            var isMinimized = NativeMethods.IsIconic(hWnd);

            windows.Add(new WindowInfo(hWnd, title, processName, pid, isMinimized));
            return true;
        }, 0);

        return windows.AsReadOnly();
    }

    private static bool IsTaskbarWindow(nint hWnd)
    {
        if (!NativeMethods.IsWindowVisible(hWnd))
            return false;

        if (IsCloaked(hWnd))
            return false;

        long exStyle = NativeMethods.GetWindowLongPtr(hWnd, NativeMethods.GWL_EXSTYLE).ToInt64();

        if ((exStyle & NativeMethods.WS_EX_APPWINDOW) != 0)
            return true;

        // Owned windows (dialogs, or forms an app hides from the taskbar by giving them a hidden
        // owner, like WinForms ShowInTaskbar = false) get no taskbar button.
        if (NativeMethods.GetWindow(hWnd, NativeMethods.GW_OWNER) != 0)
            return false;

        if ((exStyle & NativeMethods.WS_EX_TOOLWINDOW) != 0)
            return false;

        if ((exStyle & NativeMethods.WS_EX_NOACTIVATE) != 0)
            return false;

        return true;
    }

    private static bool IsCloaked(nint hWnd)
    {
        try
        {
            NativeMethods.DwmGetWindowAttribute(
                hWnd, NativeMethods.DWMWA_CLOAKED, out int cloaked, sizeof(int));
            return cloaked != 0;
        }
        catch
        {
            return false;
        }
    }

    private static string GetWindowTitle(nint hWnd)
    {
        int len = NativeMethods.GetWindowTextLength(hWnd);
        if (len <= 0)
            return string.Empty;

        var sb = new StringBuilder(len + 1);
        NativeMethods.GetWindowText(hWnd, sb, sb.Capacity);
        return sb.ToString();
    }

    private static string GetProcessName(uint pid)
    {
        try
        {
            return Process.GetProcessById((int)pid).ProcessName;
        }
        catch
        {
            return string.Empty;
        }
    }
}
