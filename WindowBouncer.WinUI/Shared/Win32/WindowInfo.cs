namespace WindowBouncer.Win32;

// ProcessName and ProcessId name the app the user sees. WindowProcessId is the process that
// owns Handle; it differs for UWP apps, whose frame belongs to ApplicationFrameHost.
public sealed record WindowInfo(
    nint Handle,
    string Title,
    string ProcessName,
    uint ProcessId,
    bool IsMinimized,
    uint WindowProcessId
);
