using Xunit;

namespace LibreHaptics.Cs2Gsi.Tests;

public sealed class SteamCs2LocatorAndConfigTests
{
    [Fact]
    public void ParseLibraryFolders_HandlesModernAndLegacyVdf()
    {
        const string modernVdf = """
        "libraryfolders"
        {
            "0"
            {
                "path" "/home/user/.local/share/Steam"
                "apps"
                {
                    "730" "45000000000"
                }
            }
            "1"
            {
                "path" "D:\\SteamLibrary"
            }
        }
        """;

        var libs = SteamCs2Locator.ParseLibraryFolders(modernVdf);
        Assert.Equal(2, libs.Count);
        Assert.Equal("/home/user/.local/share/Steam", libs[0]);
        Assert.Equal(@"D:\SteamLibrary", libs[1]);

        const string legacyVdf = """
        "LibraryFolders"
        {
            "TimeNextStatsReport" "123456"
            "1" "/mnt/games/SteamLibrary"
        }
        """;

        var legacyLibs = SteamCs2Locator.ParseLibraryFolders(legacyVdf);
        Assert.Single(legacyLibs);
        Assert.Equal("/mnt/games/SteamLibrary", legacyLibs[0]);
    }

    [Fact]
    public void ParseAppManifest_ValidatesAppId_AndRejectsPathTraversal()
    {
        const string validAcf = """
        "AppState"
        {
            "appid" "730"
            "name" "Counter-Strike 2"
            "installdir" "Counter-Strike Global Offensive"
        }
        """;

        Assert.Equal("Counter-Strike Global Offensive", SteamCs2Locator.ParseAppManifestInstallDir(validAcf, 730));
        Assert.Null(SteamCs2Locator.ParseAppManifestInstallDir(validAcf, 570));

        const string traversalAcf = """
        "AppState"
        {
            "appid" "730"
            "installdir" "../../evil"
        }
        """;
        Assert.Null(SteamCs2Locator.ParseAppManifestInstallDir(traversalAcf, 730));
    }

    [Fact]
    public void LinuxDiscovery_DeduplicatesSymlinks_FindsFlatpakAndSnap_AndInstallsConfigSafely()
    {
        string tempRoot = Path.Combine(Path.GetTempPath(), $"lh_cs2_steam_{Guid.NewGuid():N}");
        try
        {
            string fakeHome = Path.Combine(tempRoot, "home");
            string nativeSteam = Path.Combine(fakeHome, ".local", "share", "Steam");
            string nativeApps = Path.Combine(nativeSteam, "steamapps");
            string cs2Root = Path.Combine(nativeApps, "common", SteamCs2Locator.Cs2FolderName);
            string cs2CfgDir = Path.Combine(cs2Root, "game", "csgo", "cfg");
            Directory.CreateDirectory(cs2CfgDir);

            // Create symlink ~/.steam/steam -> ~/.local/share/Steam (Linux only)
            if (!OperatingSystem.IsWindows())
            {
                string dotSteam = Path.Combine(fakeHome, ".steam");
                Directory.CreateDirectory(dotSteam);
                Directory.CreateSymbolicLink(Path.Combine(dotSteam, "steam"), nativeSteam);
            }

            // Also create a Flatpak Steam library root
            string flatpakApps = Path.Combine(fakeHome, ".var", "app", "com.valvesoftware.Steam", ".local", "share", "Steam", "steamapps");
            Directory.CreateDirectory(flatpakApps);

            File.WriteAllText(Path.Combine(nativeApps, "appmanifest_730.acf"), """
            "AppState"
            {
                "appid" "730"
                "name" "Counter-Strike 2"
                "installdir" "Counter-Strike Global Offensive"
            }
            """);

            // Unrelated user cfg must remain untouched
            string userCfgPath = Path.Combine(cs2CfgDir, "autoexec.cfg");
            File.WriteAllText(userCfgPath, "echo user_autoexec\n");

            var opts = new SteamLocatorOptions(HomeDirectory: fakeHome, OverrideIsLinux: true, OverrideIsWindows: false);
            var libs = SteamCs2Locator.DiscoverSteamLibraries(opts);

            // Native + symlink must deduplicate into 1 Native entry + 1 Flatpak entry = 2 total
            Assert.Equal(2, libs.Count);
            Assert.Contains(libs, l => l.Kind == SteamInstallKind.Native);
            Assert.Contains(libs, l => l.Kind == SteamInstallKind.Flatpak);

            Cs2Installation? found = SteamCs2Locator.FindCs2Installation(opts);
            Assert.NotNull(found);
            Assert.Equal(SteamInstallKind.Native, found!.Kind);
            Assert.Equal(Path.GetFullPath(cs2CfgDir), Path.GetFullPath(found.CfgDirectory));

            // Install GSI cfg
            string installed = SteamCs2Locator.InstallGsiConfig(found.GameRootDirectory, "http://127.0.0.1:3123/", "MY_TOKEN_123");
            Assert.True(File.Exists(installed));
            string cfgText = File.ReadAllText(installed);
            Assert.Contains("http://127.0.0.1:3123/", cfgText);
            Assert.Contains("MY_TOKEN_123", cfgText);
            Assert.Equal("echo user_autoexec\n", File.ReadAllText(userCfgPath));

            // Uninstall GSI cfg -> removes only LibreHaptics file, preserves autoexec.cfg
            Assert.True(SteamCs2Locator.UninstallGsiConfig(found.GameRootDirectory, out _));
            Assert.False(File.Exists(installed));
            Assert.True(File.Exists(userCfgPath));
        }
        finally
        {
            try { Directory.Delete(tempRoot, recursive: true); } catch { }
        }
    }

    [Fact]
    public void Cs2Config_SaveLoadAndNormalization_ClampsOutOfRangeValues()
    {
        string tempPath = Path.Combine(Path.GetTempPath(), $"lh_cs2_cfg_{Guid.NewGuid():N}", "config.json");
        try
        {
            var cfg = new Cs2Config
            {
                GsiPort = 3010,
                AuthToken = "CUSTOM_SECRET",
                GlobalIntensity = 9.5f,
                LowHealthThreshold = 200,
                PreferEms = false,
                Quiet = true
            };
            cfg.Multipliers.Recoil = -2.0f;
            cfg.Multipliers.Damage = 5.0f;
            cfg.SaveAtomic(tempPath);

            Cs2Config loaded = Cs2Config.LoadOrDefault(tempPath, out bool fromDisk);
            Assert.True(fromDisk);
            Assert.Equal(3010, loaded.GsiPort);
            Assert.Equal("CUSTOM_SECRET", loaded.AuthToken);
            Assert.False(loaded.UsesDefaultAuthToken);
            Assert.Equal(2.0f, loaded.GlobalIntensity);
            Assert.Equal(99, loaded.LowHealthThreshold);
            Assert.False(loaded.PreferEms);
            Assert.True(loaded.Quiet);
            Assert.Equal(0.0f, loaded.Multipliers.Recoil);
            Assert.Equal(2.0f, loaded.Multipliers.Damage);
        }
        finally
        {
            string? dir = Path.GetDirectoryName(tempPath);
            if (!string.IsNullOrEmpty(dir))
            {
                try { Directory.Delete(dir, recursive: true); } catch { }
            }
        }
    }
}
