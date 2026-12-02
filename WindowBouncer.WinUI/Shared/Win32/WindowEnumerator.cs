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

            // UWP apps (Settings, Calculator) draw inside a frame window that belongs to
            // ApplicationFrameHost. Name the app inside it, so the list and excludes show and
            // match the real app. Keep the frame's process when the app can't be found.
            var appPid = pid;
            if (string.Equals(processName, FrameHostProcessName, StringComparison.OrdinalIgnoreCase))
            {
                var hostedPid = GetHostedAppProcessId(hWnd, pid, title);
                var hostedName = hostedPid == 0 ? string.Empty : GetProcessName(hostedPid);
                if (hostedName.Length > 0)
                {
                    appPid = hostedPid;
                    processName = hostedName;
                }
            }

            windows.Add(new WindowInfo(hWnd, title, processName, appPid, isMinimized, pid));
            return true;
        }, 0);

        return windows.AsReadOnly();
    }

    public const string FrameHostProcessName = "ApplicationFrameHost";

    private const string UwpContentWindowClass = "Windows.UI.Core.CoreWindow";

    // The hosted app's content window is a child of the frame owned by another process. While
    // the app is minimized, Windows moves it out of the frame to a top-level window with the
    // same title, so look there next. That match is by title, so two UWP windows with the same
    // title from different apps could swap names; match on the app's AUMID if that ever matters.
    private static uint GetHostedAppProcessId(nint frame, uint framePid, string title)
    {
        uint found = 0;
        NativeMethods.EnumChildWindows(frame, (child, _) =>
        {
            NativeMethods.GetWindowThreadProcessId(child, out uint childPid);
            if (childPid == 0 || childPid == framePid)
                return true;
            found = childPid;
            return false;
        }, 0);
        if (found != 0)
            return found;

        NativeMethods.EnumWindows((hWnd, _) =>
        {
            NativeMethods.GetWindowThreadProcessId(hWnd, out uint pid);
            if (pid == 0 || pid == framePid || GetClassName(hWnd) != UwpContentWindowClass
                || GetWindowTitle(hWnd) != title)
                return true;
            found = pid;
            return false;
        }, 0);
        return found;
    }

    private static string GetClassName(nint hWnd)
    {
        var sb = new StringBuilder(256);
        return NativeMethods.GetClassName(hWnd, sb, sb.Capacity) > 0 ? sb.ToString() : string.Empty;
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
