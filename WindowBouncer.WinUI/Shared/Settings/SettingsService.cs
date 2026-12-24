using System.IO;
using System.IO.Enumeration;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace WindowBouncer.Settings;

// Source-generated, so the trimmed publish keeps what serialization needs.
[JsonSourceGenerationOptions(WriteIndented = true, PropertyNameCaseInsensitive = true)]
[JsonSerializable(typeof(AppSettings))]
internal sealed partial class SettingsJsonContext : JsonSerializerContext;

public sealed class SettingsService
{
    private static readonly string SettingsDir =
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "WindowBouncer");

    private static readonly string SettingsPath =
        Path.Combine(SettingsDir, "settings.json");

    public AppSettings Current { get; private set; } = new();

    // Set when settings.json exists but could not be read. The file is backed up before the
    // first save so a transient lock or a hand-edit typo doesn't wipe the user's settings.
    private bool _loadFailed;

    private static readonly bool IsElevated = WindowBouncer.Services.ElevationService.IsElevated();

    // ELEVATED FILE ACCESS
    // Elevated, the settings folder still belongs to the unelevated user, so files are read and
    // written with their rights (see ElevationService.RunAsUser), and only on a drive-letter path:
    // never a UNC share (loopback SMB may authenticate with more than those rights) or a
    // \\?\GLOBALROOT path from a crafted HKCU value.
    private static void AsUser(Action action)
    {
        if (!IsElevated)
            action();
        else if (!SupportsElevation || !WindowBouncer.Services.ElevationService.RunAsUser(action))
            throw new UnauthorizedAccessException("The settings folder can't be used safely while elevated.");
    }

    // False when an elevated instance won't read or write the settings, so Run as administrator
    // can't work (e.g. %APPDATA% redirected to a network share).
    public static bool SupportsElevation { get; } = IsDriveLetterPath(SettingsDir);

    private static bool IsDriveLetterPath(string path)
    {
        var full = Path.GetFullPath(path);
        return full.Length >= 3 && char.IsAsciiLetter(full[0]) && full[1] == ':' && full[2] == '\\';
    }

    public void Load()
    {
        try
        {
            string? json = null;
            AsUser(() =>
            {
                if (File.Exists(SettingsPath))
                    json = File.ReadAllText(SettingsPath);
            });
            Current = json is null
                ? new AppSettings()
                : JsonSerializer.Deserialize(json, SettingsJsonContext.Default.AppSettings) ?? new AppSettings();
            // A hand-edited null would otherwise crash every start.
            Current.HotKeyCloseAll ??= new HotKeyConfig();
            Current.ExcludedProcessNames = [.. (Current.ExcludedProcessNames ?? []).Where(e => e is not null)];
            Current.ExcludedTitlePatterns = [.. (Current.ExcludedTitlePatterns ?? []).Where(e => e is not null)];
        }
        catch
        {
            Current = new AppSettings();
            // Elevated with a refused folder, don't touch it even to check.
            _loadFailed = (!IsElevated || SupportsElevation) && File.Exists(SettingsPath);
        }
    }

    public void Save()
    {
        try
        {
            AsUser(SaveCore);
        }
        catch
        {
            // Non-fatal: settings just won't persist
        }
    }

    private void SaveCore()
    {
        Directory.CreateDirectory(SettingsDir);
        if (_loadFailed)
        {
            // Throws (and skips the save) if the original still can't be read.
            File.Copy(SettingsPath, SettingsPath + ".bad", overwrite: true);
            _loadFailed = false;
        }
        var json = JsonSerializer.Serialize(Current, SettingsJsonContext.Default.AppSettings);
        // Write then rename, so a crash or power loss mid-write can't leave a truncated file.
        var tmp = SettingsPath + ".tmp";
        File.WriteAllText(tmp, json);
        File.Move(tmp, SettingsPath, overwrite: true);
    }

    // Adds a process to the exclude list and saves, unless an existing entry already covers it.
    public void AddExcludedProcess(string processName)
    {
        if (processName.Length == 0 || IsProcessExcluded(processName))
            return;
        // Replace the list instead of adding to it: GetWindowsAsync reads it on a worker thread.
        Current.ExcludedProcessNames = [.. Current.ExcludedProcessNames, EntryFor(processName)];
        Save();
    }

    private bool IsProcessExcluded(string processName)
        => Current.ExcludedProcessNames.Any(e => EntryMatchesProcess(e, processName));

    // The entry that EntryMatchesProcess maps back to processName. A "foo.exe.exe" image has the
    // process name "foo.exe", which needs one more ".exe" to survive the stripping below.
    public static string EntryFor(string processName)
        => processName.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) ? processName + ".exe" : processName;

    public static bool EntryMatchesProcess(string entry, string processName)
    {
        // Accept "chrome.exe" as typed from Task Manager; process names have no extension.
        var name = entry.Trim();
        if (name.EndsWith(".exe", StringComparison.OrdinalIgnoreCase))
            name = name[..^4];
        return string.Equals(processName, name, StringComparison.OrdinalIgnoreCase);
    }

    public bool IsExcluded(string processName, string windowTitle)
    {
        if (string.IsNullOrEmpty(processName) && string.IsNullOrEmpty(windowTitle))
            return false;

        if (IsProcessExcluded(processName))
            return true;

        foreach (var pattern in Current.ExcludedTitlePatterns)
        {
            if (string.IsNullOrEmpty(pattern))
                continue;
            // "*" and "?" make it a glob over the whole title; otherwise a substring match.
            bool match = pattern.AsSpan().IndexOfAny('*', '?') >= 0
                ? FileSystemName.MatchesSimpleExpression(pattern, windowTitle, ignoreCase: true)
                : windowTitle.Contains(pattern, StringComparison.OrdinalIgnoreCase);
            if (match)
                return true;
        }

        return false;
    }
}
