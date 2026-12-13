using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;

namespace LibreHaptics.Cs2Gsi;

public sealed record AutostartOperationResult(
    bool Success,
    string Method,
    string Location,
    string Message);

/// <summary>
/// Cross-platform OS login autostart manager and Steam Launch Options generator for LibreHaptics.Cs2Gsi.
/// Linux: systemd --user unit with XDG autostart .desktop fallback.
/// Windows: HKCU\Software\Microsoft\Windows\CurrentVersion\Run registry value (no Administrator rights required).
/// </summary>
public static class AutostartManager
{
    public const string SystemdUnitName = "librehaptics-cs2-gsi.service";
    public const string DesktopEntryFileName = "librehaptics-cs2-gsi.desktop";
    public const string WindowsRunValueName = "LibreHapticsCs2Gsi";

    public static string GetLinuxSystemdUnitPath(string? xdgConfigHome = null, string? homeDir = null)
    {
        string configRoot = ResolveLinuxConfigRoot(xdgConfigHome, homeDir);
        return Path.Combine(configRoot, "systemd", "user", SystemdUnitName);
    }

    public static string GetLinuxXdgAutostartPath(string? xdgConfigHome = null, string? homeDir = null)
    {
        string configRoot = ResolveLinuxConfigRoot(xdgConfigHome, homeDir);
        return Path.Combine(configRoot, "autostart", DesktopEntryFileName);
    }

    public static string? ResolveExecutablePath()
    {
        string? processPath = Environment.ProcessPath;
        if (string.IsNullOrWhiteSpace(processPath))
            return null;

        string fileNameNoExt = Path.GetFileNameWithoutExtension(processPath);
        if (string.Equals(fileNameNoExt, "dotnet", StringComparison.OrdinalIgnoreCase))
            return null;

        return Path.GetFullPath(processPath);
    }

    public static string BuildSystemdUnitContent(string executablePath, string? customConfigPath = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(executablePath);
        string execStart = BuildPosixExecArgs(executablePath, customConfigPath);

        var sb = new StringBuilder();
        sb.AppendLine("[Unit]");
        sb.AppendLine("Description=LibreHaptics Counter-Strike 2 GSI Haptics Bridge");
        sb.AppendLine("After=network-online.target");
        sb.AppendLine();
        sb.AppendLine("[Service]");
        sb.AppendLine("Type=simple");
        sb.AppendLine($"ExecStart={execStart}");
        sb.AppendLine("Restart=on-failure");
        sb.AppendLine("RestartSec=3");
        sb.AppendLine();
        sb.AppendLine("[Install]");
        sb.AppendLine("WantedBy=default.target");
        return sb.ToString();
    }

    public static string BuildXdgDesktopEntryContent(string executablePath, string? customConfigPath = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(executablePath);
        string execLine = BuildDesktopExecArgs(executablePath, customConfigPath);

        var sb = new StringBuilder();
        sb.AppendLine("[Desktop Entry]");
        sb.AppendLine("Type=Application");
        sb.AppendLine("Version=1.0");
        sb.AppendLine("Name=LibreHaptics CS2 GSI Bridge");
        sb.AppendLine("Comment=VAC-safe Counter-Strike 2 haptic feedback bridge for LibreHaptics");
        sb.AppendLine($"Exec={execLine}");
        sb.AppendLine("Terminal=false");
        sb.AppendLine("Categories=Game;Utility;");
        sb.AppendLine("X-GNOME-Autostart-enabled=true");
        return sb.ToString();
    }

    public static string BuildWindowsRunCommand(string executablePath, string? customConfigPath = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(executablePath);
        string exeQuoted = $"\"{executablePath.Trim()}\"";
        if (!string.IsNullOrWhiteSpace(customConfigPath))
        {
            return $"{exeQuoted} --config \"{Path.GetFullPath(customConfigPath.Trim())}\" --quiet";
        }
        return $"{exeQuoted} --quiet";
    }

    /// <summary>
    /// Generates a ready-to-paste Steam Launch Options command that starts the bridge with CS2 and stops it on exit.
    /// </summary>
    public static string BuildSteamLaunchOptions(string executablePath, string? customConfigPath = null, bool? overrideIsWindows = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(executablePath);
        bool isWindows = overrideIsWindows ?? OperatingSystem.IsWindows();

        if (isWindows)
        {
            string exeName = Path.GetFileName(executablePath.Trim().Replace('\\', '/'));
            string runArgs = BuildWindowsRunCommand(executablePath, customConfigPath);
            return $"cmd /c \"start \"\" /B {runArgs} & %command% & taskkill /IM {exeName} /F >nul 2>&1\"";
        }

        string posixCmd = BuildPosixExecArgs(executablePath, customConfigPath);
        return $"{posixCmd} & LH_PID=$!; trap \"kill $LH_PID 2>/dev/null\" EXIT; %command%";
    }

    public static AutostartOperationResult InstallAutostart(string? explicitExecutablePath = null, string? customConfigPath = null)
    {
        string? exe = !string.IsNullOrWhiteSpace(explicitExecutablePath)
            ? Path.GetFullPath(explicitExecutablePath.Trim())
            : ResolveExecutablePath();

        if (string.IsNullOrWhiteSpace(exe))
        {
            return new AutostartOperationResult(
                false,
                "none",
                string.Empty,
                "Cannot register autostart when launched via 'dotnet run'. Run the compiled LibreHaptics.Cs2Gsi executable directly.");
        }

        if (OperatingSystem.IsWindows())
        {
            string cmd = BuildWindowsRunCommand(exe, customConfigPath);
            if (!WindowsRunRegistry.SetValue(WindowsRunValueName, cmd, out string? error))
            {
                return new AutostartOperationResult(false, "windows-registry", @"HKCU\Software\Microsoft\Windows\CurrentVersion\Run", error ?? "Registry write failed.");
            }
            return new AutostartOperationResult(
                true,
                "windows-registry",
                $@"HKCU\Software\Microsoft\Windows\CurrentVersion\Run\{WindowsRunValueName}",
                "Registered Windows user login autostart (no Administrator rights required).");
        }

        if (OperatingSystem.IsLinux())
        {
            return InstallLinuxAutostart(exe, customConfigPath);
        }

        return new AutostartOperationResult(false, "unsupported", string.Empty, "Autostart installation is supported on Linux and Windows.");
    }

    public static AutostartOperationResult UninstallAutostart()
    {
        if (OperatingSystem.IsWindows())
        {
            bool removed = WindowsRunRegistry.DeleteValue(WindowsRunValueName, out string? error);
            if (!removed && !string.IsNullOrEmpty(error))
            {
                return new AutostartOperationResult(false, "windows-registry", @"HKCU\Software\Microsoft\Windows\CurrentVersion\Run", error);
            }
            return new AutostartOperationResult(
                true,
                "windows-registry",
                $@"HKCU\Software\Microsoft\Windows\CurrentVersion\Run\{WindowsRunValueName}",
                removed ? "Removed Windows login autostart entry." : "Windows login autostart entry was not present.");
        }

        if (OperatingSystem.IsLinux())
        {
            return UninstallLinuxAutostart();
        }

        return new AutostartOperationResult(false, "unsupported", string.Empty, "Autostart removal is supported on Linux and Windows.");
    }

    private static AutostartOperationResult InstallLinuxAutostart(string executablePath, string? customConfigPath)
    {
        string unitPath = GetLinuxSystemdUnitPath();
        string desktopPath = GetLinuxXdgAutostartPath();

        // Prefer systemd --user when available (auto-restarts on failure and handles SIGTERM cleanly)
        if (TryRunSystemctl("--user", "show-environment"))
        {
            string? unitDir = Path.GetDirectoryName(unitPath);
            if (!string.IsNullOrEmpty(unitDir))
                Directory.CreateDirectory(unitDir);

            string unitContent = BuildSystemdUnitContent(executablePath, customConfigPath);
            WriteFileAtomic(unitPath, unitContent);

            // Remove any stale XDG autostart entry so we do not launch duplicate instances
            try { if (File.Exists(desktopPath)) File.Delete(desktopPath); } catch { }

            if (TryRunSystemctl("--user", "daemon-reload") &&
                TryRunSystemctl("--user", "enable", "--now", SystemdUnitName))
            {
                return new AutostartOperationResult(
                    true,
                    "systemd-user",
                    unitPath,
                    $"Installed and started systemd user service '{SystemdUnitName}'.");
            }
        }

        // Fallback: XDG Autostart .desktop entry
        string? autostartDir = Path.GetDirectoryName(desktopPath);
        if (!string.IsNullOrEmpty(autostartDir))
            Directory.CreateDirectory(autostartDir);

        string desktopContent = BuildXdgDesktopEntryContent(executablePath, customConfigPath);
        WriteFileAtomic(desktopPath, desktopContent);

        return new AutostartOperationResult(
            true,
            "xdg-autostart",
            desktopPath,
            "Installed XDG autostart desktop entry (starts automatically on desktop login).");
    }

    private static AutostartOperationResult UninstallLinuxAutostart()
    {
        string unitPath = GetLinuxSystemdUnitPath();
        string desktopPath = GetLinuxXdgAutostartPath();
        bool removedAny = false;

        if (File.Exists(unitPath))
        {
            _ = TryRunSystemctl("--user", "disable", "--now", SystemdUnitName);
            File.Delete(unitPath);
            _ = TryRunSystemctl("--user", "daemon-reload");
            removedAny = true;
        }

        if (File.Exists(desktopPath))
        {
            File.Delete(desktopPath);
            removedAny = true;
        }

        return new AutostartOperationResult(
            true,
            "linux-autostart",
            removedAny ? unitPath : desktopPath,
            removedAny ? "Removed Linux autostart service / desktop entry." : "No Linux autostart entry was installed.");
    }

    private static string ResolveLinuxConfigRoot(string? xdgConfigHome, string? homeDir)
    {
        string? xdg = xdgConfigHome ?? Environment.GetEnvironmentVariable("XDG_CONFIG_HOME");
        if (!string.IsNullOrWhiteSpace(xdg))
            return xdg.Trim();

        string home = homeDir ?? Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        return Path.Combine(home, ".config");
    }

    private static string BuildPosixExecArgs(string executablePath, string? customConfigPath)
    {
        string exe = QuoteDouble(executablePath.Trim());
        if (!string.IsNullOrWhiteSpace(customConfigPath))
        {
            return $"{exe} --config {QuoteDouble(Path.GetFullPath(customConfigPath.Trim()))} --quiet";
        }
        return $"{exe} --quiet";
    }

    private static string BuildDesktopExecArgs(string executablePath, string? customConfigPath)
    {
        string exe = QuoteDesktop(executablePath.Trim());
        if (!string.IsNullOrWhiteSpace(customConfigPath))
        {
            return $"{exe} --config {QuoteDesktop(Path.GetFullPath(customConfigPath.Trim()))} --quiet";
        }
        return $"{exe} --quiet";
    }

    private static string QuoteDouble(string value) =>
        "\"" + value.Replace("\\", "\\\\", StringComparison.Ordinal).Replace("\"", "\\\"", StringComparison.Ordinal) + "\"";

    private static string QuoteDesktop(string value) =>
        "\"" + value.Replace("\\", "\\\\", StringComparison.Ordinal)
                    .Replace("\"", "\\\"", StringComparison.Ordinal)
                    .Replace("%", "%%", StringComparison.Ordinal) + "\"";

    private static void WriteFileAtomic(string destPath, string content)
    {
        string tmp = destPath + ".lh_tmp_" + Guid.NewGuid().ToString("N");
        try
        {
            File.WriteAllText(tmp, content, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
            File.Move(tmp, destPath, overwrite: true);
        }
        catch
        {
            try { if (File.Exists(tmp)) File.Delete(tmp); } catch { }
            throw;
        }
    }

    private static bool TryRunSystemctl(params string[] args)
    {
        try
        {
            var psi = new ProcessStartInfo("systemctl")
            {
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                CreateNoWindow = true
            };
            foreach (string a in args) psi.ArgumentList.Add(a);

            using Process? proc = Process.Start(psi);
            if (proc == null) return false;
            if (!proc.WaitForExit(5000))
            {
                try { proc.Kill(entireProcessTree: true); } catch { }
                return false;
            }
            return proc.ExitCode == 0;
        }
        catch
        {
            return false;
        }
    }

    /// <summary>
    /// Zero-dependency Windows HKCU Run registry writer via advapi32.dll.
    /// </summary>
    private static class WindowsRunRegistry
    {
        private static readonly nint HkeyCurrentUser = unchecked((nint)0x80000001);
        private const string RunSubKey = @"Software\Microsoft\Windows\CurrentVersion\Run";
        private const uint KeyWrite = 0x20006;
        private const uint RegSz = 1;
        private const int ErrorFileNotFound = 2;

        [DllImport("advapi32.dll", CharSet = CharSet.Unicode, SetLastError = false)]
        private static extern int RegCreateKeyExW(
            nint hKey,
            string lpSubKey,
            uint reserved,
            string? lpClass,
            uint dwOptions,
            uint samDesired,
            nint lpSecurityAttributes,
            out nint phkResult,
            out uint lpdwDisposition);

        [DllImport("advapi32.dll", CharSet = CharSet.Unicode, SetLastError = false)]
        private static extern int RegSetValueExW(
            nint hKey,
            string lpValueName,
            uint reserved,
            uint dwType,
            byte[] lpData,
            uint cbData);

        [DllImport("advapi32.dll", CharSet = CharSet.Unicode, SetLastError = false)]
        private static extern int RegDeleteValueW(
            nint hKey,
            string lpValueName);

        [DllImport("advapi32.dll", SetLastError = false)]
        private static extern int RegCloseKey(nint hKey);

        public static bool SetValue(string valueName, string command, out string? error)
        {
            error = null;
            if (!OperatingSystem.IsWindows())
            {
                error = "Windows registry autostart is only supported on Windows.";
                return false;
            }

            nint hKey = 0;
            try
            {
                int rc = RegCreateKeyExW(HkeyCurrentUser, RunSubKey, 0, null, 0, KeyWrite, 0, out hKey, out _);
                if (rc != 0 || hKey == 0)
                {
                    error = $"Failed to open HKCU Run registry key (Win32 error {rc}).";
                    return false;
                }

                byte[] bytes = Encoding.Unicode.GetBytes(command + "\0");
                int setRc = RegSetValueExW(hKey, valueName, 0, RegSz, bytes, (uint)bytes.Length);
                if (setRc != 0)
                {
                    error = $"Failed to write autostart registry value (Win32 error {setRc}).";
                    return false;
                }
                return true;
            }
            catch (Exception ex)
            {
                error = ex.Message;
                return false;
            }
            finally
            {
                if (hKey != 0)
                {
                    try { RegCloseKey(hKey); } catch { }
                }
            }
        }

        public static bool DeleteValue(string valueName, out string? error)
        {
            error = null;
            if (!OperatingSystem.IsWindows())
            {
                error = "Windows registry autostart is only supported on Windows.";
                return false;
            }

            nint hKey = 0;
            try
            {
                int rc = RegCreateKeyExW(HkeyCurrentUser, RunSubKey, 0, null, 0, KeyWrite, 0, out hKey, out _);
                if (rc != 0 || hKey == 0)
                {
                    error = $"Failed to open HKCU Run registry key (Win32 error {rc}).";
                    return false;
                }

                int delRc = RegDeleteValueW(hKey, valueName);
                if (delRc == ErrorFileNotFound)
                    return false;
                if (delRc != 0)
                {
                    error = $"Failed to remove autostart registry value (Win32 error {delRc}).";
                    return false;
                }
                return true;
            }
            catch (Exception ex)
            {
                error = ex.Message;
                return false;
            }
            finally
            {
                if (hKey != 0)
                {
                    try { RegCloseKey(hKey); } catch { }
                }
            }
        }
    }
}
