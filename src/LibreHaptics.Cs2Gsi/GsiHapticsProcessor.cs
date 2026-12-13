using System.Text.Json;

namespace LibreHaptics.Cs2Gsi;

/// <summary>
/// Counter-Strike 2 Game State Integration state machine that synthesizes LibreHaptics ABI v1.1 packets.
/// </summary>
public sealed class GsiHapticsProcessor : IDisposable
{
    private const long ReconnectResetThresholdMs = 4000;
    private const long HeartbeatIdleCutoffMs = 35_000;
    private const long FireRateLimitMs = 320;
    private const long SmokeRateLimitMs = 650;
    private const long BombActionRateLimitMs = 450;

    // Canonical Torso Coordinate System (TCS) anchor points (ABI v1.1)
    private const float HandRightX = 1.80f;
    private const float HandRightY = 0.20f;
    private const float HandRightZ = 0.50f;
    private const float ShoulderRightX = 0.68f;
    private const float ShoulderRightY = 0.60f;
    private const float ShoulderFrontZ = 0.92f;
    private const float HeadY = 1.35f;
    private const float HeartX = -0.30f;
    private const float HeartY = 0.65f;
    private const float HeartZ = 0.95f;
    private const float HeartSpread = 0.42f;

    // Precomputed FNV-1a effect hashes for optional .lhfx overrides
    private static readonly uint HashWeaponSniper = LH_IpcConstants.ComputeEffectHash("Cs2WeaponSniper");
    private static readonly uint HashWeaponShotgun = LH_IpcConstants.ComputeEffectHash("Cs2WeaponShotgun");
    private static readonly uint HashWeaponRifle = LH_IpcConstants.ComputeEffectHash("Cs2WeaponRifle");
    private static readonly uint HashWeaponSmg = LH_IpcConstants.ComputeEffectHash("Cs2WeaponSmg");
    private static readonly uint HashWeaponPistol = LH_IpcConstants.ComputeEffectHash("Cs2WeaponPistol");
    private static readonly uint HashDamageHelmet = LH_IpcConstants.ComputeEffectHash("Cs2DamageHelmet");
    private static readonly uint HashDamageArmor = LH_IpcConstants.ComputeEffectHash("Cs2DamageArmor");
    private static readonly uint HashDamageBody = LH_IpcConstants.ComputeEffectHash("Cs2DamageBody");
    private static readonly uint HashFlashbang = LH_IpcConstants.ComputeEffectHash("Cs2Flashbang");
    private static readonly uint HashFire = LH_IpcConstants.ComputeEffectHash("Cs2Fire");
    private static readonly uint HashSmoke = LH_IpcConstants.ComputeEffectHash("Cs2Smoke");
    private static readonly uint HashBombPlanted = LH_IpcConstants.ComputeEffectHash("Cs2BombPlanted");
    private static readonly uint HashBombExploded = LH_IpcConstants.ComputeEffectHash("Cs2BombExploded");
    private static readonly uint HashBombDefused = LH_IpcConstants.ComputeEffectHash("Cs2BombDefused");
    private static readonly uint HashBombAction = LH_IpcConstants.ComputeEffectHash("Cs2BombAction");
    private static readonly uint HashReload = LH_IpcConstants.ComputeEffectHash("Cs2Reload");
    private static readonly uint HashDeath = LH_IpcConstants.ComputeEffectHash("Cs2Death");
    private static readonly uint HashRoundPhase = LH_IpcConstants.ComputeEffectHash("Cs2RoundPhase");
    private static readonly uint HashHeartbeat = LH_IpcConstants.ComputeEffectHash("Cs2Heartbeat");
    private static readonly uint HashKill = LH_IpcConstants.ComputeEffectHash("Cs2Kill");
    private static readonly uint HashKillHeadshot = LH_IpcConstants.ComputeEffectHash("Cs2KillHeadshot");
    private static readonly uint HashMvp = LH_IpcConstants.ComputeEffectHash("Cs2Mvp");

    private readonly object _stateLock = new();
    private readonly ILhPacketSink _client;
    private readonly Cs2Config _config;
    private readonly bool _verboseLog;
    private readonly bool _enableBackgroundTimer;
    private readonly Func<long> _clockMs;
    private Timer? _heartbeatTimer;
    private bool _heartbeatTimerRunning;
    private bool _disposed;

    private int _prevHealth = -1;
    private int _prevArmor = -1;
    private bool? _prevHelmet;
    private int _prevAmmo = -1;
    private int _prevFlashed = -1;
    private int _prevSmoke;
    private int _prevBurn;
    private int _prevRoundKills = -1;
    private int _prevRoundKillHs = -1;
    private int _prevMvps = -1;
    private int _prevMapRound = -1;

    private string _prevBombState = string.Empty;
    private string _prevRoundPhase = string.Empty;
    private string _prevMapPhase = string.Empty;
    private string _activeWeapon = string.Empty;
    private string _mySteamId = string.Empty;
    private bool _wasAlive = true;
    private bool _wasSpectating;
    private bool _inMenu;

    private bool _isReloading;
    private bool _isPlantingOrDefusing;
    private bool _c4EquippedForPlant;
    private bool _fireSustainedActive;
    private bool _smokeSustainedActive;

    private long _lastRequestMs;
    private long _lastFirePulseMs;
    private long _lastSmokePulseMs;
    private long _lastBombActionPulseMs;
    private long _nextHeartbeatMs;
    private long _pendingDubMs;

    public GsiHapticsProcessor(
        ILhPacketSink client,
        Cs2Config? config = null,
        bool? verboseLog = null,
        bool enableBackgroundTimer = false,
        Func<long>? clockMs = null)
    {
        _client = client ?? throw new ArgumentNullException(nameof(client));
        _config = config ?? new Cs2Config();
        _config.Normalize();
        _verboseLog = verboseLog ?? !_config.Quiet;
        _enableBackgroundTimer = enableBackgroundTimer;
        _clockMs = clockMs ?? (() => Environment.TickCount64);
    }

    /// <summary>
    /// Resets transient per-life / per-round tracking values to prevent false deltas after transitions.
    /// </summary>
    public void ResetTrackingState()
    {
        lock (_stateLock)
        {
            ResetTrackingLocked();
        }
    }

    private void ResetTrackingLocked()
    {
        StopSustainedEffectsLocked();
        _prevHealth = -1;
        _prevArmor = -1;
        _prevHelmet = null;
        _prevAmmo = -1;
        _prevFlashed = -1;
        _prevSmoke = 0;
        _prevBurn = 0;
        _prevRoundKills = -1;
        _prevRoundKillHs = -1;
        _activeWeapon = string.Empty;
        _isReloading = false;
        _isPlantingOrDefusing = false;
        _c4EquippedForPlant = false;
        _lastFirePulseMs = 0;
        _lastSmokePulseMs = 0;
        _lastBombActionPulseMs = 0;
        StopHeartbeatLocked();
    }

    private void StopSustainedEffectsLocked()
    {
        if (_fireSustainedActive)
        {
            _client.SendStopByHash(HashFire);
            _fireSustainedActive = false;
        }
        if (_smokeSustainedActive)
        {
            _client.SendStopByHash(HashSmoke);
            _smokeSustainedActive = false;
        }
    }

    private void StopHeartbeatLocked()
    {
        _nextHeartbeatMs = 0;
        _pendingDubMs = 0;
        UpdateHeartbeatTimerLocked(shouldRun: false);
    }

    private void UpdateHeartbeatTimerLocked(bool shouldRun)
    {
        if (!_enableBackgroundTimer || _disposed)
        {
            if (_heartbeatTimerRunning && _heartbeatTimer != null)
            {
                _heartbeatTimerRunning = false;
                try { _heartbeatTimer.Change(Timeout.Infinite, Timeout.Infinite); } catch { }
            }
            return;
        }

        if (shouldRun && !_heartbeatTimerRunning)
        {
            _heartbeatTimer ??= new Timer(static state => ((GsiHapticsProcessor)state!).OnHeartbeatTimerTick(),
                this, Timeout.Infinite, Timeout.Infinite);
            _heartbeatTimerRunning = true;
            try { _heartbeatTimer.Change(180, 180); } catch { }
        }
        else if (!shouldRun && _heartbeatTimerRunning && _heartbeatTimer != null)
        {
            _heartbeatTimerRunning = false;
            try { _heartbeatTimer.Change(Timeout.Infinite, Timeout.Infinite); } catch { }
        }
    }

    private void OnHeartbeatTimerTick()
    {
        TickHeartbeat(_clockMs());
    }

    /// <summary>
    /// Advances the low-health lub-dub cardiac cycle independently of Valve's 30 s GSI idle cadence.
    /// </summary>
    public void TickHeartbeat(long nowMs)
    {
        lock (_stateLock)
        {
            if (_disposed || _inMenu || _wasSpectating || !_wasAlive || _prevHealth <= 0 || _prevHealth > _config.LowHealthThreshold)
            {
                StopHeartbeatLocked();
                return;
            }
            if (_lastRequestMs > 0 && (nowMs - _lastRequestMs) > HeartbeatIdleCutoffMs)
            {
                StopHeartbeatLocked();
                return;
            }
            ProcessHeartbeatTickLocked(nowMs);
        }
    }

    public void Dispose()
    {
        Timer? timer;
        lock (_stateLock)
        {
            if (_disposed) return;
            _disposed = true;
            StopSustainedEffectsLocked();
            _nextHeartbeatMs = 0;
            _pendingDubMs = 0;
            _heartbeatTimerRunning = false;
            timer = _heartbeatTimer;
            _heartbeatTimer = null;
        }
        timer?.Dispose();
    }

    public void ProcessGameState(JsonElement root, long nowMs)
    {
        lock (_stateLock)
        {
            if (_disposed) return;
            ProcessGameStateLocked(root, nowMs);
        }
    }

    private void ProcessGameStateLocked(JsonElement root, long nowMs)
    {
        // Reset state after a long GSI idle gap (> 4 s)
        if (_lastRequestMs > 0 && (nowMs - _lastRequestMs) > ReconnectResetThresholdMs)
        {
            ResetTrackingLocked();
            _prevBombState = string.Empty;
            _prevRoundPhase = string.Empty;
            _prevMapRound = -1;
            _prevMvps = -1;
            _wasAlive = true;
            Log(ConsoleColor.DarkCyan, "RECONNECT", "GSI stream resumed after idle gap; state reset.");
        }
        _lastRequestMs = nowMs;

        // Reset on map phase or round index change (warmup / live / intermission / gameover / new round)
        if (root.TryGetProperty("map", out JsonElement mapObj) && mapObj.ValueKind == JsonValueKind.Object)
        {
            if (mapObj.TryGetProperty("phase", out JsonElement mapPhaseProp) && mapPhaseProp.ValueKind == JsonValueKind.String)
            {
                string mapPhase = mapPhaseProp.GetString() ?? string.Empty;
                if (!string.IsNullOrEmpty(_prevMapPhase) && !string.Equals(mapPhase, _prevMapPhase, StringComparison.Ordinal))
                {
                    ResetTrackingLocked();
                    _prevBombState = string.Empty;
                    _prevRoundPhase = string.Empty;
                    _prevMapRound = -1;
                    _prevMvps = -1;
                    _wasAlive = true;
                }
                _prevMapPhase = mapPhase;
            }

            int mapRound = GetIntProperty(mapObj, "round", -1);
            if (mapRound >= 0)
            {
                if (_prevMapRound >= 0 && mapRound != _prevMapRound)
                {
                    ResetTrackingLocked();
                    _prevBombState = string.Empty;
                    _wasAlive = true;
                }
                _prevMapRound = mapRound;
            }
        }

        // --- 0. SPECTATOR AND MENU FILTER ---
        bool hasPlayer = root.TryGetProperty("player", out JsonElement playerObj) &&
                         playerObj.ValueKind == JsonValueKind.Object;

        if (hasPlayer)
        {
            string activity = GetStringProperty(playerObj, "activity");
            if (string.Equals(activity, "menu", StringComparison.OrdinalIgnoreCase))
            {
                if (!_inMenu)
                {
                    _inMenu = true;
                    ResetTrackingLocked();
                    _prevBombState = string.Empty;
                    _prevRoundPhase = string.Empty;
                    _prevMapRound = -1;
                    _prevMvps = -1;
                    _wasAlive = true;
                }
                return;
            }

            if (_inMenu)
            {
                _inMenu = false;
                ResetTrackingLocked();
            }

            if (root.TryGetProperty("provider", out JsonElement providerObj) &&
                providerObj.ValueKind == JsonValueKind.Object)
            {
                string mySteamId = GetIdProperty(providerObj, "steamid");
                if (!string.IsNullOrEmpty(mySteamId))
                {
                    _mySteamId = mySteamId;
                }
                string observedSteamId = GetIdProperty(playerObj, "steamid");

                if (!string.IsNullOrEmpty(mySteamId) &&
                    !string.IsNullOrEmpty(observedSteamId) &&
                    !string.Equals(mySteamId, observedSteamId, StringComparison.Ordinal))
                {
                    if (!_wasSpectating)
                    {
                        _wasSpectating = true;
                        ResetTrackingLocked();
                    }
                    return;
                }

                if (_wasSpectating)
                {
                    _wasSpectating = false;
                    ResetTrackingLocked();
                }
            }
        }

        // --- 1. ROUND AND C4 BOMB STATE ---
        string currentRoundBomb = string.Empty;
        if (root.TryGetProperty("round", out JsonElement roundObj) && roundObj.ValueKind == JsonValueKind.Object)
        {
            string currentPhase = GetStringProperty(roundObj, "phase");
            if (!string.IsNullOrEmpty(currentPhase) &&
                !string.Equals(currentPhase, _prevRoundPhase, StringComparison.Ordinal))
            {
                if (string.Equals(currentPhase, "freezetime", StringComparison.OrdinalIgnoreCase))
                {
                    ResetTrackingLocked();
                    _prevBombState = string.Empty;
                    _wasAlive = true;
                    EmitRoundPhase(currentPhase);
                }
                else if (string.Equals(currentPhase, "live", StringComparison.OrdinalIgnoreCase) ||
                         string.Equals(currentPhase, "over", StringComparison.OrdinalIgnoreCase))
                {
                    EmitRoundPhase(currentPhase);
                }
                _prevRoundPhase = currentPhase;
            }

            currentRoundBomb = GetStringProperty(roundObj, "bomb");
            if (!string.IsNullOrEmpty(currentRoundBomb))
            {
                bool transientAction =
                    string.Equals(currentRoundBomb, "planting", StringComparison.OrdinalIgnoreCase) ||
                    string.Equals(currentRoundBomb, "defusing", StringComparison.OrdinalIgnoreCase);
                if (!transientAction && !string.Equals(currentRoundBomb, _prevBombState, StringComparison.OrdinalIgnoreCase))
                {
                    EmitBombState(currentRoundBomb);
                    _prevBombState = currentRoundBomb;
                }
            }
            else if (string.Equals(_prevRoundPhase, "freezetime", StringComparison.OrdinalIgnoreCase))
            {
                _prevBombState = string.Empty;
            }
        }

        string rootBombState = string.Empty;
        bool rootBombLocalPlayer = true;
        if (root.TryGetProperty("bomb", out JsonElement bombObj) && bombObj.ValueKind == JsonValueKind.Object)
        {
            rootBombState = GetStringProperty(bombObj, "state");
            string bombPlayerId = GetIdProperty(bombObj, "player");
            if (!string.IsNullOrEmpty(bombPlayerId) && !string.IsNullOrEmpty(_mySteamId))
            {
                rootBombLocalPlayer = string.Equals(bombPlayerId, _mySteamId, StringComparison.Ordinal);
            }
        }

        // Inspect weapons BEFORE reload/plant state checks so weapons.*.state=="reloading" & weapon_c4 apply immediately.
        JsonElement weaponsObj = default;
        bool hasWeaponsObj = hasPlayer &&
                             playerObj.TryGetProperty("weapons", out weaponsObj) &&
                             weaponsObj.ValueKind == JsonValueKind.Object;
        WeaponScanResult weaponScan = hasWeaponsObj ? InspectWeapons(weaponsObj) : default;

        // --- 2. PLAYER STATE, VITALS, AND ACTIVITIES ---
        if (hasPlayer &&
            playerObj.TryGetProperty("state", out JsonElement stateObj) &&
            stateObj.ValueKind == JsonValueKind.Object)
        {
            int health = GetIntProperty(stateObj, "health", 100);
            int armor = GetIntProperty(stateObj, "armor", 0);
            bool? helmet = GetOptionalBoolProperty(stateObj, "helmet");
            int flashed = GetIntProperty(stateObj, "flashed", 0);
            int burning = GetIntProperty(stateObj, "burning", 0);
            int smoked = GetIntProperty(stateObj, "smoked", 0);
            int roundKills = GetIntProperty(stateObj, "round_kills", -1);
            int roundKillHs = GetIntProperty(stateObj, "round_killhs", -1);

            string currentActivity = GetStringProperty(playerObj, "activity");

            // Bomb planting / defusing tactile feedback (activity, round.bomb, root.bomb, or weapon_c4)
            bool actPlant = string.Equals(currentActivity, "planting", StringComparison.OrdinalIgnoreCase);
            bool actDefuse = string.Equals(currentActivity, "defusing", StringComparison.OrdinalIgnoreCase);
            bool rndPlant = string.Equals(currentRoundBomb, "planting", StringComparison.OrdinalIgnoreCase);
            bool rndDefuse = string.Equals(currentRoundBomb, "defusing", StringComparison.OrdinalIgnoreCase);
            bool objPlant = rootBombLocalPlayer && string.Equals(rootBombState, "planting", StringComparison.OrdinalIgnoreCase);
            bool objDefuse = rootBombLocalPlayer && string.Equals(rootBombState, "defusing", StringComparison.OrdinalIgnoreCase);
            bool c4PlantState = weaponScan.IsC4PlantingState;

            bool activeBombAction = actPlant || actDefuse || rndPlant || rndDefuse || objPlant || objDefuse || c4PlantState;
            if (activeBombAction)
            {
                bool planting = actPlant || rndPlant || objPlant || c4PlantState;
                _c4EquippedForPlant = true;
                if (!_isPlantingOrDefusing)
                {
                    _isPlantingOrDefusing = true;
                    _lastBombActionPulseMs = nowMs;
                    EmitBombAction(planting, isStart: true);
                }
                else if (nowMs - _lastBombActionPulseMs >= BombActionRateLimitMs)
                {
                    _lastBombActionPulseMs = nowMs;
                    EmitBombAction(planting, isStart: false);
                }
            }
            else
            {
                if (_isPlantingOrDefusing)
                {
                    _isPlantingOrDefusing = false;
                    Log(ConsoleColor.DarkBlue, "C4", "Stopped planting or defusing.");
                }

                if (weaponScan.IsC4Active &&
                    string.Equals(_prevRoundPhase, "live", StringComparison.OrdinalIgnoreCase) &&
                    string.IsNullOrEmpty(currentRoundBomb))
                {
                    if (!_c4EquippedForPlant)
                    {
                        _c4EquippedForPlant = true;
                        EmitBombAction(planting: true, isStart: true);
                    }
                }
                else if (hasWeaponsObj && !weaponScan.IsC4Active)
                {
                    _c4EquippedForPlant = false;
                }
            }

            // Reload detection from both player.activity and weapons.*.state == "reloading"
            bool reloadingNow = string.Equals(currentActivity, "reloading", StringComparison.OrdinalIgnoreCase) ||
                                weaponScan.IsReloadingState;
            if (reloadingNow && !_isReloading)
            {
                _isReloading = true;
                bool emptyMag = _prevAmmo == 0;
                EmitReload(isStart: true, emptyMag);
            }
            else if (!reloadingNow && _isReloading)
            {
                _isReloading = false;
                EmitReload(isStart: false, emptyMag: false);
            }

            // Death / respawn transition
            if (_wasAlive && health == 0)
            {
                _wasAlive = false;
                StopSustainedEffectsLocked();
                StopHeartbeatLocked();
                EmitDeath();
            }
            else if (!_wasAlive && health > 0)
            {
                _wasAlive = true;
            }

            // Damage detection (strict helmet shatter for Helmet hit vs Armor vs direct Body)
            if (_prevHealth != -1 && health < _prevHealth && health > 0)
            {
                int dmg = _prevHealth - health;
                bool armorHit = _prevArmor != -1 && armor < _prevArmor;
                bool helmetBroken = _prevHelmet == true && helmet == false;
                EmitDamage(dmg, armorHit, helmetHit: helmetBroken);
            }

            // Flashbang trigger (rising edge over 50/255)
            if (_prevFlashed != -1 && flashed > 50 && _prevFlashed <= 50)
            {
                EmitFlashbang(flashed);
            }

            // Smoke cloud ambiance (Wave 6 ReplaceByHash | Sustained + explicit StopByHash on exit)
            if (smoked > 0)
            {
                bool entered = _prevSmoke == 0;
                if (entered || (smoked >= 40 && (nowMs - _lastSmokePulseMs) >= SmokeRateLimitMs))
                {
                    _lastSmokePulseMs = nowMs;
                    EmitSmoke(smoked, entered);
                }
            }
            else if (_prevSmoke > 0 || _smokeSustainedActive)
            {
                if (_smokeSustainedActive)
                {
                    _client.SendStopByHash(HashSmoke);
                    _smokeSustainedActive = false;
                }
                if (_prevSmoke > 0)
                {
                    Log(ConsoleColor.Gray, "SMOKE", "Exited smoke cloud.");
                }
            }

            // Fire / Molotov / Incendiary (Wave 6 ReplaceByHash | Sustained + explicit StopByHash on exit)
            if (burning > 0)
            {
                bool entered = _prevBurn == 0;
                if (entered || (nowMs - _lastFirePulseMs) >= FireRateLimitMs)
                {
                    _lastFirePulseMs = nowMs;
                    EmitFire(burning, entered);
                }
            }
            else if (_prevBurn > 0 || _fireSustainedActive)
            {
                if (_fireSustainedActive)
                {
                    _client.SendStopByHash(HashFire);
                    _fireSustainedActive = false;
                }
                if (_prevBurn > 0)
                {
                    Log(ConsoleColor.DarkYellow, "FIRE", "Exited flames.");
                }
            }

            // Kill / headshot kill confirmation
            if (roundKills >= 0)
            {
                if (_prevRoundKills >= 0 && roundKills > _prevRoundKills)
                {
                    bool isHeadshot = roundKillHs >= 0 && _prevRoundKillHs >= 0 && roundKillHs > _prevRoundKillHs;
                    EmitKillFeedback(isHeadshot, roundKills);
                }
                _prevRoundKills = roundKills;
            }

            if (roundKillHs >= 0)
            {
                _prevRoundKillHs = roundKillHs;
            }

            // Update tracked player state BEFORE heartbeat check so timer sees fresh HP
            _prevHealth = health;
            _prevArmor = armor;
            if (helmet.HasValue)
            {
                _prevHelmet = helmet.Value;
            }
            _prevFlashed = flashed;
            _prevSmoke = smoked;
            _prevBurn = burning;

            // Low-health lub-dub heartbeat
            if (_wasAlive && health > 0 && health <= _config.LowHealthThreshold)
            {
                ProcessHeartbeatTickLocked(nowMs);
                UpdateHeartbeatTimerLocked(shouldRun: _config.Effects.Heartbeat);
            }
            else
            {
                StopHeartbeatLocked();
            }
        }

        // --- 2b. MATCH STATS (MVP) ---
        if (hasPlayer &&
            playerObj.TryGetProperty("match_stats", out JsonElement statsObj) &&
            statsObj.ValueKind == JsonValueKind.Object)
        {
            int mvps = GetIntProperty(statsObj, "mvps", -1);
            if (mvps >= 0)
            {
                if (_prevMvps >= 0 && mvps > _prevMvps)
                {
                    EmitMvpFeedback(mvps);
                }
                _prevMvps = mvps;
            }
        }

        // --- 3. ACTIVE WEAPON AND RECOIL ---
        if (hasWeaponsObj)
        {
            if (weaponScan.HasSelectedWeapon)
            {
                if (!string.Equals(_activeWeapon, weaponScan.Name, StringComparison.Ordinal))
                {
                    _activeWeapon = weaponScan.Name;
                    _prevAmmo = weaponScan.Ammo;
                }
                else
                {
                    if (!weaponScan.IsReloadingState && !_isReloading &&
                        _prevAmmo != -1 && weaponScan.Ammo >= 0 && weaponScan.Ammo < _prevAmmo)
                    {
                        EmitWeaponFire(weaponScan.Name, weaponScan.Type, weaponScan.Ammo);
                    }
                    if (weaponScan.Ammo >= 0)
                    {
                        _prevAmmo = weaponScan.Ammo;
                    }
                }
            }
            else
            {
                _activeWeapon = string.Empty;
                _prevAmmo = -1;
            }
        }
    }

    private void ProcessHeartbeatTickLocked(long nowMs)
    {
        if (!_config.Effects.Heartbeat || _prevHealth <= 0 || _prevHealth > _config.LowHealthThreshold)
            return;

        float urgency = 1.0f - Math.Clamp(_prevHealth / (float)Math.Max(1, _config.LowHealthThreshold), 0.0f, 1.0f);
        float bpm = 68f + 56f * urgency;
        long cycleMs = (long)(60000f / bpm);
        long dubOffsetMs = Math.Clamp((long)(cycleMs * 0.24f), 180L, 260L);

        if (_nextHeartbeatMs == 0 || nowMs >= _nextHeartbeatMs)
        {
            EmitLowHealthHeartbeat(_prevHealth, isPrimaryLub: true);
            _pendingDubMs = nowMs + dubOffsetMs;
            _nextHeartbeatMs = nowMs + cycleMs;
        }
        else if (_pendingDubMs > 0 && nowMs >= _pendingDubMs)
        {
            _pendingDubMs = 0;
            EmitLowHealthHeartbeat(_prevHealth, isPrimaryLub: false);
        }
    }

    private readonly record struct WeaponScanResult(
        bool HasSelectedWeapon,
        string Name,
        string Type,
        int Ammo,
        bool IsReloadingState,
        bool IsC4Active,
        bool IsC4PlantingState);

    private static WeaponScanResult InspectWeapons(JsonElement weaponsObj)
    {
        bool found = false;
        string foundName = string.Empty;
        string foundType = string.Empty;
        int foundAmmo = -1;
        bool isReloadingState = false;
        bool isC4Active = false;
        bool isC4PlantingState = false;

        foreach (JsonProperty weaponProperty in weaponsObj.EnumerateObject())
        {
            JsonElement weapon = weaponProperty.Value;
            if (weapon.ValueKind != JsonValueKind.Object)
                continue;

            string name = GetStringProperty(weapon, "name");
            string state = GetStringProperty(weapon, "state");
            bool isActive = string.Equals(state, "active", StringComparison.OrdinalIgnoreCase);
            bool isReload = string.Equals(state, "reloading", StringComparison.OrdinalIgnoreCase);
            bool isPlanting = string.Equals(state, "planting", StringComparison.OrdinalIgnoreCase);

            if (string.Equals(name, "weapon_c4", StringComparison.OrdinalIgnoreCase))
            {
                if (isActive) isC4Active = true;
                if (isPlanting) isC4PlantingState = true;
            }

            if ((isActive || isReload) && !found)
            {
                found = true;
                foundName = name;
                foundType = GetStringProperty(weapon, "type");
                foundAmmo = GetIntProperty(weapon, "ammo_clip", -1);
                isReloadingState = isReload;
            }
        }

        return new WeaponScanResult(found, foundName, foundType, foundAmmo, isReloadingState, isC4Active, isC4PlantingState);
    }

    // =========================================================================
    // ABI v1.1 Packet Synthesis
    // =========================================================================

    private void EmitWeaponFire(string weaponName, string weaponType, int remainingAmmo)
    {
        if (!_config.Effects.Recoil) return;

        string nameLower = weaponName.ToLowerInvariant();
        string typeLower = weaponType.ToLowerInvariant();

        float handEnergy;
        float sharpness;
        float freqHz;
        float glideHz;
        float handDecayMs;
        float torsoDecayMs;
        float torsoSpread;
        LH_WaveShape wave;
        float shoulderRatio;
        uint effectHash;

        if (typeLower.Contains("sniper") || nameLower.Contains("awp") || nameLower.Contains("ssg08") ||
            nameLower.Contains("scar20") || nameLower.Contains("g3sg1"))
        {
            bool isAwp = nameLower.Contains("awp");
            handEnergy = isAwp ? 1.30f : 1.00f;
            sharpness = 0.96f;
            freqHz = isAwp ? 52f : 72f;
            glideHz = -24f;
            handDecayMs = isAwp ? 125f : 105f;
            torsoDecayMs = isAwp ? 145f : 125f;
            torsoSpread = 1.05f;
            wave = LH_WaveShape.Impulse;
            shoulderRatio = isAwp ? 0.90f : 0.72f;
            effectHash = HashWeaponSniper;
        }
        else if (typeLower.Contains("shotgun") || nameLower.Contains("nova") || nameLower.Contains("xm1014") ||
                 nameLower.Contains("mag7") || nameLower.Contains("sawedoff"))
        {
            handEnergy = 1.15f;
            sharpness = 0.94f;
            freqHz = 58f;
            glideHz = -26f;
            handDecayMs = 110f;
            torsoDecayMs = 132f;
            torsoSpread = 0.95f;
            wave = LH_WaveShape.Square;
            shoulderRatio = 0.85f;
            effectHash = HashWeaponShotgun;
        }
        else if (typeLower.Contains("submachine") || typeLower.Contains("smg"))
        {
            handEnergy = 0.56f;
            sharpness = 0.87f;
            freqHz = 148f;
            glideHz = -45f;
            handDecayMs = 62f;
            torsoDecayMs = 80f;
            torsoSpread = 0.46f;
            wave = LH_WaveShape.Impulse;
            shoulderRatio = 0.34f;
            effectHash = HashWeaponSmg;
        }
        else if (typeLower.Contains("rifle") || typeLower.Contains("machine gun"))
        {
            bool heavy = nameLower.Contains("ak47") || nameLower.Contains("negev") ||
                         nameLower.Contains("m249") || nameLower.Contains("sg556") ||
                         typeLower.Contains("machine gun");
            handEnergy = heavy ? 0.86f : 0.74f;
            sharpness = 0.91f;
            freqHz = heavy ? 96f : 118f;
            glideHz = -42f;
            handDecayMs = heavy ? 82f : 72f;
            torsoDecayMs = heavy ? 112f : 96f;
            torsoSpread = heavy ? 0.72f : 0.58f;
            wave = LH_WaveShape.Impulse;
            shoulderRatio = heavy ? 0.65f : 0.52f;
            effectHash = HashWeaponRifle;
        }
        else
        {
            bool heavyPistol = nameLower.Contains("deagle") || nameLower.Contains("revolver");
            handEnergy = heavyPistol ? 0.94f : 0.50f;
            sharpness = heavyPistol ? 0.95f : 0.88f;
            freqHz = heavyPistol ? 86f : 165f;
            glideHz = heavyPistol ? -38f : -55f;
            handDecayMs = heavyPistol ? 72f : 58f;
            torsoDecayMs = heavyPistol ? 88f : 74f;
            torsoSpread = 0.34f;
            wave = LH_WaveShape.Impulse;
            shoulderRatio = heavyPistol ? 0.50f : 0.28f;
            effectHash = HashWeaponPistol;
        }

        float scaledHandEnergy = ScaleEnergy(handEnergy, _config.Multipliers.Recoil);
        if (scaledHandEnergy <= 0.001f) return;

        var handPkt = LH_EventPacket.CreateParametric(
            LH_BusID.WeaponRecoil,
            LH_ZoneHint.HandRight,
            LH_Flags.ActiveBraking | ResolveEmsFlag(preferEms: true),
            HandRightX, HandRightY, HandRightZ,
            spreadRadius: 0.22f,
            energy: scaledHandEnergy,
            sharpness: sharpness,
            baseFreqHz: freqHz,
            freqGlideHz: glideHz,
            decayMs: handDecayMs,
            waveShape: wave,
            effectHash: effectHash);

        var shoulderPkt = LH_EventPacket.CreateParametric(
            LH_BusID.WeaponRecoil,
            LH_ZoneHint.Torso,
            LH_Flags.ActiveBraking | LH_Flags.SuppressEms,
            ShoulderRightX, ShoulderRightY, ShoulderFrontZ,
            spreadRadius: torsoSpread,
            energy: ScaleEnergy(handEnergy * shoulderRatio, _config.Multipliers.Recoil),
            sharpness: Math.Clamp(sharpness * 0.80f, 0.35f, 0.85f),
            baseFreqHz: Math.Clamp(freqHz * 0.78f, 28f, 180f),
            freqGlideHz: glideHz * 0.6f,
            decayMs: torsoDecayMs,
            waveShape: LH_WaveShape.Sine,
            effectHash: effectHash);

        Span<LH_EventPacket> batch = stackalloc LH_EventPacket[2];
        batch[0] = handPkt;
        batch[1] = shoulderPkt;
        _client.SendBatch(batch);

        Log(ConsoleColor.Cyan, "SHOT", $"Weapon: {weaponName} ({weaponType}) | Ammo: {remainingAmmo} | E={scaledHandEnergy:F2}");
    }

    private void EmitDamage(int dmg, bool armorHit, bool helmetHit)
    {
        if (!_config.Effects.Damage) return;

        float baseEnergy = Math.Clamp(dmg / 35.0f, 0.32f, 1.35f);
        float scaledEnergy = ScaleEnergy(baseEnergy, _config.Multipliers.Damage);
        if (scaledEnergy <= 0.001f) return;

        string surfaceLabel;

        if (helmetHit)
        {
            // Helmet dink / shatter: Head cue + companion upper-chest collarbone cue (both SuppressEms)
            surfaceLabel = "HELMET";
            float headEnergy = ScaleEnergy(Math.Clamp(baseEnergy * 1.05f, 0.40f, 1.45f), _config.Multipliers.Damage);
            var headPkt = LH_EventPacket.CreateParametric(
                LH_BusID.CriticalImpact,
                LH_ZoneHint.Head,
                LH_Flags.ActiveBraking | LH_Flags.Headshot | LH_Flags.SuppressEms,
                0.0f, HeadY, 0.82f,
                spreadRadius: 0.65f,
                energy: headEnergy,
                sharpness: 0.88f,
                baseFreqHz: 260f,
                freqGlideHz: -95f,
                decayMs: 95f,
                waveShape: LH_WaveShape.Triangle,
                effectHash: HashDamageHelmet);

            float collarEnergy = ScaleEnergy(Math.Clamp(baseEnergy * 0.65f, 0.25f, 1.00f), _config.Multipliers.Damage);
            var collarPkt = LH_EventPacket.CreateParametric(
                LH_BusID.CriticalImpact,
                LH_ZoneHint.Torso,
                LH_Flags.ActiveBraking | LH_Flags.SuppressEms,
                0.0f, 0.78f, 0.90f,
                spreadRadius: 0.55f,
                energy: collarEnergy,
                sharpness: 0.75f,
                baseFreqHz: 120f,
                freqGlideHz: -30f,
                decayMs: 115f,
                waveShape: LH_WaveShape.Triangle,
                effectHash: HashDamageHelmet);

            Span<LH_EventPacket> batch = stackalloc LH_EventPacket[2];
            batch[0] = headPkt;
            batch[1] = collarPkt;
            _client.SendBatch(batch);
            Log(ConsoleColor.Red, "DAMAGE", $"-{dmg} HP | Surface: {surfaceLabel} | E={headPkt.energy:F2}");
            return;
        }

        LH_EventPacket pkt;
        if (armorHit)
        {
            // Kevlar vest hit: higher frequency, crisp spread, SuppressEms
            surfaceLabel = "ARMOR";
            pkt = LH_EventPacket.CreateParametric(
                LH_BusID.CriticalImpact,
                LH_ZoneHint.Torso,
                LH_Flags.ActiveBraking | LH_Flags.SuppressEms,
                0.0f, 0.22f, 0.92f,
                spreadRadius: 0.72f,
                energy: scaledEnergy * 0.90f,
                sharpness: 0.68f,
                baseFreqHz: 225f,
                freqGlideHz: -75f,
                decayMs: 110f,
                waveShape: LH_WaveShape.Triangle,
                effectHash: HashDamageArmor);
        }
        else
        {
            // Direct body damage: sharp transient with ActiveBraking and strict SuppressEms (never shock torso)
            surfaceLabel = "BODY";
            LH_Flags bodyFlags = LH_Flags.ActiveBraking | LH_Flags.SuppressEms |
                                 (dmg >= 60 ? LH_Flags.BypassLimiter : LH_Flags.None);
            pkt = LH_EventPacket.CreateParametric(
                LH_BusID.CriticalImpact,
                LH_ZoneHint.Torso,
                bodyFlags,
                0.0f, 0.18f, 0.95f,
                spreadRadius: 0.48f,
                energy: scaledEnergy,
                sharpness: 0.92f,
                baseFreqHz: 135f,
                freqGlideHz: -60f,
                decayMs: 125f,
                waveShape: LH_WaveShape.Impulse,
                effectHash: HashDamageBody);
        }

        _client.Send(in pkt);
        Log(ConsoleColor.Red, "DAMAGE", $"-{dmg} HP | Surface: {surfaceLabel} | E={pkt.energy:F2}");
    }

    private void EmitFlashbang(int flashed)
    {
        if (!_config.Effects.Flashbang) return;

        float norm = Math.Clamp(flashed / 255.0f, 0.25f, 1.0f);
        float energy = ScaleEnergy(0.45f + 0.55f * norm, _config.Multipliers.Flashbang);
        if (energy <= 0.001f) return;

        var headPkt = LH_EventPacket.CreateParametric(
            LH_BusID.CriticalImpact,
            LH_ZoneHint.Head,
            LH_Flags.Headshot | LH_Flags.SuppressEms,
            0.0f, HeadY, 0.80f,
            spreadRadius: 0.85f,
            energy: energy,
            sharpness: 0.65f,
            baseFreqHz: 280f,
            freqGlideHz: -120f,
            decayMs: 260f,
            waveShape: LH_WaveShape.Triangle,
            effectHash: HashFlashbang);

        var chestWave = LH_EventPacket.CreateParametric(
            LH_BusID.CriticalImpact,
            LH_ZoneHint.Torso,
            LH_Flags.SuppressEms,
            0.0f, 0.35f, 0.85f,
            spreadRadius: 1.15f,
            energy: energy * 0.55f,
            sharpness: 0.30f,
            baseFreqHz: 95f,
            freqGlideHz: -35f,
            decayMs: 240f,
            waveShape: LH_WaveShape.Triangle,
            effectHash: HashFlashbang);

        Span<LH_EventPacket> batch = stackalloc LH_EventPacket[2];
        batch[0] = headPkt;
        batch[1] = chestWave;
        _client.SendBatch(batch);
        Log(ConsoleColor.Yellow, "FLASHBANG", $"Flash intensity {flashed}/255 | Head + Torso");
    }

    private void EmitFire(int burning, bool entered)
    {
        if (!_config.Effects.Fire) return;

        float norm = Math.Clamp(burning / 255.0f, 0.25f, 1.0f);
        float energy = ScaleEnergy((entered ? 0.55f : 0.30f) + 0.35f * norm, _config.Multipliers.Fire);
        if (energy <= 0.001f) return;

        var pkt = LH_EventPacket.CreateParametric(
            LH_BusID.Environment,
            LH_ZoneHint.Torso,
            LH_Flags.SuppressEms | LH_Flags.ReplaceByHash,
            0.0f, -0.10f, 0.35f,
            spreadRadius: 1.65f,
            energy: energy,
            sharpness: 0.20f,
            baseFreqHz: 155f,
            freqGlideHz: 20f,
            decayMs: 380f,
            waveShape: LH_WaveShape.Noise,
            effectHash: HashFire);

        _client.Send(in pkt);
        _fireSustainedActive = true;
        Log(ConsoleColor.DarkYellow, "FIRE", entered ? $"Entered flames ({burning}/255)" : $"Burning ({burning}/255)");
    }

    private void EmitSmoke(int smoked, bool entered)
    {
        if (!_config.Effects.Smoke) return;

        float norm = Math.Clamp(smoked / 255.0f, 0.15f, 1.0f);
        float energy = ScaleEnergy(0.14f + 0.16f * norm, _config.Multipliers.Smoke);
        if (energy <= 0.001f) return;

        var pkt = LH_EventPacket.CreateParametric(
            LH_BusID.Environment,
            LH_ZoneHint.Torso,
            LH_Flags.SuppressEms | LH_Flags.ReplaceByHash,
            0.0f, 0.15f, 0.45f,
            spreadRadius: 1.85f,
            energy: energy,
            sharpness: 0.20f,
            baseFreqHz: 55f,
            freqGlideHz: -5f,
            decayMs: 700f,
            waveShape: LH_WaveShape.Triangle,
            effectHash: HashSmoke);

        _client.Send(in pkt);
        _smokeSustainedActive = true;
        Log(ConsoleColor.Gray, "SMOKE", entered ? $"Entered smoke ({smoked}/255)" : $"In smoke ({smoked}/255)");
    }

    private void EmitBombState(string bombState)
    {
        if (!_config.Effects.Bomb) return;

        string stateLower = bombState.ToLowerInvariant();
        LH_EventPacket pkt;

        if (stateLower == "exploded")
        {
            float energy = ScaleEnergy(1.45f, _config.Multipliers.Bomb);
            if (energy <= 0.001f) return;

            pkt = LH_EventPacket.CreateParametric(
                LH_BusID.Environment,
                LH_ZoneHint.Torso,
                LH_Flags.BypassLimiter | LH_Flags.SuppressEms,
                0.0f, 0.0f, 0.25f,
                spreadRadius: 2.25f,
                energy: energy,
                sharpness: 0.42f,
                baseFreqHz: 28f,
                freqGlideHz: -10f,
                decayMs: 420f,
                waveShape: LH_WaveShape.Noise,
                effectHash: HashBombExploded);
        }
        else if (stateLower == "defused")
        {
            float energy = ScaleEnergy(0.48f, _config.Multipliers.Bomb);
            if (energy <= 0.001f) return;

            pkt = LH_EventPacket.CreateParametric(
                LH_BusID.UiFeedback,
                LH_ZoneHint.Torso,
                LH_Flags.SuppressEms,
                0.0f, 0.35f, 0.90f,
                spreadRadius: 1.15f,
                energy: energy,
                sharpness: 0.35f,
                baseFreqHz: 110f,
                freqGlideHz: 95f,
                decayMs: 220f,
                waveShape: LH_WaveShape.Sine,
                effectHash: HashBombDefused);
        }
        else
        {
            // "planted" or other C4 state notification
            float energy = ScaleEnergy(0.55f, _config.Multipliers.Bomb);
            if (energy <= 0.001f) return;

            pkt = LH_EventPacket.CreateParametric(
                LH_BusID.UiFeedback,
                LH_ZoneHint.Torso,
                LH_Flags.SuppressEms,
                0.0f, 0.30f, 0.90f,
                spreadRadius: 1.05f,
                energy: energy,
                sharpness: 0.55f,
                baseFreqHz: 190f,
                freqGlideHz: -40f,
                decayMs: 130f,
                waveShape: LH_WaveShape.Triangle,
                effectHash: HashBombPlanted);
        }

        _client.Send(in pkt);
        Log(ConsoleColor.Magenta, "BOMB", $"C4 state: {bombState.ToUpperInvariant()}");
    }

    private void EmitBombAction(bool planting, bool isStart)
    {
        if (!_config.Effects.Bomb) return;

        float energy = ScaleEnergy(isStart ? 0.42f : 0.24f, _config.Multipliers.Bomb);
        if (energy <= 0.001f) return;

        var pkt = LH_EventPacket.CreateParametric(
            LH_BusID.UiFeedback,
            LH_ZoneHint.HandRight,
            LH_Flags.ActiveBraking | LH_Flags.SuppressEms,
            HandRightX, HandRightY, HandRightZ,
            spreadRadius: 0.25f,
            energy: energy,
            sharpness: 0.68f,
            baseFreqHz: planting ? 175f : 135f,
            freqGlideHz: planting ? 25f : -20f,
            decayMs: isStart ? 52f : 38f,
            waveShape: LH_WaveShape.Impulse,
            effectHash: HashBombAction);

        _client.Send(in pkt);
        if (isStart)
        {
            Log(ConsoleColor.Blue, "C4", planting ? "Started planting C4" : "Started defusing C4");
        }
    }

    private void EmitReload(bool isStart, bool emptyMag)
    {
        if (!_config.Effects.Reload) return;

        float energy = ScaleEnergy(isStart ? (emptyMag ? 0.38f : 0.28f) : 0.36f, _config.Multipliers.Reload);
        if (energy <= 0.001f) return;

        var pkt = LH_EventPacket.CreateParametric(
            LH_BusID.UiFeedback,
            LH_ZoneHint.HandRight,
            LH_Flags.ActiveBraking | LH_Flags.SuppressEms,
            HandRightX, HandRightY, HandRightZ,
            spreadRadius: 0.22f,
            energy: energy,
            sharpness: 0.72f,
            baseFreqHz: isStart ? 155f : 210f,
            freqGlideHz: isStart ? -30f : 35f,
            decayMs: isStart ? 48f : 42f,
            waveShape: LH_WaveShape.Impulse,
            effectHash: HashReload);

        _client.Send(in pkt);
        Log(isStart ? ConsoleColor.Green : ConsoleColor.DarkGreen,
            "RELOAD",
            isStart
                ? $"Started ({_activeWeapon}, {(emptyMag ? "empty" : "tactical")})"
                : $"Completed ({_activeWeapon})");
    }

    private void EmitDeath()
    {
        if (!_config.Effects.Death) return;

        float energy = ScaleEnergy(1.30f, _config.Multipliers.Death);
        if (energy <= 0.001f) return;

        var pkt = LH_EventPacket.CreateParametric(
            LH_BusID.CriticalImpact,
            LH_ZoneHint.Torso,
            LH_Flags.ActiveBraking | LH_Flags.BypassLimiter | LH_Flags.SuppressEms,
            0.0f, 0.0f, 0.0f,
            spreadRadius: 2.30f,
            energy: energy,
            sharpness: 0.55f,
            baseFreqHz: 36f,
            freqGlideHz: -16f,
            decayMs: 550f,
            waveShape: LH_WaveShape.Sine,
            effectHash: HashDeath);

        _client.Send(in pkt);
        Log(ConsoleColor.DarkRed, "DEATH", "Player eliminated.");
    }

    private void EmitRoundPhase(string phase)
    {
        if (!_config.Effects.RoundPhase) return;

        float energy = ScaleEnergy(0.24f, _config.Multipliers.RoundPhase);
        if (energy <= 0.001f) return;

        bool isLive = string.Equals(phase, "live", StringComparison.OrdinalIgnoreCase);
        var pkt = LH_EventPacket.CreateParametric(
            LH_BusID.UiFeedback,
            LH_ZoneHint.Torso,
            LH_Flags.SuppressEms,
            0.0f, 0.30f, 0.90f,
            spreadRadius: 0.95f,
            energy: energy,
            sharpness: 0.35f,
            baseFreqHz: isLive ? 130f : 85f,
            freqGlideHz: isLive ? 40f : -20f,
            decayMs: 90f,
            waveShape: LH_WaveShape.Sine,
            effectHash: HashRoundPhase);

        _client.Send(in pkt);
        Log(ConsoleColor.White, "ROUND", $"Phase: {phase.ToUpperInvariant()}");
    }

    private void EmitLowHealthHeartbeat(int health, bool isPrimaryLub)
    {
        if (!_config.Effects.Heartbeat) return;

        float urgency = 1.0f - Math.Clamp(health / (float)Math.Max(1, _config.LowHealthThreshold), 0.0f, 1.0f);
        float lubBase = 0.28f + 0.18f * urgency;
        float energy = ScaleEnergy(isPrimaryLub ? lubBase : lubBase * 0.68f, _config.Multipliers.Heartbeat);
        if (energy <= 0.001f) return;

        var pkt = LH_EventPacket.CreateParametric(
            LH_BusID.PlayerVitals,
            LH_ZoneHint.Torso,
            LH_Flags.SuppressEms,
            HeartX, HeartY, HeartZ,
            spreadRadius: HeartSpread,
            energy: energy,
            sharpness: isPrimaryLub ? 0.40f : 0.30f,
            baseFreqHz: isPrimaryLub ? 54f : 44f,
            freqGlideHz: isPrimaryLub ? -10f : -8f,
            decayMs: isPrimaryLub ? 85f : 95f,
            waveShape: LH_WaveShape.Sine,
            effectHash: HashHeartbeat);

        _client.Send(in pkt);
        Log(ConsoleColor.DarkMagenta, "HEARTBEAT", $"Low HP ({health} HP, {(isPrimaryLub ? "lub" : "dub")})");
    }

    private void EmitKillFeedback(bool isHeadshot, int roundKills)
    {
        if (!_config.Effects.KillFeedback) return;

        float energy = ScaleEnergy(isHeadshot ? 0.34f : 0.24f, _config.Multipliers.KillFeedback);
        if (energy <= 0.001f) return;

        var pkt = LH_EventPacket.CreateParametric(
            LH_BusID.UiFeedback,
            LH_ZoneHint.Torso,
            LH_Flags.SuppressEms,
            0.0f, 0.35f, 0.90f,
            spreadRadius: 0.65f,
            energy: energy,
            sharpness: isHeadshot ? 0.72f : 0.50f,
            baseFreqHz: isHeadshot ? 235f : 165f,
            freqGlideHz: isHeadshot ? 55f : 25f,
            decayMs: isHeadshot ? 95f : 78f,
            waveShape: isHeadshot ? LH_WaveShape.Triangle : LH_WaveShape.Sine,
            effectHash: isHeadshot ? HashKillHeadshot : HashKill);

        _client.Send(in pkt);
        Log(ConsoleColor.Green, isHeadshot ? "HEADSHOT KILL" : "KILL", $"Round kills: {roundKills}");
    }

    private void EmitMvpFeedback(int totalMvps)
    {
        if (!_config.Effects.MvpFeedback) return;

        float energy = ScaleEnergy(0.32f, _config.Multipliers.MvpFeedback);
        if (energy <= 0.001f) return;

        var pkt = LH_EventPacket.CreateParametric(
            LH_BusID.UiFeedback,
            LH_ZoneHint.Torso,
            LH_Flags.SuppressEms,
            0.0f, 0.35f, 0.90f,
            spreadRadius: 1.10f,
            energy: energy,
            sharpness: 0.40f,
            baseFreqHz: 120f,
            freqGlideHz: 110f,
            decayMs: 185f,
            waveShape: LH_WaveShape.Sine,
            effectHash: HashMvp);

        _client.Send(in pkt);
        Log(ConsoleColor.Yellow, "MVP", $"Round MVP awarded (total: {totalMvps})");
    }

    private float ScaleEnergy(float baseEnergy, float effectMultiplier)
    {
        float scaled = baseEnergy * _config.GlobalIntensity * effectMultiplier;
        return float.IsFinite(scaled) ? Math.Clamp(scaled, 0.0f, 2.0f) : 0.0f;
    }

    private LH_Flags ResolveEmsFlag(bool preferEms) =>
        (preferEms && _config.PreferEms) ? LH_Flags.PreferEms : LH_Flags.SuppressEms;

    private void Log(ConsoleColor color, string tag, string msg)
    {
        if (!_verboseLog) return;
        ConsoleColor prev = Console.ForegroundColor;
        try
        {
            Console.ForegroundColor = color;
            Console.WriteLine($"[LH {_client.ActiveTransportLabel}] [{tag}] {msg}");
        }
        finally
        {
            Console.ForegroundColor = prev;
        }
    }

    private static string GetIdProperty(JsonElement element, string propertyName)
    {
        if (!element.TryGetProperty(propertyName, out JsonElement prop))
            return string.Empty;

        if (prop.ValueKind == JsonValueKind.String)
            return prop.GetString() ?? string.Empty;

        if (prop.ValueKind == JsonValueKind.Number && prop.TryGetInt64(out long idVal))
            return idVal.ToString(System.Globalization.CultureInfo.InvariantCulture);

        return string.Empty;
    }

    private static string GetStringProperty(JsonElement element, string propertyName)
    {
        if (!element.TryGetProperty(propertyName, out JsonElement prop))
            return string.Empty;

        return prop.ValueKind == JsonValueKind.String ? (prop.GetString() ?? string.Empty) : string.Empty;
    }

    private static int GetIntProperty(JsonElement element, string propertyName, int defaultValue)
    {
        if (!element.TryGetProperty(propertyName, out JsonElement prop))
            return defaultValue;

        if (prop.ValueKind == JsonValueKind.Number && prop.TryGetInt32(out int intVal))
            return intVal;

        if (prop.ValueKind == JsonValueKind.String && int.TryParse(prop.GetString(), out int parsed))
            return parsed;

        return defaultValue;
    }

    private static bool? GetOptionalBoolProperty(JsonElement element, string propertyName)
    {
        if (!element.TryGetProperty(propertyName, out JsonElement prop))
            return null;

        if (prop.ValueKind == JsonValueKind.True) return true;
        if (prop.ValueKind == JsonValueKind.False) return false;
        if (prop.ValueKind == JsonValueKind.Number && prop.TryGetInt32(out int num)) return num != 0;
        if (prop.ValueKind == JsonValueKind.String && bool.TryParse(prop.GetString(), out bool b)) return b;
        return null;
    }
}
