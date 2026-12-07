using System.Text.Json;
using System.Text.Json.Serialization;

namespace LibreHaptics.Cs2Gsi;

/// <summary>
/// Per-effect enable/disable switches.
/// </summary>
public sealed class Cs2EffectToggles
{
    public bool Recoil { get; set; } = true;
    public bool Damage { get; set; } = true;
    public bool Flashbang { get; set; } = true;
    public bool Fire { get; set; } = true;
    public bool Smoke { get; set; } = true;
    public bool Reload { get; set; } = true;
    public bool Bomb { get; set; } = true;
    public bool Death { get; set; } = true;
    public bool RoundPhase { get; set; } = true;
    public bool Heartbeat { get; set; } = true;
    public bool KillFeedback { get; set; } = true;
    public bool MvpFeedback { get; set; } = true;
}

/// <summary>
/// Per-effect intensity multipliers (0.0 .. 2.0).
/// </summary>
public sealed class Cs2EffectMultipliers
{
    public float Recoil { get; set; } = 1.0f;
    public float Damage { get; set; } = 1.0f;
    public float Flashbang { get; set; } = 1.0f;
    public float Fire { get; set; } = 1.0f;
    public float Smoke { get; set; } = 1.0f;
    public float Reload { get; set; } = 1.0f;
    public float Bomb { get; set; } = 1.0f;
    public float Death { get; set; } = 1.0f;
    public float RoundPhase { get; set; } = 1.0f;
    public float Heartbeat { get; set; } = 1.0f;
    public float KillFeedback { get; set; } = 1.0f;
    public float MvpFeedback { get; set; } = 1.0f;

    public void ClampAll()
    {
        Recoil = ClampMultiplier(Recoil);
        Damage = ClampMultiplier(Damage);
        Flashbang = ClampMultiplier(Flashbang);
        Fire = ClampMultiplier(Fire);
        Smoke = ClampMultiplier(Smoke);
        Reload = ClampMultiplier(Reload);
        Bomb = ClampMultiplier(Bomb);
        Death = ClampMultiplier(Death);
        RoundPhase = ClampMultiplier(RoundPhase);
        Heartbeat = ClampMultiplier(Heartbeat);
        KillFeedback = ClampMultiplier(KillFeedback);
        MvpFeedback = ClampMultiplier(MvpFeedback);
    }

    private static float ClampMultiplier(float value) =>
        float.IsFinite(value) ? Math.Clamp(value, 0.0f, 2.0f) : 1.0f;
}

/// <summary>
/// Persistent JSON configuration for the Counter-Strike 2 LibreHaptics GSI bridge.
/// </summary>
public sealed class Cs2Config
{
    public const string DefaultAuthToken = "LIBREHAPTICS_CS2_TOKEN";
    public const string DefaultGsiHost = "127.0.0.1";
    public const int DefaultGsiPort = 3000;

    public static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = true,
        ReadCommentHandling = JsonCommentHandling.Skip,
        AllowTrailingCommas = true,
        WriteIndented = true,
        DefaultIgnoreCondition = JsonIgnoreCondition.Never
    };

    public string GsiHost { get; set; } = DefaultGsiHost;
    public int GsiPort { get; set; } = DefaultGsiPort;
    public bool AllowNonLoopback { get; set; }

    public string AuthToken { get; set; } = DefaultAuthToken;
    public bool RequireAuthToken { get; set; } = true;

    public string UdpHost { get; set; } = LH_IpcConstants.DefaultUdpHost;
    public int UdpPort { get; set; } = LH_IpcConstants.DefaultUdpPort;
    public bool ForceUdpOnly { get; set; }

    public float GlobalIntensity { get; set; } = 1.0f;
    public bool PreferEms { get; set; } = true;
    public int LowHealthThreshold { get; set; } = 25;
    public bool Quiet { get; set; }

    public Cs2EffectToggles Effects { get; set; } = new();
    public Cs2EffectMultipliers Multipliers { get; set; } = new();

    [JsonIgnore]
    public bool UsesDefaultAuthToken =>
        string.Equals(AuthToken?.Trim(), DefaultAuthToken, StringComparison.Ordinal);

    public string GetGsiUri()
    {
        string host = string.IsNullOrWhiteSpace(GsiHost) ? DefaultGsiHost : GsiHost.Trim();
        if (host.Contains(':') && !host.StartsWith('['))
        {
            return $"http://[{host}]:{GsiPort}/";
        }
        return $"http://{host}:{GsiPort}/";
    }

    public void Normalize()
    {
        GsiHost = string.IsNullOrWhiteSpace(GsiHost) ? DefaultGsiHost : GsiHost.Trim();
        GsiPort = GsiPort is >= 0 and <= 65535 ? GsiPort : DefaultGsiPort;
        AuthToken = string.IsNullOrWhiteSpace(AuthToken) ? DefaultAuthToken : AuthToken.Trim();
        UdpHost = string.IsNullOrWhiteSpace(UdpHost) ? LH_IpcConstants.DefaultUdpHost : UdpHost.Trim();
        UdpPort = UdpPort is > 0 and <= 65535 ? UdpPort : LH_IpcConstants.DefaultUdpPort;
        GlobalIntensity = float.IsFinite(GlobalIntensity) ? Math.Clamp(GlobalIntensity, 0.0f, 2.0f) : 1.0f;
        LowHealthThreshold = Math.Clamp(LowHealthThreshold, 1, 99);
        Effects ??= new Cs2EffectToggles();
        Multipliers ??= new Cs2EffectMultipliers();
        Multipliers.ClampAll();
    }

    /// <summary>
    /// Resolves the platform-standard config file path:
    /// Windows: %APPDATA%\LibreHaptics\cs2-gsi\config.json
    /// Linux: $XDG_CONFIG_HOME/librehaptics-cs2/config.json (or ~/.config/librehaptics-cs2/config.json)
    /// </summary>
    public static string GetDefaultConfigPath()
    {
        if (OperatingSystem.IsWindows())
        {
            string appData = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);
            if (string.IsNullOrWhiteSpace(appData))
            {
                appData = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
            }
            return Path.Combine(appData, "LibreHaptics", "cs2-gsi", "config.json");
        }

        string? xdg = Environment.GetEnvironmentVariable("XDG_CONFIG_HOME");
        string configRoot = !string.IsNullOrWhiteSpace(xdg)
            ? xdg.Trim()
            : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".config");

        return Path.Combine(configRoot, "librehaptics-cs2", "config.json");
    }

    public static Cs2Config LoadOrDefault(string? configPath, out bool loadedFromDisk)
    {
        loadedFromDisk = false;
        if (string.IsNullOrWhiteSpace(configPath) || !File.Exists(configPath))
        {
            var def = new Cs2Config();
            def.Normalize();
            return def;
        }

        string json = File.ReadAllText(configPath);
        Cs2Config? parsed = JsonSerializer.Deserialize<Cs2Config>(json, JsonOptions);
        if (parsed == null)
        {
            var def = new Cs2Config();
            def.Normalize();
            return def;
        }

        parsed.Normalize();
        loadedFromDisk = true;
        return parsed;
    }

    public void SaveAtomic(string configPath)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(configPath);
        Normalize();

        string fullPath = Path.GetFullPath(configPath);
        string? dir = Path.GetDirectoryName(fullPath);
        if (!string.IsNullOrEmpty(dir))
        {
            Directory.CreateDirectory(dir);
        }

        string json = JsonSerializer.Serialize(this, JsonOptions) + Environment.NewLine;
        string tempPath = fullPath + ".tmp." + Guid.NewGuid().ToString("N");
        try
        {
            File.WriteAllText(tempPath, json);
            File.Move(tempPath, fullPath, overwrite: true);
        }
        catch
        {
            try { if (File.Exists(tempPath)) File.Delete(tempPath); } catch { }
            throw;
        }
    }
}
