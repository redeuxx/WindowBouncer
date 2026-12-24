using System;
using System.IO;
using System.Reflection;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Media.Imaging;
using Microsoft.UI.Windowing;
using WinRT.Interop;
using WindowBouncer.Services;

namespace WindowBouncer.Views;

public sealed partial class AboutWindow : Window
{
    internal static AboutWindow? OpenInstance { get; private set; }

    public AboutWindow()
    {
        InitializeComponent();
        WindowRegistry.Add(this);
        OpenInstance = this;
        Closed += (_, _) => OpenInstance = null;

        Title = "About WindowBouncer";

        var hwnd = WindowNative.GetWindowHandle(this);
        var windowId = Microsoft.UI.Win32Interop.GetWindowIdFromWindow(hwnd);
        var appWindow = AppWindow.GetFromWindowId(windowId);
        appWindow.SetIcon(System.IO.Path.Combine(
            AppContext.BaseDirectory, "Resources", "appicon.ico"));

        if (appWindow.Presenter is OverlappedPresenter op)
        {
            op.IsMinimizable = false;
            op.IsMaximizable = false;
            op.IsResizable = false;
        }

        appWindow.Resize(WindowSizing.Scale(hwnd, appWindow, 380, 468));

        if (Content is FrameworkElement root)
            root.RequestedTheme = ThemeService.CurrentIsDark ? ElementTheme.Dark : ElementTheme.Light;
        ThemeService.ApplyTitleBar(hwnd);

        var version = Assembly.GetExecutingAssembly().GetName().Version;
        VersionText.Text = $"Version {version?.Major}.{version?.Minor}.{version?.Build}";
        BuildDateText.Text = $"Built {BuildInfo.BuildDate}";

        try
        {
            var iconPath = Path.Combine(AppContext.BaseDirectory, "Resources", "appicon.png");
            AppIcon.Source = new BitmapImage(new Uri(iconPath));
        }
        catch { }
    }

    private void OK_Click(object sender, RoutedEventArgs e) => Close();
}
