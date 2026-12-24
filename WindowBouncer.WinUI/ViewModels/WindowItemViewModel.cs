using System;
using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.Runtime.InteropServices;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Microsoft.UI.Xaml.Media.Imaging;
using WindowBouncer.Win32;
using Windows.Storage.Streams;

namespace WindowBouncer.ViewModels;

public sealed partial class WindowItemViewModel : ObservableObject
{
    private readonly Action<WindowItemViewModel> _onClose;

    public WindowInfo Info { get; }

    public string Title       => Info.Title;
    public string ProcessName => Info.ProcessName;
    public uint ProcessId    => Info.ProcessId;

    [ObservableProperty]
    public partial bool IsSelected { get; set; }

    [ObservableProperty]
    public partial bool IsClosing { get; set; }

    private BitmapImage? _processIcon;
    private bool _iconLoaded;
    private static readonly object IconLock = new();

    // Null until the icon is loaded; the first read (when the row is realized) starts that.
    public BitmapImage? ProcessIcon
    {
        get
        {
            if (!_iconLoaded)
            {
                _iconLoaded = true;
                _ = LoadProcessIconAsync();
            }
            return _processIcon;
        }
    }

    public WindowItemViewModel(WindowInfo info, Action<WindowItemViewModel> onClose)
    {
        Info = info;
        _onClose = onClose;
    }

    [RelayCommand(CanExecute = nameof(CanClose))]
    private void Close() => _onClose(this);

    private bool CanClose() => !IsClosing;

    partial void OnIsClosingChanged(bool value) => CloseCommand.NotifyCanExecuteChanged();

    private async Task LoadProcessIconAsync()
    {
        try
        {
            // Opening the process and reading its exe is slow enough to stall the list, so only
            // the BitmapImage, which needs the UI thread, is made there.
            var png = await Task.Run(() => ExtractIconPng(Info.ProcessId));
            if (png is null) return;

            using var stream = new InMemoryRandomAccessStream();
            using (var writer = new DataWriter(stream))
            {
                writer.WriteBytes(png);
                await writer.StoreAsync();
                writer.DetachStream();
            }
            stream.Seek(0);
            var image = new BitmapImage();
            await image.SetSourceAsync(stream);
            _processIcon = image;
            OnPropertyChanged(nameof(ProcessIcon));
        }
        catch { }   // No icon, then.
    }

    private static byte[]? ExtractIconPng(uint pid)
    {
        try
        {
            using var proc = Process.GetProcessById((int)pid);
            var exePath = proc.MainModule?.FileName;
            if (exePath is null) return null;

            // Called in parallel, Windows can return the wrong default icon for an exe without one.
            Icon? extracted;
            lock (IconLock)
                extracted = Icon.ExtractAssociatedIcon(exePath);
            using var icon = extracted;
            if (icon is null) return null;

            using var bmp = icon.ToBitmap();
            using var ms  = new MemoryStream();
            bmp.Save(ms, System.Drawing.Imaging.ImageFormat.Png);
            return ms.ToArray();
        }
        catch
        {
            return null;
        }
    }
}
