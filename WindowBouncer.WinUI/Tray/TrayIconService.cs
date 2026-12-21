using System;
using System.Drawing;
using System.IO;
using H.NotifyIcon.Core;
using Microsoft.UI.Dispatching;
using WindowBouncer.Services;
using WindowBouncer.Views;
using WindowBouncer.Win32;

namespace WindowBouncer.Tray;

public sealed class TrayIconService : IDisposable
{
    private readonly TrayIconWithContextMenu _trayIcon;
    private readonly WindowService _windowService;
    private MainWindow? _mainWindow;
    private nint _mainHwnd;
    private DispatcherQueue? _dispatcher;
    private Icon? _icon;

    public event EventHandler? ShowSettingsRequested;

    public TrayIconService(WindowService windowService)
    {
        _windowService = windowService;

        _icon = LoadAppIcon();

        _trayIcon = new TrayIconWithContextMenu
        {
            Icon       = _icon?.Handle ?? CreateFallbackIcon().Handle,
            ToolTip    = "WindowBouncer",
            ContextMenu = BuildContextMenu()
        };
        _trayIcon.MessageWindow.MouseEventReceived += OnMouseEvent;
        _trayIcon.Create();

        // Re-add the icon when Explorer restarts. TaskbarCreated is broadcast only to top-level
        // windows, so it must be heard on H.NotifyIcon's own window, not a message-only one.
        // When elevated, UIPI drops that broadcast from the unelevated Explorer unless allowed.
        _trayIcon.MessageWindow.TaskbarCreated += OnTaskbarCreated;
        if (ElevationService.IsElevated())
            NativeMethods.ChangeWindowMessageFilterEx(_trayIcon.MessageWindow.Handle,
                NativeMethods.RegisterWindowMessage("TaskbarCreated"), NativeMethods.MSGFLT_ALLOW, 0);
    }

    public void SetMainWindow(MainWindow window)
    {
        _mainWindow = window;
        _mainHwnd = WinRT.Interop.WindowNative.GetWindowHandle(window);
        _dispatcher = Microsoft.UI.Dispatching.DispatcherQueue.GetForCurrentThread();
    }

    // H.NotifyIcon raises tray events on its own message-pump thread. Marshal anything that
    // touches the WinUI window back to the UI thread or AppWindow APIs throw RPC_E_WRONG_THREAD.
    private void RunOnUi(Action action)
    {
        if (_dispatcher is null || _dispatcher.HasThreadAccess) action();
        else _dispatcher.TryEnqueue(() => action());
    }

    private void OnMouseEvent(object? sender, H.NotifyIcon.Core.MessageWindow.MouseEventReceivedEventArgs e)
    {
        if (e.MouseEvent == MouseEvent.IconDoubleClick)
        {
            // Explorer lets this process take the foreground while it handles the click, so claim
            // it right away here. Activate queued to the UI thread alone left an already open
            // window behind whatever app was in front.
            if (_mainHwnd != 0)
                NativeMethods.SetForegroundWindow(_mainHwnd);
            RunOnUi(ShowMainWindow);
        }
    }

    private void OnTaskbarCreated(object? sender, EventArgs e)
    {
        // The old icon died with the previous Explorer, so the delete fails. Remove() turns that
        // into an exception (which used to skip Create); TryRemove() only reports it, and it
        // clears IsCreated either way so Create() actually re-adds the icon.
        try
        {
            _trayIcon.TryRemove();
            _trayIcon.Create();
        }
        catch { }
    }

    public void ShowMainWindow() => _mainWindow?.ShowFromTray();
    public void HideMainWindow() => _mainWindow?.HideToTray();

    public void ShowNotification(string title, string message)
    {
        // TrayIconWithContextMenu creates the icon on its own thread, so right after startup it
        // may not exist yet and ShowNotification would throw. Show it once the icon is created.
        int shown = 0;
        void Show()
        {
            if (Interlocked.Exchange(ref shown, 1) == 1) return;
            // Not respecting quiet time: Windows would otherwise drop it during a new user's first
            // hour, and this is a warning the user needs (e.g. the hotkey isn't working).
            try { _trayIcon.ShowNotification(title, message, NotificationIcon.Warning, respectQuietTime: false); }
            catch { }
        }
        void OnCreated(object? sender, EventArgs e) { _trayIcon.Created -= OnCreated; Show(); }

        _trayIcon.Created += OnCreated;
        if (_trayIcon.IsCreated)
            OnCreated(this, EventArgs.Empty);
    }

    public void UpdateTooltip(int windowCount)
        => _trayIcon.UpdateToolTip($"WindowBouncer \u2014 {windowCount} windows");

    private PopupMenu BuildContextMenu()
    {
        var menu = new PopupMenu();

        var showHide = new PopupMenuItem("Show / Hide", (_, _) => RunOnUi(() =>
        {
            if (_mainWindow is null) return;
            ShowMainWindow();
        }));

        var closeAll = new PopupMenuItem("Close All Windows", (_, _) => RunOnUi(async () =>
        {
            var windows = await _windowService.GetWindowsAsync();
            await _windowService.CloseAllAsync(windows);
        }));

        var settings = new PopupMenuItem("Settings...", (_, _) => RunOnUi(() =>
        {
            ShowSettingsRequested?.Invoke(this, EventArgs.Empty);
        }));

        var exit = new PopupMenuItem("Exit", (_, _) => RunOnUi(App.Shutdown));

        menu.Items.Add(showHide);
        menu.Items.Add(new PopupMenuSeparator());
        menu.Items.Add(closeAll);
        menu.Items.Add(new PopupMenuSeparator());
        menu.Items.Add(settings);
        menu.Items.Add(new PopupMenuSeparator());
        menu.Items.Add(exit);

        return menu;
    }

    private static Icon? LoadAppIcon()
    {
        try
        {
            var path = Path.Combine(AppContext.BaseDirectory, "Resources", "appicon.ico");
            if (File.Exists(path))
                return new Icon(path);

            var exePath = Environment.ProcessPath;
            if (exePath is not null)
                return Icon.ExtractAssociatedIcon(exePath);
        }
        catch { }
        return null;
    }

    private static Icon CreateFallbackIcon()
    {
        using var bmp = new Bitmap(16, 16);
        using var g = Graphics.FromImage(bmp);
        g.Clear(Color.FromArgb(255, 59, 78, 204));
        g.FillRectangle(Brushes.White, 2, 6, 8, 7);
        using var title = new SolidBrush(Color.FromArgb(255, 198, 208, 224));
        g.FillRectangle(title, 2, 6, 8, 2);
        using var fly = new SolidBrush(Color.FromArgb(255, 255, 232, 163));
        g.FillRectangle(fly, 8, 2, 6, 5);
        using var flyTitle = new SolidBrush(Color.FromArgb(255, 232, 164, 28));
        g.FillRectangle(flyTitle, 8, 2, 6, 2);
        return Icon.FromHandle(bmp.GetHicon());
    }

    public void Dispose()
    {
        try { _trayIcon.MessageWindow.TaskbarCreated -= OnTaskbarCreated; } catch { }
        try { _trayIcon.Dispose(); } catch { }
        _icon?.Dispose();
    }
}
