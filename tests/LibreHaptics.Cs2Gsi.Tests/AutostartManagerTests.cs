using Xunit;

namespace LibreHaptics.Cs2Gsi.Tests;

public sealed class AutostartManagerTests
{
    [Fact]
    public void BuildSystemdUnitContent_ContainsExecStartAndRestartPolicy()
    {
        string unit = AutostartManager.BuildSystemdUnitContent("/opt/lh/LibreHaptics.Cs2Gsi");
        Assert.Contains("ExecStart=\"/opt/lh/LibreHaptics.Cs2Gsi\" --quiet", unit);
        Assert.Contains("Restart=on-failure", unit);
        Assert.Contains("WantedBy=default.target", unit);

        string unitWithCfg = AutostartManager.BuildSystemdUnitContent("/opt/lh/LibreHaptics.Cs2Gsi", "/tmp/custom.json");
        Assert.Contains("--config", unitWithCfg);
        Assert.Contains("custom.json", unitWithCfg);
    }

    [Fact]
    public void BuildXdgDesktopEntryContent_FormatsExecAndAutostartFlags()
    {
        string entry = AutostartManager.BuildXdgDesktopEntryContent("/opt/lh/LibreHaptics.Cs2Gsi");
        Assert.Contains("[Desktop Entry]", entry);
        Assert.Contains("Exec=\"/opt/lh/LibreHaptics.Cs2Gsi\" --quiet", entry);
        Assert.Contains("Terminal=false", entry);
        Assert.Contains("X-GNOME-Autostart-enabled=true", entry);
    }

    [Fact]
    public void BuildSteamLaunchOptions_GeneratesValidLinuxAndWindowsWrappers()
    {
        string linuxCmd = AutostartManager.BuildSteamLaunchOptions("/opt/lh/LibreHaptics.Cs2Gsi", overrideIsWindows: false);
        Assert.Contains("\"/opt/lh/LibreHaptics.Cs2Gsi\" --quiet &", linuxCmd);
        Assert.Contains("trap \"kill $LH_PID 2>/dev/null\" EXIT", linuxCmd);
        Assert.Contains("%command%", linuxCmd);

        string winCmd = AutostartManager.BuildSteamLaunchOptions(@"C:\Tools\LibreHaptics.Cs2Gsi.exe", overrideIsWindows: true);
        Assert.Contains("LibreHaptics.Cs2Gsi.exe", winCmd);
        Assert.Contains("%command%", winCmd);
        Assert.Contains("taskkill /IM LibreHaptics.Cs2Gsi.exe /F", winCmd);
    }

    [Fact]
    public void LinuxPaths_HonorXdgConfigHome()
    {
        string unitPath = AutostartManager.GetLinuxSystemdUnitPath(xdgConfigHome: "/tmp/xdg_test");
        string desktopPath = AutostartManager.GetLinuxXdgAutostartPath(xdgConfigHome: "/tmp/xdg_test");

        Assert.Equal(Path.Combine("/tmp/xdg_test", "systemd", "user", AutostartManager.SystemdUnitName), unitPath);
        Assert.Equal(Path.Combine("/tmp/xdg_test", "autostart", AutostartManager.DesktopEntryFileName), desktopPath);
    }
}
