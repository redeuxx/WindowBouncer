using WindowBouncer.Settings;
using WindowBouncer.Win32;

namespace WindowBouncer.Services;

public sealed class WindowService(SettingsService settings)
{
    // How long to wait for a window to close gracefully before giving up
    private static readonly TimeSpan CloseGraceTimeout = TimeSpan.FromSeconds(5);

    // Polls (100 ms apart) with an owned window showing before a close counts as blocked
    private const int MaxBlockedPolls = 5;

    // Close attempts in progress, by window handle. Only touched on the UI thread.
    private readonly Dictionary<nint, Task<bool>> _closing = [];

    private const string ExplorerWindowClass = "CabinetWClass";

    public Task<IReadOnlyList<WindowInfo>> GetWindowsAsync()
    {
        return Task.Run(() =>
        {
            var all = WindowEnumerator.GetVisibleWindows();
            // UWP windows are listed under the app inside the frame; an older exclude of the
            // frame host itself still hides them all.
            var filtered = all
                .Where(w => !settings.IsExcluded(w.ProcessName, w.Title)
                         && !(w.WindowProcessId != w.ProcessId
                              && settings.IsExcluded(WindowEnumerator.FrameHostProcessName, w.Title)))
                .ToList();
            return (IReadOnlyList<WindowInfo>)filtered.AsReadOnly();
        });
    }

    // Returns true once the window is gone.
    public Task<bool> CloseWindowAsync(WindowInfo window)
        => CloseOneAsync(window, DateTime.UtcNow + CloseGraceTimeout);

    // All windows close in parallel; continuations run on the caller's (UI) context.
    public Task CloseAllAsync(IEnumerable<WindowInfo> windows)
    {
        var deadline = DateTime.UtcNow + CloseGraceTimeout;
        return Task.WhenAll(windows.Select(w => CloseOneAsync(w, deadline)));
    }

    // A second Close All while the first still runs (e.g. the hotkey pressed twice) must not send
    // its own WM_CLOSE to the same windows: that would stack prompts. It joins the first attempt.
    private async Task<bool> CloseOneAsync(WindowInfo window, DateTime deadline)
    {
        if (_closing.TryGetValue(window.Handle, out var running))
            return await running;
        try { return await (_closing[window.Handle] = CloseCoreAsync(window, deadline)); }
        finally { _closing.Remove(window.Handle); }
    }

    // Sends WM_CLOSE and waits until the window is gone, the app shows a prompt, or the deadline
    // passes. File Explorer treats WM_CLOSE as "close active tab", so there it is repeated, each
    // time only after the previous one was handled. Every other app gets it once: many draw "save
    // changes?" inside their own window, which looks no different from an unanswered WM_CLOSE, and
    // another one could stack prompts or count as a forced close.
    private static async Task<bool> CloseCoreAsync(WindowInfo window, DateTime deadline)
    {
        Task? inFlight = null;
        int blockedPolls = 0;
        bool repeat = WindowEnumerator.GetClassName(window.Handle) == ExplorerWindowClass;
        while (DateTime.UtcNow < deadline)
        {
            if (blockedPolls == 0 && (inFlight is null || (repeat && inFlight.IsCompleted)))
            {
                // Verify ownership before every send so a recycled HWND is never targeted.
                // A handle that is invalid or belongs to another process means ours is gone.
                if (!OwnershipValid(window.Handle, window.WindowProcessId))
                    return true;
                // A modal prompt disables its owner. One is already open (e.g. "save changes?"
                // from an earlier attempt), and another WM_CLOSE could stack a second one.
                if (!NativeMethods.IsWindowEnabled(window.Handle))
                    return false;
                inFlight = SendCloseAsync(window.Handle, deadline);
            }

            await Task.Delay(100);
            if (!NativeMethods.IsWindowVisible(window.Handle) || WindowEnumerator.IsCloaked(window.Handle))
                return true;
            // The app is prompting the user (e.g. "save changes?"): back off and let them
            // answer. We're closing windows, not killing processes. Wait a few polls first: the
            // owned window can also be a tool palette of an app that is about to close.
            blockedPolls = HasBlockingDialog(window.Handle) ? blockedPolls + 1 : 0;
            if (blockedPolls == MaxBlockedPolls)
                return false;
        }

        return false;
    }

    // SendMessageTimeout blocks until the window procedure returns, which a modal prompt can
    // hold open for a while, so it runs on its own thread. The timeout ends at the deadline,
    // so no thread outlives the close attempt; hung windows fail immediately.
    private static Task SendCloseAsync(nint handle, DateTime deadline)
    {
        var timeoutMs = (uint)Math.Max(1, (deadline - DateTime.UtcNow).TotalMilliseconds);
        return Task.Factory.StartNew(
            () => NativeMethods.SendMessageTimeout(handle, NativeMethods.WM_CLOSE, 0, 0,
                NativeMethods.SMTO_ABORTIFHUNG, timeoutMs, out _),
            CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);
    }

    private static bool OwnershipValid(nint handle, uint expectedPid)
    {
        NativeMethods.GetWindowThreadProcessId(handle, out uint currentPid);
        return currentPid != 0 && currentPid == expectedPid;
    }

    // Detect a confirmation dialog the app put up in response to WM_CLOSE (e.g. "save changes?").
    // We leave it for the user to handle rather than auto-dismissing — the goal is to close
    // windows cooperatively, not force-quit apps.
    private static bool HasBlockingDialog(nint ownerHandle)
    {
        bool found = false;

        NativeMethods.EnumWindows((hWnd, _) =>
        {
            if (hWnd == ownerHandle || !NativeMethods.IsWindowVisible(hWnd))
                return true;
            if (NativeMethods.GetWindow(hWnd, NativeMethods.GW_OWNER) == ownerHandle)
            {
                found = true;
                return false;
            }
            return true;
        }, 0);

        return found;
    }
}
