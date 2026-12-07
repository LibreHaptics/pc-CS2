using System.Runtime.InteropServices;
using System.Text;

namespace LibreHaptics.Cs2Gsi;

public enum SteamInstallKind
{
    Native = 0,
    Flatpak = 1,
    Snap = 2,
    Windows = 3
}

public sealed record SteamLibraryInfo(
    string SteamRootPath,
    string SteamAppsPath,
    SteamInstallKind Kind);

public sealed record Cs2Installation(
    string GameRootDirectory,
    string CfgDirectory,
    SteamInstallKind Kind,
    string? LibraryPath);

public sealed record SteamLocatorOptions(
    string? HomeDirectory = null,
    string? ProgramFilesX86 = null,
    string? ProgramFiles = null,
    IReadOnlyList<string>? ExtraSteamRoots = null,
    bool? OverrideIsWindows = null,
    bool? OverrideIsLinux = null);

/// <summary>
/// Cross-platform Steam library and Counter-Strike 2 (AppID 730) detector and GSI config installer.
/// Supports Windows Registry + standard directories, Linux native Steam (deduplicating symlinks),
/// Flatpak Steam, and Snap Steam via bounded Valve KeyValues VDF/ACF parsing.
/// </summary>
public static class SteamCs2Locator
{
    public const int Cs2AppId = 730;
    public const string Cs2FolderName = "Counter-Strike Global Offensive";
    public const string GsiConfigFileName = "gamestate_integration_librehaptics.cfg";

    private const int MaxLibraryFoldersBytes = 256 * 1024;
    private const int MaxAppManifestBytes = 64 * 1024;

    public static IReadOnlyList<SteamLibraryInfo> DiscoverSteamLibraries(SteamLocatorOptions? options = null)
    {
        options ??= new SteamLocatorOptions();
        bool isWindows = options.OverrideIsWindows ?? (!options.OverrideIsLinux.HasValue && OperatingSystem.IsWindows());
        bool isLinux = options.OverrideIsLinux ?? (!options.OverrideIsWindows.HasValue && OperatingSystem.IsLinux());

        var candidates = new List<(string Path, SteamInstallKind Kind)>();

        if (options.ExtraSteamRoots != null)
        {
            foreach (string extra in options.ExtraSteamRoots)
            {
                if (!string.IsNullOrWhiteSpace(extra))
                {
                    candidates.Add((extra, isWindows ? SteamInstallKind.Windows : SteamInstallKind.Native));
                }
            }
        }

        if (isWindows)
        {
            if (options.OverrideIsWindows == null)
            {
                foreach (string regRoot in WindowsSteamRegistry.GetSteamRoots())
                {
                    candidates.Add((regRoot, SteamInstallKind.Windows));
                }
            }

            string pf86 = options.ProgramFilesX86 ?? Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86);
            if (!string.IsNullOrWhiteSpace(pf86))
                candidates.Add((Path.Combine(pf86, "Steam"), SteamInstallKind.Windows));

            string pf = options.ProgramFiles ?? Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles);
            if (!string.IsNullOrWhiteSpace(pf))
                candidates.Add((Path.Combine(pf, "Steam"), SteamInstallKind.Windows));

            candidates.Add((@"C:\Program Files (x86)\Steam", SteamInstallKind.Windows));
            candidates.Add((@"C:\Program Files\Steam", SteamInstallKind.Windows));
        }
        else if (isLinux)
        {
            string home = options.HomeDirectory ?? Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
            if (!string.IsNullOrWhiteSpace(home))
            {
                // Canonical paths first so symlinks (~/.steam/steam) deduplicate cleanly to the real root
                candidates.Add((Path.Combine(home, ".local", "share", "Steam"), SteamInstallKind.Native));
                candidates.Add((Path.Combine(home, ".steam", "debian-installation"), SteamInstallKind.Native));
                candidates.Add((Path.Combine(home, ".steam", "steam"), SteamInstallKind.Native));
                candidates.Add((Path.Combine(home, ".steam", "root"), SteamInstallKind.Native));

                candidates.Add((Path.Combine(home, ".var", "app", "com.valvesoftware.Steam", ".local", "share", "Steam"), SteamInstallKind.Flatpak));
                candidates.Add((Path.Combine(home, ".var", "app", "com.valvesoftware.Steam", "data", "Steam"), SteamInstallKind.Flatpak));
                candidates.Add((Path.Combine(home, ".var", "app", "com.valvesoftware.Steam", ".steam", "steam"), SteamInstallKind.Flatpak));

                candidates.Add((Path.Combine(home, "snap", "steam", "common", ".local", "share", "Steam"), SteamInstallKind.Snap));
                candidates.Add((Path.Combine(home, "snap", "steam", "common", ".steam", "steam"), SteamInstallKind.Snap));
            }
        }

        var seenSteamApps = new HashSet<string>(
            isWindows ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);
        var libraries = new List<SteamLibraryInfo>();

        foreach (var (rawRoot, defaultKind) in candidates)
        {
            string? canonicalRoot = TryResolveCanonicalDirectory(rawRoot);
            if (canonicalRoot == null)
                continue;

            SteamInstallKind kind = ClassifyKind(canonicalRoot, rawRoot, defaultKind, isWindows);
            string? primaryApps = FindSteamAppsDirectory(canonicalRoot);
            if (primaryApps == null)
                continue;

            TryRegisterLibrary(libraries, seenSteamApps, canonicalRoot, primaryApps, kind);

            string? vdfPath = FindFileCaseInsensitive(primaryApps, "libraryfolders.vdf");
            if (vdfPath != null && TryReadBoundedText(vdfPath, MaxLibraryFoldersBytes, out string vdfText))
            {
                foreach (string extraLibPath in ParseLibraryFolders(vdfText))
                {
                    string? canonicalLib = TryResolveCanonicalDirectory(extraLibPath);
                    if (canonicalLib == null)
                        continue;

                    string? libApps = FindSteamAppsDirectory(canonicalLib);
                    if (libApps == null)
                        continue;

                    TryRegisterLibrary(libraries, seenSteamApps, canonicalLib, libApps, kind);
                }
            }
        }

        return libraries;
    }

    public static Cs2Installation? FindCs2Installation(SteamLocatorOptions? options = null)
    {
        IReadOnlyList<SteamLibraryInfo> libraries = DiscoverSteamLibraries(options);
        return FindCs2InLibraries(libraries);
    }

    public static Cs2Installation? FindCs2InLibraries(IReadOnlyList<SteamLibraryInfo> libraries)
    {
        ArgumentNullException.ThrowIfNull(libraries);
        string manifestName = $"appmanifest_{Cs2AppId}.acf";

        // Pass 1: authoritative appmanifest_730.acf match
        foreach (SteamLibraryInfo lib in libraries)
        {
            string? acfPath = FindFileCaseInsensitive(lib.SteamAppsPath, manifestName);
            if (acfPath == null || !TryReadBoundedText(acfPath, MaxAppManifestBytes, out string acfText))
                continue;

            string? installDir = ParseAppManifestInstallDir(acfText, Cs2AppId);
            if (string.IsNullOrWhiteSpace(installDir))
                continue;

            string? commonDir = FindSubDirectoryCaseInsensitive(lib.SteamAppsPath, "common");
            if (commonDir == null)
                continue;

            string? gameRoot = FindSubDirectoryCaseInsensitive(commonDir, installDir);
            if (gameRoot == null)
                continue;

            string cfgDir = ResolveCs2CfgDirectory(gameRoot);
            return new Cs2Installation(gameRoot, cfgDir, lib.Kind, lib.SteamRootPath);
        }

        // Pass 2: fallback folder name lookup under steamapps/common/Counter-Strike Global Offensive
        foreach (SteamLibraryInfo lib in libraries)
        {
            string? commonDir = FindSubDirectoryCaseInsensitive(lib.SteamAppsPath, "common");
            if (commonDir == null)
                continue;

            string? gameRoot = FindSubDirectoryCaseInsensitive(commonDir, Cs2FolderName);
            if (gameRoot == null)
                continue;

            string cfgDir = ResolveCs2CfgDirectory(gameRoot);
            return new Cs2Installation(gameRoot, cfgDir, lib.Kind, lib.SteamRootPath);
        }

        return null;
    }

    /// <summary>
    /// Resolves the CS2 <c>game/csgo/cfg</c> directory from a game root, <c>game/csgo</c>, or <c>cfg</c> path.
    /// </summary>
    public static string ResolveCs2CfgDirectory(string cs2OrCfgPath)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(cs2OrCfgPath);
        string full = Path.GetFullPath(cs2OrCfgPath.Trim())
            .TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);

        if (string.Equals(Path.GetFileName(full), "cfg", StringComparison.OrdinalIgnoreCase))
            return full;

        if (string.Equals(Path.GetFileName(full), "csgo", StringComparison.OrdinalIgnoreCase))
        {
            string? existingCfg = FindSubDirectoryCaseInsensitive(full, "cfg");
            return existingCfg ?? Path.Combine(full, "cfg");
        }

        if (string.Equals(Path.GetFileName(full), "game", StringComparison.OrdinalIgnoreCase))
        {
            string csgoDir = FindSubDirectoryCaseInsensitive(full, "csgo") ?? Path.Combine(full, "csgo");
            return FindSubDirectoryCaseInsensitive(csgoDir, "cfg") ?? Path.Combine(csgoDir, "cfg");
        }

        string gameDir = FindSubDirectoryCaseInsensitive(full, "game") ?? Path.Combine(full, "game");
        string subCsgo = FindSubDirectoryCaseInsensitive(gameDir, "csgo") ?? Path.Combine(gameDir, "csgo");
        return FindSubDirectoryCaseInsensitive(subCsgo, "cfg") ?? Path.Combine(subCsgo, "cfg");
    }

    /// <summary>
    /// Builds the official Valve Game State Integration configuration content for LibreHaptics.
    /// </summary>
    public static string BuildGsiConfigContent(string gsiUri, string authToken)
    {
        string safeUri = EscapeVdfString(string.IsNullOrWhiteSpace(gsiUri) ? "http://127.0.0.1:3000/" : gsiUri.Trim());
        string safeToken = EscapeVdfString(string.IsNullOrWhiteSpace(authToken) ? Cs2Config.DefaultAuthToken : authToken.Trim());

        return
            "\"LibreHaptics Counter-Strike 2 GSI Integration\"\n" +
            "{\n" +
            $"    \"uri\"       \"{safeUri}\"\n" +
            "    \"timeout\"   \"5.0\"\n" +
            "    \"buffer\"    \"0.0\"\n" +
            "    \"throttle\"  \"0.0\"\n" +
            "    \"heartbeat\" \"30.0\"\n" +
            "    \"auth\"\n" +
            "    {\n" +
            $"        \"token\" \"{safeToken}\"\n" +
            "    }\n" +
            "    \"data\"\n" +
            "    {\n" +
            "        \"provider\"            \"1\"\n" +
            "        \"map\"                 \"1\"\n" +
            "        \"round\"               \"1\"\n" +
            "        \"player_id\"           \"1\"\n" +
            "        \"player_state\"        \"1\"\n" +
            "        \"player_weapons\"      \"1\"\n" +
            "        \"player_match_stats\"  \"1\"\n" +
            "    }\n" +
            "}\n";
    }

    /// <summary>
    /// Atomically installs <c>gamestate_integration_librehaptics.cfg</c> into CS2's cfg folder without touching other cfg files.
    /// </summary>
    public static string InstallGsiConfig(string cs2OrCfgPath, string gsiUri, string authToken)
    {
        string cfgDir = ResolveCs2CfgDirectory(cs2OrCfgPath);
        Directory.CreateDirectory(cfgDir);

        string destPath = Path.Combine(cfgDir, GsiConfigFileName);
        string content = BuildGsiConfigContent(gsiUri, authToken);

        string tempPath = destPath + ".lh_tmp_" + Guid.NewGuid().ToString("N");
        try
        {
            File.WriteAllText(tempPath, content, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
            File.Move(tempPath, destPath, overwrite: true);
        }
        catch
        {
            try { if (File.Exists(tempPath)) File.Delete(tempPath); } catch { }
            throw;
        }

        return destPath;
    }

    /// <summary>
    /// Removes only <c>gamestate_integration_librehaptics.cfg</c> from CS2's cfg folder.
    /// </summary>
    public static bool UninstallGsiConfig(string cs2OrCfgPath, out string targetPath)
    {
        string cfgDir = ResolveCs2CfgDirectory(cs2OrCfgPath);
        targetPath = Path.Combine(cfgDir, GsiConfigFileName);

        string? existing = FindFileCaseInsensitive(cfgDir, GsiConfigFileName);
        if (existing == null || !File.Exists(existing))
            return false;

        targetPath = existing;
        File.Delete(existing);
        return true;
    }

    /// <summary>
    /// Parses Steam <c>libraryfolders.vdf</c> (both modern object format and legacy flat slot format).
    /// </summary>
    public static IReadOnlyList<string> ParseLibraryFolders(string? vdfText)
    {
        if (string.IsNullOrWhiteSpace(vdfText))
            return Array.Empty<string>();

        var tokens = TokenizeVdf(vdfText);
        int idx = 0;
        VdfNode root = ParseVdfObject(tokens, ref idx, stopAtClosingBrace: false);

        if (root.Children.TryGetValue("libraryfolders", out object? inner) && inner is VdfNode innerNode)
        {
            root = innerNode;
        }

        var paths = new List<string>();
        foreach (KeyValuePair<string, object> kvp in root.Children)
        {
            if (kvp.Value is VdfNode childNode &&
                childNode.Values.TryGetValue("path", out string? pathVal) &&
                !string.IsNullOrWhiteSpace(pathVal))
            {
                paths.Add(pathVal.Trim());
            }
            else if (kvp.Value is string legacyPath &&
                     int.TryParse(kvp.Key.Trim(), out int slot) &&
                     slot >= 0 &&
                     !string.IsNullOrWhiteSpace(legacyPath))
            {
                paths.Add(legacyPath.Trim());
            }
        }

        return paths;
    }

    /// <summary>
    /// Parses Steam <c>appmanifest_&lt;appid&gt;.acf</c> and returns the safe <c>installdir</c> if the AppID matches.
    /// </summary>
    public static string? ParseAppManifestInstallDir(string? acfText, int expectedAppId)
    {
        if (string.IsNullOrWhiteSpace(acfText))
            return null;

        var tokens = TokenizeVdf(acfText);
        int idx = 0;
        VdfNode root = ParseVdfObject(tokens, ref idx, stopAtClosingBrace: false);

        if (root.Children.TryGetValue("AppState", out object? appStateObj) && appStateObj is VdfNode appState)
        {
            root = appState;
        }

        if (!root.Values.TryGetValue("appid", out string? appIdRaw) ||
            !int.TryParse(appIdRaw.Trim(), out int parsedAppId) ||
            parsedAppId != expectedAppId)
        {
            return null;
        }

        if (!root.Values.TryGetValue("installdir", out string? installDir) ||
            string.IsNullOrWhiteSpace(installDir))
        {
            return null;
        }

        string safeDir = installDir.Trim();
        if (safeDir.Contains("..", StringComparison.Ordinal) ||
            safeDir.Contains('/') ||
            safeDir.Contains('\\') ||
            Path.IsPathRooted(safeDir))
        {
            return null;
        }

        return safeDir;
    }

    private static string EscapeVdfString(string value) =>
        value.Replace("\\", "\\\\", StringComparison.Ordinal)
             .Replace("\"", string.Empty, StringComparison.Ordinal)
             .Replace("\r", string.Empty, StringComparison.Ordinal)
             .Replace("\n", string.Empty, StringComparison.Ordinal);

    private static void TryRegisterLibrary(
        List<SteamLibraryInfo> libraries,
        HashSet<string> seenSteamApps,
        string steamRoot,
        string steamAppsPath,
        SteamInstallKind kind)
    {
        string canonicalApps = TryResolveCanonicalDirectory(steamAppsPath) ?? Path.GetFullPath(steamAppsPath);
        if (seenSteamApps.Add(canonicalApps))
        {
            libraries.Add(new SteamLibraryInfo(steamRoot, canonicalApps, kind));
        }
    }

    private static SteamInstallKind ClassifyKind(string canonical, string raw, SteamInstallKind fallback, bool isWindows)
    {
        if (isWindows) return SteamInstallKind.Windows;
        string canonicalNorm = canonical.Replace('\\', '/');
        string rawNorm = raw.Replace('\\', '/');
        if (canonicalNorm.Contains("com.valvesoftware.Steam", StringComparison.OrdinalIgnoreCase) ||
            rawNorm.Contains("com.valvesoftware.Steam", StringComparison.OrdinalIgnoreCase))
            return SteamInstallKind.Flatpak;
        if (canonicalNorm.Contains("/snap/steam/", StringComparison.OrdinalIgnoreCase) ||
            rawNorm.Contains("/snap/steam/", StringComparison.OrdinalIgnoreCase))
            return SteamInstallKind.Snap;
        return fallback;
    }

    private static string? TryResolveCanonicalDirectory(string path)
    {
        if (string.IsNullOrWhiteSpace(path))
            return null;

        try
        {
            if (!Directory.Exists(path))
                return null;

            var dirInfo = new DirectoryInfo(path);
            FileSystemInfo? resolved = dirInfo.ResolveLinkTarget(returnFinalTarget: true);
            string full = resolved != null ? Path.GetFullPath(resolved.FullName) : Path.GetFullPath(dirInfo.FullName);
            return full.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        }
        catch
        {
            try
            {
                return Directory.Exists(path)
                    ? Path.GetFullPath(path).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)
                    : null;
            }
            catch
            {
                return null;
            }
        }
    }

    private static string? FindSteamAppsDirectory(string steamRoot)
    {
        if (string.Equals(Path.GetFileName(steamRoot), "steamapps", StringComparison.OrdinalIgnoreCase))
            return steamRoot;
        return FindSubDirectoryCaseInsensitive(steamRoot, "steamapps");
    }

    private static string? FindSubDirectoryCaseInsensitive(string parentDir, string expectedName)
    {
        if (string.IsNullOrWhiteSpace(parentDir) || !Directory.Exists(parentDir))
            return null;

        string direct = Path.Combine(parentDir, expectedName);
        if (Directory.Exists(direct))
            return direct;

        try
        {
            foreach (string dir in Directory.EnumerateDirectories(parentDir))
            {
                if (string.Equals(Path.GetFileName(dir), expectedName, StringComparison.OrdinalIgnoreCase))
                    return dir;
            }
        }
        catch
        {
        }

        return null;
    }

    private static string? FindFileCaseInsensitive(string parentDir, string expectedName)
    {
        if (string.IsNullOrWhiteSpace(parentDir) || !Directory.Exists(parentDir))
            return null;

        string direct = Path.Combine(parentDir, expectedName);
        if (File.Exists(direct))
            return direct;

        try
        {
            foreach (string file in Directory.EnumerateFiles(parentDir))
            {
                if (string.Equals(Path.GetFileName(file), expectedName, StringComparison.OrdinalIgnoreCase))
                    return file;
            }
        }
        catch
        {
        }

        return null;
    }

    private static bool TryReadBoundedText(string filePath, int maxBytes, out string text)
    {
        text = string.Empty;
        try
        {
            var info = new FileInfo(filePath);
            if (!info.Exists || info.Length > maxBytes)
                return false;

            using var fs = new FileStream(filePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            byte[] buf = new byte[Math.Min(maxBytes + 1, (int)Math.Max(info.Length, 1024))];
            int total = 0;
            while (total < buf.Length)
            {
                int read = fs.Read(buf, total, buf.Length - total);
                if (read == 0) break;
                total += read;
            }

            if (total > maxBytes)
                return false;

            int offset = (total >= 3 && buf[0] == 0xEF && buf[1] == 0xBB && buf[2] == 0xBF) ? 3 : 0;
            text = Encoding.UTF8.GetString(buf, offset, total - offset);
            return true;
        }
        catch
        {
            return false;
        }
    }

    // =========================================================================
    // Minimal Valve KeyValues (VDF / ACF) Tokenizer & Parser
    // =========================================================================

    private sealed class VdfNode
    {
        public Dictionary<string, string> Values { get; } = new(StringComparer.OrdinalIgnoreCase);
        public Dictionary<string, object> Children { get; } = new(StringComparer.OrdinalIgnoreCase);
    }

    private static List<(bool IsBrace, char Brace, string Text)> TokenizeVdf(string text)
    {
        var tokens = new List<(bool, char, string)>();
        int i = 0;
        int n = text.Length;

        while (i < n)
        {
            char c = text[i];
            if (char.IsWhiteSpace(c))
            {
                i++;
                continue;
            }

            if (c == '/' && i + 1 < n && text[i + 1] == '/')
            {
                i += 2;
                while (i < n && text[i] != '\n') i++;
                continue;
            }

            if (c == '{' || c == '}')
            {
                tokens.Add((true, c, string.Empty));
                i++;
                continue;
            }

            if (c == '"')
            {
                i++;
                var sb = new StringBuilder();
                while (i < n && text[i] != '"')
                {
                    if (text[i] == '\\' && i + 1 < n)
                    {
                        char next = text[i + 1];
                        if (next == '\\' || next == '"')
                        {
                            sb.Append(next);
                            i += 2;
                            continue;
                        }
                    }
                    sb.Append(text[i]);
                    i++;
                }
                if (i < n && text[i] == '"') i++;
                tokens.Add((false, '\0', sb.ToString()));
                continue;
            }

            var unquoted = new StringBuilder();
            while (i < n && !char.IsWhiteSpace(text[i]) && text[i] != '{' && text[i] != '}' && text[i] != '"')
            {
                unquoted.Append(text[i]);
                i++;
            }
            if (unquoted.Length > 0)
            {
                tokens.Add((false, '\0', unquoted.ToString()));
            }
        }

        return tokens;
    }

    private static VdfNode ParseVdfObject(
        List<(bool IsBrace, char Brace, string Text)> tokens,
        ref int index,
        bool stopAtClosingBrace)
    {
        var node = new VdfNode();
        while (index < tokens.Count)
        {
            var cur = tokens[index];
            if (cur.IsBrace)
            {
                if (cur.Brace == '}')
                {
                    index++;
                    if (stopAtClosingBrace) return node;
                    continue;
                }

                index++;
                _ = ParseVdfObject(tokens, ref index, stopAtClosingBrace: true);
                continue;
            }

            string key = cur.Text;
            index++;
            if (index >= tokens.Count) break;

            var next = tokens[index];
            if (next.IsBrace && next.Brace == '{')
            {
                index++;
                VdfNode child = ParseVdfObject(tokens, ref index, stopAtClosingBrace: true);
                node.Children[key] = child;
            }
            else if (next.IsBrace && next.Brace == '}')
            {
                index++;
                if (stopAtClosingBrace) return node;
            }
            else
            {
                string val = next.Text;
                index++;
                node.Values[key] = val;
                node.Children[key] = val;
            }
        }

        return node;
    }

    /// <summary>
    /// Zero-dependency Windows Registry reader for Steam installation paths using advapi32.dll.
    /// </summary>
    private static class WindowsSteamRegistry
    {
        private static readonly nint HkeyCurrentUser = unchecked((nint)0x80000001);
        private static readonly nint HkeyLocalMachine = unchecked((nint)0x80000002);
        private const uint KeyRead = 0x20019;
        private const uint RegSz = 1;
        private const uint RegExpandSz = 2;

        [DllImport("advapi32.dll", CharSet = CharSet.Unicode, SetLastError = false)]
        private static extern int RegOpenKeyExW(
            nint hKey,
            string lpSubKey,
            uint ulOptions,
            uint samDesired,
            out nint phkResult);

        [DllImport("advapi32.dll", CharSet = CharSet.Unicode, SetLastError = false)]
        private static extern int RegQueryValueExW(
            nint hKey,
            string lpValueName,
            nint lpReserved,
            out uint lpType,
            byte[]? lpData,
            ref uint lpcbData);

        [DllImport("advapi32.dll", SetLastError = false)]
        private static extern int RegCloseKey(nint hKey);

        public static IReadOnlyList<string> GetSteamRoots()
        {
            if (!OperatingSystem.IsWindows())
                return Array.Empty<string>();

            var roots = new List<string>();
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            void TryAdd(string? raw)
            {
                if (string.IsNullOrWhiteSpace(raw)) return;
                try
                {
                    string normalized = Path.GetFullPath(raw.Trim().Replace('/', '\\'));
                    if (Directory.Exists(normalized) && seen.Add(normalized))
                        roots.Add(normalized);
                }
                catch
                {
                }
            }

            TryAdd(TryReadStringValue(HkeyCurrentUser, @"Software\Valve\Steam", "SteamPath"));
            string? steamExe = TryReadStringValue(HkeyCurrentUser, @"Software\Valve\Steam", "SteamExe");
            if (!string.IsNullOrWhiteSpace(steamExe))
            {
                TryAdd(Path.GetDirectoryName(steamExe.Replace('/', '\\')));
            }

            TryAdd(TryReadStringValue(HkeyLocalMachine, @"SOFTWARE\WOW6432Node\Valve\Steam", "InstallPath"));
            TryAdd(TryReadStringValue(HkeyLocalMachine, @"SOFTWARE\Valve\Steam", "InstallPath"));

            return roots;
        }

        private static string? TryReadStringValue(nint rootKey, string subKey, string valueName)
        {
            nint hKey = 0;
            try
            {
                if (RegOpenKeyExW(rootKey, subKey, 0, KeyRead, out hKey) != 0 || hKey == 0)
                    return null;

                uint byteLen = 0;
                if (RegQueryValueExW(hKey, valueName, 0, out uint valueType, null, ref byteLen) != 0 || byteLen == 0)
                    return null;

                if (valueType != RegSz && valueType != RegExpandSz)
                    return null;

                if (byteLen > 32768)
                    return null;

                byte[] buf = new byte[byteLen];
                if (RegQueryValueExW(hKey, valueName, 0, out _, buf, ref byteLen) != 0)
                    return null;

                string result = Encoding.Unicode.GetString(buf, 0, (int)byteLen).TrimEnd('\0');
                return valueType == RegExpandSz ? Environment.ExpandEnvironmentVariables(result) : result;
            }
            catch
            {
                return null;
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
