using System.Text.Json;

namespace LibreHaptics.Cs2Gsi;

/// <summary>
/// Counter-Strike 2 Game State Integration state machine that synthesizes LibreHaptics ABI v1.1 packets.
/// </summary>
public sealed class GsiHapticsProcessor
{
    private const long ReconnectResetThresholdMs = 4000;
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

    private readonly ILhPacketSink _client;
    private readonly Cs2Config _config;
    private readonly bool _verboseLog;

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
    private bool _wasAlive = true;
    private bool _wasSpectating;
    private bool _inMenu;

    private bool _isReloading;
    private bool _isPlantingOrDefusing;

    private long _lastRequestMs;
    private long _lastFirePulseMs;
    private long _lastSmokePulseMs;
    private long _lastBombActionPulseMs;
    private long _lastHeartbeatPulseMs;

    public GsiHapticsProcessor(ILhPacketSink client, Cs2Config? config = null, bool? verboseLog = null)
    {
        _client = client ?? throw new ArgumentNullException(nameof(client));
        _config = config ?? new Cs2Config();
        _config.Normalize();
        _verboseLog = verboseLog ?? !_config.Quiet;
    }

    /// <summary>
    /// Resets transient per-life / per-round tracking values to prevent false deltas after transitions.
    /// </summary>
    public void ResetTrackingState()
    {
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
        _lastFirePulseMs = 0;
        _lastSmokePulseMs = 0;
        _lastBombActionPulseMs = 0;
        _lastHeartbeatPulseMs = 0;
    }

    public void ProcessGameState(JsonElement root, long nowMs)
    {
        // Reset state after a long GSI idle gap (> 4 s)
        if (_lastRequestMs > 0 && (nowMs - _lastRequestMs) > ReconnectResetThresholdMs)
        {
            ResetTrackingState();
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
                    ResetTrackingState();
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
                    ResetTrackingState();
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
                    ResetTrackingState();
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
                ResetTrackingState();
            }

            if (root.TryGetProperty("provider", out JsonElement providerObj) &&
                providerObj.ValueKind == JsonValueKind.Object)
            {
                string mySteamId = GetStringProperty(providerObj, "steamid");
                string observedSteamId = GetStringProperty(playerObj, "steamid");

                if (!string.IsNullOrEmpty(mySteamId) &&
                    !string.IsNullOrEmpty(observedSteamId) &&
                    !string.Equals(mySteamId, observedSteamId, StringComparison.Ordinal))
                {
                    if (!_wasSpectating)
                    {
                        _wasSpectating = true;
                        ResetTrackingState();
                    }
                    return;
                }

                if (_wasSpectating)
                {
                    _wasSpectating = false;
                    ResetTrackingState();
                }
            }
        }

        // --- 1. ROUND AND C4 BOMB STATE ---
        if (root.TryGetProperty("round", out JsonElement roundObj) && roundObj.ValueKind == JsonValueKind.Object)
        {
            string currentPhase = GetStringProperty(roundObj, "phase");
            if (!string.IsNullOrEmpty(currentPhase) &&
                !string.Equals(currentPhase, _prevRoundPhase, StringComparison.Ordinal))
            {
                if (string.Equals(currentPhase, "freezetime", StringComparison.OrdinalIgnoreCase))
                {
                    ResetTrackingState();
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

            string bombState = GetStringProperty(roundObj, "bomb");
            if (!string.IsNullOrEmpty(bombState))
            {
                if (!string.Equals(bombState, _prevBombState, StringComparison.OrdinalIgnoreCase))
                {
                    EmitBombState(bombState);
                    _prevBombState = bombState;
                }
            }
            else if (string.Equals(_prevRoundPhase, "freezetime", StringComparison.OrdinalIgnoreCase))
            {
                _prevBombState = string.Empty;
            }
        }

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

            // Bomb planting / defusing tactile feedback
            if (string.Equals(currentActivity, "planting", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(currentActivity, "defusing", StringComparison.OrdinalIgnoreCase))
            {
                bool planting = string.Equals(currentActivity, "planting", StringComparison.OrdinalIgnoreCase);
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
            else if (_isPlantingOrDefusing)
            {
                _isPlantingOrDefusing = false;
                Log(ConsoleColor.DarkBlue, "C4", "Stopped planting or defusing.");
            }

            // Reload detection
            bool reloadingNow = string.Equals(currentActivity, "reloading", StringComparison.OrdinalIgnoreCase);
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
                EmitDeath();
            }
            else if (!_wasAlive && health > 0)
            {
                _wasAlive = true;
            }

            // Damage detection (helmet / armor / direct body)
            if (_prevHealth != -1 && health < _prevHealth && health > 0)
            {
                int dmg = _prevHealth - health;
                bool armorHit = _prevArmor != -1 && armor < _prevArmor;
                bool helmetBroken = _prevHelmet == true && helmet == false;
                bool helmetHit = helmetBroken || (armorHit && helmet == true && dmg >= 45);
                EmitDamage(dmg, armorHit, helmetHit);
            }

            // Flashbang trigger (rising edge over 50/255)
            if (_prevFlashed != -1 && flashed > 50 && _prevFlashed <= 50)
            {
                EmitFlashbang(flashed);
            }

            // Smoke cloud ambiance (rate-limited Environment, SuppressEms)
            if (smoked > 0)
            {
                bool entered = _prevSmoke == 0;
                if (entered || (smoked >= 40 && (nowMs - _lastSmokePulseMs) >= SmokeRateLimitMs))
                {
                    _lastSmokePulseMs = nowMs;
                    EmitSmoke(smoked, entered);
                }
            }
            else if (_prevSmoke > 0)
            {
                Log(ConsoleColor.Gray, "SMOKE", "Exited smoke cloud.");
            }

            // Fire / Molotov / Incendiary (rate-limited Environment, SuppressEms)
            if (burning > 0)
            {
                bool entered = _prevBurn == 0;
                if (entered || (nowMs - _lastFirePulseMs) >= FireRateLimitMs)
                {
                    _lastFirePulseMs = nowMs;
                    EmitFire(burning, entered);
                }
            }
            else if (_prevBurn > 0)
            {
                Log(ConsoleColor.DarkYellow, "FIRE", "Exited flames.");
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

            // Low-health heartbeat (rate-limited PlayerVitals, SuppressEms)
            if (health > 0 && health <= _config.LowHealthThreshold)
            {
                long heartbeatIntervalMs = ComputeHeartbeatIntervalMs(health, _config.LowHealthThreshold);
                if (_lastHeartbeatPulseMs == 0 || (nowMs - _lastHeartbeatPulseMs) >= heartbeatIntervalMs)
                {
                    _lastHeartbeatPulseMs = nowMs;
                    EmitLowHealthHeartbeat(health);
                }
            }
            else
            {
                _lastHeartbeatPulseMs = 0;
            }

            // Update tracked player state
            _prevHealth = health;
            _prevArmor = armor;
            if (helmet.HasValue)
            {
                _prevHelmet = helmet.Value;
            }
            _prevFlashed = flashed;
            _prevSmoke = smoked;
            _prevBurn = burning;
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
        if (hasPlayer &&
            playerObj.TryGetProperty("weapons", out JsonElement weaponsObj) &&
            weaponsObj.ValueKind == JsonValueKind.Object)
        {
            bool foundActive = false;
            foreach (JsonProperty weaponProperty in weaponsObj.EnumerateObject())
            {
                JsonElement weapon = weaponProperty.Value;
                if (weapon.ValueKind != JsonValueKind.Object)
                    continue;

                if (string.Equals(GetStringProperty(weapon, "state"), "active", StringComparison.OrdinalIgnoreCase))
                {
                    foundActive = true;
                    string weaponName = GetStringProperty(weapon, "name");
                    string weaponType = GetStringProperty(weapon, "type");
                    int ammo = GetIntProperty(weapon, "ammo_clip", -1);

                    // Weapon switch: sync ammo baseline without triggering recoil
                    if (!string.Equals(_activeWeapon, weaponName, StringComparison.Ordinal))
                    {
                        _activeWeapon = weaponName;
                        _prevAmmo = ammo;
                        break;
                    }

                    // Weapon fired
                    if (_prevAmmo != -1 && ammo >= 0 && ammo < _prevAmmo && !_isReloading)
                    {
                        EmitWeaponFire(weaponName, weaponType, ammo);
                    }

                    _prevAmmo = ammo;
                    break;
                }
            }

            if (!foundActive)
            {
                _activeWeapon = string.Empty;
                _prevAmmo = -1;
            }
        }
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
        float decayMs;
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
            decayMs = isAwp ? 110f : 80f;
            wave = LH_WaveShape.Impulse;
            shoulderRatio = isAwp ? 0.92f : 0.72f;
            effectHash = HashWeaponSniper;
        }
        else if (typeLower.Contains("shotgun") || nameLower.Contains("nova") || nameLower.Contains("xm1014") ||
                 nameLower.Contains("mag7") || nameLower.Contains("sawedoff"))
        {
            handEnergy = 1.15f;
            sharpness = 0.94f;
            freqHz = 58f;
            glideHz = -26f;
            decayMs = 95f;
            wave = LH_WaveShape.Square;
            shoulderRatio = 0.85f;
            effectHash = HashWeaponShotgun;
        }
        else if (typeLower.Contains("rifle") || typeLower.Contains("machine gun"))
        {
            bool heavy = nameLower.Contains("ak47") || nameLower.Contains("negev") ||
                         nameLower.Contains("m249") || nameLower.Contains("sg556");
            handEnergy = heavy ? 0.86f : 0.74f;
            sharpness = 0.91f;
            freqHz = heavy ? 96f : 118f;
            glideHz = -42f;
            decayMs = heavy ? 56f : 46f;
            wave = LH_WaveShape.Impulse;
            shoulderRatio = heavy ? 0.65f : 0.52f;
            effectHash = HashWeaponRifle;
        }
        else if (typeLower.Contains("submachine") || typeLower.Contains("smg"))
        {
            handEnergy = 0.56f;
            sharpness = 0.87f;
            freqHz = 148f;
            glideHz = -45f;
            decayMs = 34f;
            wave = LH_WaveShape.Impulse;
            shoulderRatio = 0.30f;
            effectHash = HashWeaponSmg;
        }
        else
        {
            bool heavyPistol = nameLower.Contains("deagle") || nameLower.Contains("revolver");
            handEnergy = heavyPistol ? 0.94f : 0.50f;
            sharpness = heavyPistol ? 0.95f : 0.88f;
            freqHz = heavyPistol ? 86f : 165f;
            glideHz = heavyPistol ? -38f : -55f;
            decayMs = heavyPistol ? 64f : 36f;
            wave = LH_WaveShape.Impulse;
            shoulderRatio = 0f;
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
            decayMs: decayMs,
            waveShape: wave,
            effectHash: effectHash);

        if (shoulderRatio > 0.05f)
        {
            var shoulderPkt = LH_EventPacket.CreateParametric(
                LH_BusID.WeaponRecoil,
                LH_ZoneHint.Torso,
                LH_Flags.ActiveBraking | LH_Flags.SuppressEms,
                ShoulderRightX, ShoulderRightY, ShoulderFrontZ,
                spreadRadius: 0.45f,
                energy: ScaleEnergy(handEnergy * shoulderRatio, _config.Multipliers.Recoil),
                sharpness: Math.Clamp(sharpness * 0.80f, 0.35f, 0.85f),
                baseFreqHz: Math.Clamp(freqHz * 0.78f, 28f, 180f),
                freqGlideHz: glideHz * 0.6f,
                decayMs: decayMs * 1.25f,
                waveShape: LH_WaveShape.Sine,
                effectHash: effectHash);

            Span<LH_EventPacket> batch = stackalloc LH_EventPacket[2];
            batch[0] = handPkt;
            batch[1] = shoulderPkt;
            _client.SendBatch(batch);
        }
        else
        {
            _client.Send(in handPkt);
        }

        Log(ConsoleColor.Cyan, "SHOT", $"Weapon: {weaponName} ({weaponType}) | Ammo: {remainingAmmo} | E={scaledHandEnergy:F2}");
    }

    private void EmitDamage(int dmg, bool armorHit, bool helmetHit)
    {
        if (!_config.Effects.Damage) return;

        float baseEnergy = Math.Clamp(dmg / 35.0f, 0.32f, 1.45f);
        float scaledEnergy = ScaleEnergy(baseEnergy, _config.Multipliers.Damage);
        if (scaledEnergy <= 0.001f) return;

        LH_EventPacket pkt;
        string surfaceLabel;

        if (helmetHit)
        {
            // Helmet dink / head armor shatter: high-pitched crisp impact on Head with SuppressEms
            surfaceLabel = "HELMET";
            pkt = LH_EventPacket.CreateParametric(
                LH_BusID.CriticalImpact,
                LH_ZoneHint.Head,
                LH_Flags.ActiveBraking | LH_Flags.Headshot | LH_Flags.SuppressEms,
                0.0f, HeadY, 0.82f,
                spreadRadius: 0.65f,
                energy: Math.Clamp(scaledEnergy * 1.05f, 0.40f, 1.60f),
                sharpness: 0.88f,
                baseFreqHz: 260f,
                freqGlideHz: -95f,
                decayMs: 55f,
                waveShape: LH_WaveShape.Triangle,
                effectHash: HashDamageHelmet);
        }
        else if (armorHit)
        {
            // Kevlar vest hit: higher frequency, shorter decay, wider spread, SuppressEms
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
                decayMs: 45f,
                waveShape: LH_WaveShape.Triangle,
                effectHash: HashDamageArmor);
        }
        else
        {
            // Direct body damage: sharp transient with ActiveBraking and optional PreferEms
            surfaceLabel = "BODY";
            pkt = LH_EventPacket.CreateParametric(
                LH_BusID.CriticalImpact,
                LH_ZoneHint.Torso,
                LH_Flags.ActiveBraking | ResolveEmsFlag(preferEms: true),
                0.0f, 0.18f, 0.95f,
                spreadRadius: 0.48f,
                energy: scaledEnergy,
                sharpness: 0.92f,
                baseFreqHz: 135f,
                freqGlideHz: -60f,
                decayMs: 85f,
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

        var pkt = LH_EventPacket.CreateParametric(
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

        _client.Send(in pkt);
        Log(ConsoleColor.Yellow, "FLASHBANG", $"Flash intensity {flashed}/255 | Head");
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
            LH_Flags.SuppressEms,
            0.0f, -0.10f, 0.35f,
            spreadRadius: 1.65f,
            energy: energy,
            sharpness: 0.35f,
            baseFreqHz: 155f,
            freqGlideHz: 20f,
            decayMs: 180f,
            waveShape: LH_WaveShape.Noise,
            effectHash: HashFire);

        _client.Send(in pkt);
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
            LH_Flags.SuppressEms,
            0.0f, 0.15f, 0.45f,
            spreadRadius: 1.85f,
            energy: energy,
            sharpness: 0.15f,
            baseFreqHz: 55f,
            freqGlideHz: -5f,
            decayMs: 220f,
            waveShape: LH_WaveShape.Sine,
            effectHash: HashSmoke);

        _client.Send(in pkt);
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
            LH_Flags.SuppressEms,
            HandRightX, HandRightY, HandRightZ,
            spreadRadius: 0.25f,
            energy: energy,
            sharpness: 0.60f,
            baseFreqHz: planting ? 175f : 135f,
            freqGlideHz: planting ? 25f : -20f,
            decayMs: isStart ? 45f : 28f,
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
            LH_Flags.SuppressEms,
            HandRightX, HandRightY, HandRightZ,
            spreadRadius: 0.22f,
            energy: energy,
            sharpness: 0.68f,
            baseFreqHz: isStart ? 155f : 210f,
            freqGlideHz: isStart ? -30f : 35f,
            decayMs: isStart ? 35f : 30f,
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

    private void EmitLowHealthHeartbeat(int health)
    {
        if (!_config.Effects.Heartbeat) return;

        float urgency = 1.0f - Math.Clamp(health / (float)Math.Max(1, _config.LowHealthThreshold), 0.0f, 1.0f);
        float energy = ScaleEnergy(0.22f + 0.16f * urgency, _config.Multipliers.Heartbeat);
        if (energy <= 0.001f) return;

        var pkt = LH_EventPacket.CreateParametric(
            LH_BusID.PlayerVitals,
            LH_ZoneHint.Torso,
            LH_Flags.SuppressEms,
            -0.18f, 0.22f, 0.92f,
            spreadRadius: 0.55f,
            energy: energy,
            sharpness: 0.30f,
            baseFreqHz: 48f,
            freqGlideHz: -10f,
            decayMs: 115f,
            waveShape: LH_WaveShape.Sine,
            effectHash: HashHeartbeat);

        _client.Send(in pkt);
        Log(ConsoleColor.DarkMagenta, "HEARTBEAT", $"Low HP ({health} HP)");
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
            decayMs: isHeadshot ? 75f : 55f,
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

    private static long ComputeHeartbeatIntervalMs(int health, int threshold)
    {
        float ratio = Math.Clamp(health / (float)Math.Max(1, threshold), 0.0f, 1.0f);
        return (long)Math.Clamp(550f + ratio * 450f, 550f, 1000f);
    }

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
