using System;
using System.Threading.Tasks;
using Microsoft.UI.Xaml;
using Microsoft.UI.Windowing;
using Windows.Graphics;
using WinRT.Interop;
using WindowBouncer.Services;
using WindowBouncer.ViewModels;

namespace WindowBouncer.Views;

public sealed partial class MainWindow : Window
{
    public MainViewModel ViewModel { get; }

    // First-launch outer size at 100% display scaling.
    // Also the minimum: any narrower hides the list columns, and any shorter leaves
    // little more than the title bar.
    private const int DefaultWidth = 620;
    private const int DefaultHeight = 520;

    private bool _closeToTray;

    public MainWindow(MainViewModel viewModel)
    {
        ViewModel = viewModel;
        InitializeComponent();
        WindowRegistry.Add(this);

        Title = "WindowBouncer";

        var hwnd = WindowNative.GetWindowHandle(this);
        var windowId = Microsoft.UI.Win32Interop.GetWindowIdFromWindow(hwnd);
        var appWindow = AppWindow.GetFromWindowId(windowId);

        try
        {
            appWindow.SetIcon(System.IO.Path.Combine(
                AppContext.BaseDirectory, "Resources", "appicon.ico"));
        }
        catch { }

        if (appWindow.Presenter is OverlappedPresenter presenter)
            presenter.IsMaximizable = false;

        // Move to the primary display first: its DPI decides the size.
        var work = DisplayArea.Primary.WorkArea;
        appWindow.Move(new PointInt32(work.X, work.Y));
        UpdateMinimumSize(hwnd, appWindow);
        appWindow.Resize(WindowSizing.Scale(hwnd, appWindow, DefaultWidth, DefaultHeight));
        appWindow.Move(new PointInt32(
            work.X + (work.Width  - appWindow.Size.Width)  / 2,
            work.Y + (work.Height - appWindow.Size.Height) / 2));

        appWindow.Closing += OnAppWindowClosing;

        if (Content is FrameworkElement root)
        {
            root.RequestedTheme = ThemeService.CurrentIsDark ? ElementTheme.Dark : ElementTheme.Light;
            // Also raised when the window moves to a display with another scaling.
            root.Loaded += (_, _) => root.XamlRoot.Changed += (_, _) => UpdateMinimumSize(hwnd, appWindow);
        }
        ThemeService.ApplyTitleBar(hwnd);

        View.ViewModel = ViewModel;
    }

    private static void UpdateMinimumSize(nint hwnd, AppWindow appWindow)
    {
        var size = WindowSizing.Scale(hwnd, appWindow, DefaultWidth, DefaultHeight);
        if (appWindow.Presenter is not OverlappedPresenter presenter
            || (presenter.PreferredMinimumWidth == size.Width && presenter.PreferredMinimumHeight == size.Height))
            return;

        var (oldWidth, oldHeight) = (presenter.PreferredMinimumWidth, presenter.PreferredMinimumHeight);
        presenter.PreferredMinimumWidth = size.Width;
        presenter.PreferredMinimumHeight = size.Height;

        // On the way to a display with lower scaling, the old minimum kept the window from
        // shrinking along. Undo that.
        var current = appWindow.Size;
        var width = current.Width == oldWidth ? Math.Min(oldWidth.Value, size.Width) : current.Width;
        var height = current.Height == oldHeight ? Math.Min(oldHeight.Value, size.Height) : current.Height;
        if (width != current.Width || height != current.Height)
            appWindow.Resize(new SizeInt32(width, height));
    }

    public Task InitializeAsync() => ViewModel.RefreshAsync();

    public void SetCloseToTray(bool value) => _closeToTray = value;

    // OFF-SCREEN STARTUP
    // WinUI 3 won't start the dispatcher until a Window is activated, but Activate also
    // paints one frame. For tray-only launches we park the window off any monitor so the
    // unavoidable frame is invisible; ShowFromTray re-centers on first real show.
    private const int OffscreenSentinel = -32000;

    public void PrepareHiddenStartup()
    {
        var hwnd = WindowNative.GetWindowHandle(this);
        var windowId = Microsoft.UI.Win32Interop.GetWindowIdFromWindow(hwnd);
        AppWindow.GetFromWindowId(windowId).Move(new PointInt32(OffscreenSentinel, OffscreenSentinel));
    }

    // Never let the window close on its own: that leaves the tray icon, hotkey window and
    // process running. Shutdown disposes them and ends the process.
    private void OnAppWindowClosing(AppWindow sender, AppWindowClosingEventArgs args)
    {
        args.Cancel = true;
        if (_closeToTray)
            HideToTray();
        else
            App.Shutdown();
    }

    public void HideToTray()
    {
        var hwnd = WindowNative.GetWindowHandle(this);
        var windowId = Microsoft.UI.Win32Interop.GetWindowIdFromWindow(hwnd);
        AppWindow.GetFromWindowId(windowId).Hide();
    }

    public void ShowFromTray()
    {
        var hwnd = WindowNative.GetWindowHandle(this);
        var windowId = Microsoft.UI.Win32Interop.GetWindowIdFromWindow(hwnd);
        var appWindow = AppWindow.GetFromWindowId(windowId);

        if (appWindow.Position.X <= OffscreenSentinel || appWindow.Position.Y <= OffscreenSentinel)
        {
            var work = DisplayArea.Primary.WorkArea;
            appWindow.Move(new PointInt32(
                work.X + (work.Width  - appWindow.Size.Width)  / 2,
                work.Y + (work.Height - appWindow.Size.Height) / 2));
        }

        appWindow.Show();
        Activate();
        // While a close is running, its own refresh at the end updates the list.
        if (ViewModel.RefreshCommand.CanExecute(null))
            ViewModel.RefreshCommand.Execute(null);
    }
}
