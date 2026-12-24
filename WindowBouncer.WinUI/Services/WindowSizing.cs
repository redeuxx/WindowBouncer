using Microsoft.UI.Windowing;
using Windows.Graphics;
using WindowBouncer.Win32;

namespace WindowBouncer.Services;

internal static class WindowSizing
{
    // AppWindow sizes are physical pixels. Scales a size designed at 100% to the window's DPI,
    // without outgrowing the display's work area.
    public static SizeInt32 Scale(nint hwnd, AppWindow window, int width, int height)
    {
        var dpi = NativeMethods.GetDpiForWindow(hwnd);
        var scale = dpi == 0 ? 1.0 : dpi / 96.0;
        var work = DisplayArea.GetFromWindowId(window.Id, DisplayAreaFallback.Primary).WorkArea;
        return new SizeInt32(Math.Min((int)(width * scale), work.Width), Math.Min((int)(height * scale), work.Height));
    }
}
