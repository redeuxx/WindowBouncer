using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Security;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Text;
using System.Xml.Linq;
using Microsoft.Win32.SafeHandles;

namespace WindowBouncer.Services;

internal static class ElevationService
{
    private const string TaskName = "WindowBouncer";

    // Passed by the scheduled task so a relaunched instance knows not to redirect again.
    public const string FromTaskArg = "/FROMTASK";

    // Full path, so neither the current directory nor an HKCU App Paths entry can supply it.
    private static readonly string SchtasksPath = Path.Combine(Environment.SystemDirectory, "schtasks.exe");

    public static bool IsElevated()
    {
        using var identity = WindowsIdentity.GetCurrent();
        return new WindowsPrincipal(identity).IsInRole(WindowsBuiltInRole.Administrator);
    }

    // USER-RIGHTS FILE ACCESS
    // Any same-user process can start the elevated instance through the task, and can swap a
    // folder it owns for a junction or symlink, turning an elevated write there into an admin
    // write to any file. RunAsUser runs action impersonating a copy of this process's token with
    // the admin groups deny-only, no privileges and medium integrity, so files are reached with
    // the user's own rights. Returns false, without running action, if that token can't be made.
    public static unsafe bool RunAsUser(Action action)
    {
        using var self = WindowsIdentity.GetCurrent(
            TokenAccessLevels.Duplicate | TokenAccessLevels.Query | TokenAccessLevels.AdjustDefault);

        // UAC filters more than Administrators (Domain Admins, Backup Operators and others): deny
        // every group the linked unelevated token lacks. With no linked token (UAC off), deny
        // Administrators alone.
        var deny = new HashSet<SecurityIdentifier> { new(WellKnownSidType.BuiltinAdministratorsSid, null) };
        if (LinkedTokenGroups(self) is { } unelevated)
            foreach (var g in self.Groups ?? [])
                if (g is SecurityIdentifier s && !unelevated.Contains(s))
                    deny.Add(s);

        // Pinned SIDs: the deny list, then the medium integrity label, then the user (owner).
        var sids = deny.Append(new SecurityIdentifier("S-1-16-8192")).Append(self.User!)
            .Select(SidBytes).Select(b => GCHandle.Alloc(b, GCHandleType.Pinned)).ToArray();
        SafeAccessTokenHandle token;
        try
        {
            var denyList = sids[..deny.Count].Select(h => new SidAndAttributes { Sid = h.AddrOfPinnedObject() }).ToArray();
            if (!CreateRestrictedToken(self.AccessToken, DisableMaxPrivilege, (uint)denyList.Length, denyList, 0, 0, 0, 0, out token))
                return false;
            var label = new SidAndAttributes { Sid = sids[^2].AddrOfPinnedObject(), Attributes = SeGroupIntegrity };
            // The default owner is Administrators, which is deny-only now.
            var owner = sids[^1].AddrOfPinnedObject();
            if (!SetTokenInformation(token, TokenIntegrityLevel, (nint)(&label), (uint)(sizeof(SidAndAttributes) + ((byte[])sids[^2].Target!).Length))
                || !SetTokenInformation(token, TokenOwner, (nint)(&owner), (uint)sizeof(nint)))
            {
                token.Dispose();
                return false;
            }
        }
        finally
        {
            foreach (var h in sids) h.Free();
        }

        using (token)
            WindowsIdentity.RunImpersonated(token, action);
        return true;
    }

    // Enabled groups of the unelevated token linked to this elevated one, or null if there is none.
    private static HashSet<SecurityIdentifier>? LinkedTokenGroups(WindowsIdentity self)
    {
        // TOKEN_LINKED_TOKEN is a single handle, so the out handle is the whole buffer.
        if (!GetTokenInformation(self.AccessToken, TokenLinkedToken, out var linked, (uint)nint.Size, out _))
        {
            linked.Dispose();
            return null;
        }
        using (linked)
        using (var identity = new WindowsIdentity(linked.DangerousGetHandle()))
            return identity.Groups?.OfType<SecurityIdentifier>().ToHashSet();
    }

    private static byte[] SidBytes(SecurityIdentifier sid)
    {
        var bytes = new byte[sid.BinaryLength];
        sid.GetBinaryForm(bytes, 0);
        return bytes;
    }

    private const uint DisableMaxPrivilege = 0x1;
    private const uint SeGroupIntegrity = 0x20;
    private const int TokenOwner = 4;
    private const int TokenLinkedToken = 19;
    private const int TokenIntegrityLevel = 25;

    [StructLayout(LayoutKind.Sequential)]
    private struct SidAndAttributes
    {
        public nint Sid;
        public uint Attributes;
    }

    [DllImport("advapi32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CreateRestrictedToken(SafeAccessTokenHandle existingToken, uint flags,
        uint disableSidCount, SidAndAttributes[] sidsToDisable, uint deletePrivilegeCount, nint privilegesToDelete,
        uint restrictedSidCount, nint sidsToRestrict, out SafeAccessTokenHandle newToken);

    [DllImport("advapi32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetTokenInformation(SafeAccessTokenHandle token, int infoClass, nint info, uint length);

    [DllImport("advapi32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetTokenInformation(SafeAccessTokenHandle token, int infoClass,
        out SafeAccessTokenHandle linkedToken, uint length, out uint returnLength);

    // Returns true only when a task named TaskName exists AND its arguments reference
    // this executable, preventing a malicious same-named task from being launched elevated.
    public static bool IsTaskRegistered() => RegisteredTaskArguments() is not null;

    // Tasks registered by an older version keep that version's command line, without variables
    // cleared since. Rewrite an outdated one. Call only when elevated: it needs no UAC prompt then.
    public static void UpdateTask(bool startWithWindows)
    {
        if (RegisteredTaskArguments() is { } current
            && !string.Equals(current, BuildTaskArguments(Environment.ProcessPath!, startWithWindows), StringComparison.OrdinalIgnoreCase))
            RegisterTask(Environment.ProcessPath!, startWithWindows);
    }

    // The arguments of the task that launches this executable, or null if there is none.
    private static string? RegisteredTaskArguments()
    {
        try
        {
            var exePath = Environment.ProcessPath;
            if (string.IsNullOrEmpty(exePath))
                return null;

            using var p = Process.Start(new ProcessStartInfo
            {
                FileName = SchtasksPath,
                Arguments = $"/query /tn \"{TaskName}\" /xml ONE",
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true
            });

            if (p is null) return null;
            var xml = p.StandardOutput.ReadToEnd();
            p.WaitForExit();

            if (p.ExitCode != 0)
                return null;

            // Empty or malformed XML throws here and lands in the catch below.
            XNamespace ns = "http://schemas.microsoft.com/windows/2004/02/mit/task";
            var arguments = XDocument.Parse(xml).Descendants(ns + "Arguments").FirstOrDefault()?.Value;
            return arguments?.Contains(exePath, StringComparison.OrdinalIgnoreCase) == true ? arguments : null;
        }
        catch { return null; }
    }

    // INSTALL LOCATION CHECK
    // The task runs exePath at high integrity without a UAC prompt, and any same-user process
    // can start it with "schtasks /run". That is only safe when non-admins cannot replace the
    // exe or anything it loads, e.g. Program Files or the MSIX WindowsApps folder. A per-user
    // install under %LOCALAPPDATA% fails this check.

    private const FileSystemRights AppDirWriteRights =
        FileSystemRights.WriteData | FileSystemRights.AppendData | FileSystemRights.WriteExtendedAttributes |
        FileSystemRights.Delete | FileSystemRights.DeleteSubdirectoriesAndFiles |
        FileSystemRights.ChangePermissions | FileSystemRights.TakeOwnership;

    // On ancestor folders only rights that allow removing or renaming an existing child count.
    // Creating new folders (e.g. under C:\) is normal and harmless here.
    private const FileSystemRights AncestorWriteRights =
        FileSystemRights.Delete | FileSystemRights.DeleteSubdirectoriesAndFiles |
        FileSystemRights.ChangePermissions | FileSystemRights.TakeOwnership;

    private const int GenericWriteOrAll = 0x40000000 | 0x10000000;

    public static bool IsInstallLocationProtected(string? exePath)
    {
        try
        {
            if (string.IsNullOrEmpty(exePath)) return false;
            exePath = Path.GetFullPath(exePath);
            var appDir = Path.GetDirectoryName(exePath);
            if (string.IsNullOrEmpty(appDir)) return false;

            // MSIX packages live under a TrustedInstaller-owned folder whose ACL users can't read.
            var windowsApps = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "WindowsApps") + Path.DirectorySeparatorChar;
            if (exePath.StartsWith(windowsApps, StringComparison.OrdinalIgnoreCase))
                return true;

            var sids = NonAdminSids();

            // Delete on an ancestor matters because it allows renaming that folder inside its
            // parent. A drive root has no parent and can't be renamed, so Delete there is moot
            // (some images, e.g. Windows Sandbox, grant Authenticated Users Modify on C:\).
            for (var d = new DirectoryInfo(appDir).Parent; d is not null; d = d.Parent)
                if (Grants(d.GetAccessControl(), sids, d.Parent is null ? AncestorWriteRights & ~FileSystemRights.Delete : AncestorWriteRights))
                    return false;

            if (Grants(new DirectoryInfo(appDir).GetAccessControl(), sids, AppDirWriteRights))
                return false;

            foreach (var entry in new DirectoryInfo(appDir).EnumerateFileSystemInfos("*", SearchOption.AllDirectories))
            {
                FileSystemSecurity sec = entry is DirectoryInfo di ? di.GetAccessControl() : ((FileInfo)entry).GetAccessControl();
                if (Grants(sec, sids, AppDirWriteRights))
                    return false;
            }

            return true;
        }
        catch { return false; }
    }

    // The current user and every group in their token, minus Administrators, plus the broad
    // groups any local user belongs to. Rights held by these SIDs are reachable without UAC.
    private static HashSet<SecurityIdentifier> NonAdminSids()
    {
        using var identity = WindowsIdentity.GetCurrent();
        var sids = new HashSet<SecurityIdentifier>
        {
            new(WellKnownSidType.WorldSid, null),
            new(WellKnownSidType.AuthenticatedUserSid, null),
            new(WellKnownSidType.BuiltinUsersSid, null),
            new(WellKnownSidType.InteractiveSid, null),
        };
        if (identity.User is not null) sids.Add(identity.User);
        foreach (var g in identity.Groups ?? [])
            if (g is SecurityIdentifier s) sids.Add(s);
        sids.Remove(new SecurityIdentifier(WellKnownSidType.BuiltinAdministratorsSid, null));
        return sids;
    }

    // Deny entries are ignored, so this errs toward "writable".
    private static bool Grants(FileSystemSecurity sec, HashSet<SecurityIdentifier> sids, FileSystemRights rights)
    {
        // An owner can always rewrite the DACL.
        if (sec.GetOwner(typeof(SecurityIdentifier)) is SecurityIdentifier owner && sids.Contains(owner))
            return true;

        foreach (FileSystemAccessRule rule in sec.GetAccessRules(true, true, typeof(SecurityIdentifier)))
        {
            if (rule.AccessControlType != AccessControlType.Allow) continue;
            if (rule.PropagationFlags.HasFlag(PropagationFlags.InheritOnly)) continue;
            if (rule.IdentityReference is not SecurityIdentifier sid || !sids.Contains(sid)) continue;
            if (((int)rule.FileSystemRights & ((int)rights | GenericWriteOrAll)) != 0)
                return true;
        }
        return false;
    }

    // Registers a scheduled task that runs the app elevated. Triggers UAC once.
    // Returns false if the install location is not protected, the user cancels UAC,
    // or registration fails.
    public static bool RegisterTask(string exePath, bool startWithWindows)
    {
        // cmd expands %...% even inside quotes, so a '%' in the path would let a user-defined
        // variable inject commands into the elevated task (see TASK XML).
        if (exePath.Contains('%') || !IsInstallLocationProtected(exePath))
            return false;

        // Elevated, %TEMP% comes from HKCU, and a junction in it could be repointed between our
        // write and schtasks' read. Use the admin-only SystemTemp there, or Windows\Temp on builds
        // without it, where users can't list the folder or touch files they didn't create.
        var tempDir = Path.GetTempPath();
        if (IsElevated())
        {
            var windows = Path.GetDirectoryName(Environment.SystemDirectory)!;
            tempDir = Path.Combine(windows, "SystemTemp");
            if (!Directory.Exists(tempDir))
                tempDir = Path.Combine(windows, "Temp");
        }
        var xmlPath = Path.Combine(tempDir, Path.GetRandomFileName());
        try
        {
            var bytes = Encoding.Unicode.GetPreamble()
                .Concat(Encoding.Unicode.GetBytes(BuildTaskXml(exePath, startWithWindows))).ToArray();

            using (var w = new FileStream(xmlPath, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                w.Write(bytes);

            // %TEMP% is writable by every process of this user, and the UAC prompt can stay open
            // for a while. Hold a read-only handle that denies other writers until schtasks has
            // read the file, and confirm nobody changed it before the handle was taken.
            using var guard = new FileStream(xmlPath, FileMode.Open, FileAccess.Read, FileShare.Read);
            if (guard.Length != bytes.Length) return false;
            var onDisk = new byte[bytes.Length];
            guard.ReadExactly(onDisk);
            if (!onDisk.AsSpan().SequenceEqual(bytes)) return false;

            using var p = Process.Start(new ProcessStartInfo
            {
                FileName = SchtasksPath,
                Arguments = $"/create /tn \"{TaskName}\" /xml \"{xmlPath}\" /f",
                UseShellExecute = true,
                Verb = "runas",
                WindowStyle = ProcessWindowStyle.Hidden
            });
            p?.WaitForExit();
            return p?.ExitCode == 0;
        }
        catch { return false; }
        finally
        {
            try { File.Delete(xmlPath); } catch { }
        }
    }

    public static void UnregisterTask()
    {
        try
        {
            using var p = Process.Start(new ProcessStartInfo
            {
                FileName = SchtasksPath,
                Arguments = $"/delete /tn \"{TaskName}\" /f",
                UseShellExecute = false,
                CreateNoWindow = true
            });
            p?.WaitForExit();
        }
        catch { }
    }

    // Returns true when Task Scheduler accepted the run request.
    public static bool LaunchViaTask()
    {
        try
        {
            using var p = Process.Start(new ProcessStartInfo
            {
                FileName = SchtasksPath,
                Arguments = $"/run /tn \"{TaskName}\"",
                UseShellExecute = false,
                CreateNoWindow = true
            });
            p?.WaitForExit();
            return p?.ExitCode == 0;
        }
        catch { return false; }
    }

    // TASK XML

    // The task runs with the user's environment, which any same-user process can set through
    // HKCU\Environment. Before starting the exe, clear the .NET variables that load code (profilers,
    // diagnostic ports, custom GC, extra deps, app-local ICU) or write a file to a path of the
    // user's choice (host and event traces, JIT output, dumps), and turn runtime diagnostics off,
    // which alone doesn't stop those writes. Pin PATH and the system folder variables too: the
    // .NET host loads assemblies from ProgramFiles(x86)\coreservicing before the app's own folder,
    // and creates marker files under ProgramData.
    // /d skips the user's AutoRun. /e:on and /v:off override HKCU EnableExtensions (without
    // extensions every quoted set below fails silently) and DelayedExpansion (which would expand
    // !...! in the path).
    // The command line must never contain '%': cmd expands %...% before running anything, and a
    // user-defined variable whose name matches the text between two '%' would inject commands.
    // Known-vector list, not exhaustive; extend it if the runtime adds new load or output knobs.
    // The runtime reads each of its settings with a DOTNET_ and a COMPlus_ prefix.
    private static readonly string[] RuntimeSettings =
    [
        "DiagnosticPorts", "DefaultDiagnosticPortSuspend", "EnableDiagnostics",
        "GCName", "GCPath", "AltJit", "AltJitName",
        "EnableEventPipe", "EventPipeOutputPath", "EventPipeConfig",
        "JitStdOutFile", "StressLog", "StressLogFilename",
        "DbgEnableMiniDump", "DbgMiniDumpName",
        "JitTimeLogFile", "JitTimeLogCsv", "JitFuncInfoLogFile", "JitMeasureNowayAssertFile",
        "ReadyToRunLogFile", "MultiCoreJitProfile", "GCGenAnalysisGen", "NativeImageSearchPaths",
        "PerfMapEnabled", "PerfMapJitDumpPath", "WritePGOData", "PGODataPath",
    ];

    private static readonly string[] ClearedVariables =
    [
        "DOTNET_STARTUP_HOOKS", "DOTNET_ADDITIONAL_DEPS", "DOTNET_SHARED_STORE",
        "CORECLR_ENABLE_NOTIFICATION_PROFILERS", "CORECLR_NOTIFICATION_PROFILERS", "CORECLR_NOTIFICATION_PROFILERS_64",
        "CORECLR_ENABLE_PROFILING", "CORECLR_PROFILER", "CORECLR_PROFILER_PATH",
        "CORECLR_PROFILER_PATH_32", "CORECLR_PROFILER_PATH_64", "CORECLR_PROFILER_PATH_ARM64",
        "COR_ENABLE_PROFILING", "COR_PROFILER", "COR_PROFILER_PATH",
        "DOTNET_HOST_TRACE", "DOTNET_HOST_TRACEFILE", "COREHOST_TRACE", "COREHOST_TRACEFILE",
        "DOTNET_SYSTEM_GLOBALIZATION_APPLOCALICU",
        .. RuntimeSettings.SelectMany(s => new[] { "DOTNET_" + s, "COMPlus_" + s }),
    ];

    private static string ScrubEnvironment
    {
        get
        {
            var sys = Environment.GetFolderPath(Environment.SpecialFolder.System);
            var win = Environment.GetFolderPath(Environment.SpecialFolder.Windows);
            var clears = string.Join(" & ", ClearedVariables.Select(v => $"set \"{v}=\""));
            var pf = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles);
            var pf86 = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86);
            var pd = Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData);
            return $"{clears} & set \"DOTNET_EnableDiagnostics=0\" & set \"PATH={sys};{win};{sys}\\Wbem\""
                + $" & set \"SystemRoot={win}\" & set \"windir={win}\" & set \"ProgramFiles={pf}\" & set \"ProgramFiles(x86)={pf86}\" & set \"ProgramData={pd}\"";
        }
    }

    private static string BuildTaskArguments(string exePath, bool startWithWindows)
    {
        // SELF-HEALING ACTION
        // If the target exe is missing (e.g. MSIX uninstall, manual move), delete the task
        // instead of failing on every fire. Runs elevated, so schtasks /delete needs no UAC.
        var appArgs = FromTaskArg + (startWithWindows ? " /NOUI" : string.Empty);
        return $"""/d /e:on /v:off /c {ScrubEnvironment} & if exist "{exePath}" ( start "" "{exePath}" {appArgs} ) else ( "{SchtasksPath}" /delete /tn "{TaskName}" /f )""";
    }

    private static string BuildTaskXml(string exePath, bool startWithWindows)
    {
        var username = SecurityElement.Escape(WindowsIdentity.GetCurrent().Name)!;

        var triggers = startWithWindows
            ? $"""
              <Triggers>
                  <LogonTrigger>
                    <Enabled>true</Enabled>
                    <UserId>{username}</UserId>
                  </LogonTrigger>
                </Triggers>
              """
            : "<Triggers/>";

        var escapedCmdLine = SecurityElement.Escape(BuildTaskArguments(exePath, startWithWindows))!;
        var cmdExe = SecurityElement.Escape(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.System), "cmd.exe"))!;

        return $"""
            <?xml version="1.0" encoding="UTF-16"?>
            <Task version="1.2" xmlns="http://schemas.microsoft.com/windows/2004/02/mit/task">
              {triggers}
              <Principals>
                <Principal id="Author">
                  <UserId>{username}</UserId>
                  <LogonType>InteractiveToken</LogonType>
                  <RunLevel>HighestAvailable</RunLevel>
                </Principal>
              </Principals>
              <Settings>
                <MultipleInstancesPolicy>IgnoreNew</MultipleInstancesPolicy>
                <DisallowStartIfOnBatteries>false</DisallowStartIfOnBatteries>
                <StopIfGoingOnBatteries>false</StopIfGoingOnBatteries>
                <ExecutionTimeLimit>PT0S</ExecutionTimeLimit>
                <Hidden>true</Hidden>
              </Settings>
              <Actions Context="Author">
                <Exec>
                  <Command>{cmdExe}</Command>
                  <Arguments>{escapedCmdLine}</Arguments>
                </Exec>
              </Actions>
            </Task>
            """;
    }
}
