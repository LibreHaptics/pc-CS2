using System.Text.Json;
using Xunit;

namespace LibreHaptics.Cs2Gsi.Tests;

public sealed class GsiHapticsProcessorTests
{
    private sealed class RecordingSink : ILhPacketSink
    {
        private readonly object _lock = new();
        public List<LH_EventPacket> Packets { get; } = new();
        public List<uint> StoppedHashes { get; } = new();
        public string ActiveTransportLabel => "TEST";

        public bool Send(in LH_EventPacket packet)
        {
            lock (_lock)
            {
                Packets.Add(packet);
            }
            return true;
        }

        public bool SendBatch(ReadOnlySpan<LH_EventPacket> packets)
        {
            lock (_lock)
            {
                foreach (LH_EventPacket p in packets)
                {
                    Packets.Add(p);
                }
            }
            return true;
        }

        public bool SendStopByHash(uint effectHash)
        {
            lock (_lock)
            {
                StoppedHashes.Add(effectHash);
            }
            return true;
        }

        public List<LH_EventPacket> Drain()
        {
            lock (_lock)
            {
                var copy = new List<LH_EventPacket>(Packets);
                Packets.Clear();
                return copy;
            }
        }

        public List<uint> DrainStopped()
        {
            lock (_lock)
            {
                var copy = new List<uint>(StoppedHashes);
                StoppedHashes.Clear();
                return copy;
            }
        }
    }

    private static void Feed(GsiHapticsProcessor proc, string json, long nowMs)
    {
        using var doc = JsonDocument.Parse(json);
        proc.ProcessGameState(doc.RootElement, nowMs);
    }

    [Fact]
    public void WeaponRecoil_EmitsHandPreferEms_And_ShoulderSuppressEms_AndRespectsConfig()
    {
        var sink = new RecordingSink();
        var proc = new GsiHapticsProcessor(sink, new Cs2Config(), verboseLog: false);

        Feed(proc, """
        {
          "provider": { "steamid": "111" },
          "round": { "phase": "live" },
          "player": {
            "steamid": "111", "activity": "playing",
            "state": { "health": 100, "armor": 100 },
            "weapons": { "w0": { "name": "weapon_awp", "type": "SniperRifle", "state": "active", "ammo_clip": 5 } }
          }
        }
        """, 1000);
        sink.Drain();

        Feed(proc, """
        {
          "provider": { "steamid": "111" },
          "round": { "phase": "live" },
          "player": {
            "steamid": "111", "activity": "playing",
            "state": { "health": 100, "armor": 100 },
            "weapons": { "w0": { "name": "weapon_awp", "type": "SniperRifle", "state": "active", "ammo_clip": 4 } }
          }
        }
        """, 1050);

        var pkts = sink.Drain();
        Assert.Equal(2, pkts.Count);
        Assert.Contains(pkts, p => p.bus_id == LH_BusID.WeaponRecoil && p.zone_hint == LH_ZoneHint.HandRight && (p.flags & LH_Flags.PreferEms) != 0);
        Assert.Contains(pkts, p => p.bus_id == LH_BusID.WeaponRecoil && p.zone_hint == LH_ZoneHint.Torso && (p.flags & LH_Flags.SuppressEms) != 0);

        // Disable PreferEms globally and fire a pistol -> single HandRight packet with SuppressEms
        var noEmsCfg = new Cs2Config { PreferEms = false };
        var noEmsSink = new RecordingSink();
        var noEmsProc = new GsiHapticsProcessor(noEmsSink, noEmsCfg, verboseLog: false);
        Feed(noEmsProc, """
        {
          "provider": { "steamid": "111" },
          "player": {
            "steamid": "111", "activity": "playing",
            "state": { "health": 100, "armor": 0 },
            "weapons": { "w0": { "name": "weapon_glock", "type": "Pistol", "state": "active", "ammo_clip": 20 } }
          }
        }
        """, 1000);
        noEmsSink.Drain();

        Feed(noEmsProc, """
        {
          "provider": { "steamid": "111" },
          "player": {
            "steamid": "111", "activity": "playing",
            "state": { "health": 100, "armor": 0 },
            "weapons": { "w0": { "name": "weapon_glock", "type": "Pistol", "state": "active", "ammo_clip": 19 } }
          }
        }
        """, 1040);

        var pistolPkts = noEmsSink.Drain();
        Assert.Equal(2, pistolPkts.Count);
        Assert.Contains(pistolPkts, p => p.zone_hint == LH_ZoneHint.HandRight && (p.flags & LH_Flags.SuppressEms) != 0 && (p.flags & LH_Flags.PreferEms) == 0);
        Assert.Contains(pistolPkts, p => p.zone_hint == LH_ZoneHint.Torso && MathF.Abs(p.spread_radius - 0.34f) < 1e-4f && p.decay_ms >= 72f && (p.flags & LH_Flags.SuppressEms) != 0);
    }

    [Fact]
    public void Damage_Distinguishes_Armor_Body_Helmet_And_SuppressesDuplicates()
    {
        var sink = new RecordingSink();
        var proc = new GsiHapticsProcessor(sink, new Cs2Config(), verboseLog: false);

        // Baseline: 100 HP, 100 armor, helmet true
        Feed(proc, """
        {
          "provider": { "steamid": "111" },
          "player": {
            "steamid": "111", "activity": "playing",
            "state": { "health": 100, "armor": 100, "helmet": true }
          }
        }
        """, 1000);
        sink.Drain();

        // Kevlar armor hit (-20 HP, -12 armor)
        Feed(proc, """
        {
          "provider": { "steamid": "111" },
          "player": {
            "steamid": "111", "activity": "playing",
            "state": { "health": 80, "armor": 88, "helmet": true }
          }
        }
        """, 1050);
        var armorPkts = sink.Drain();
        Assert.Single(armorPkts);
        Assert.Equal(LH_BusID.CriticalImpact, armorPkts[0].bus_id);
        Assert.Equal(LH_ZoneHint.Torso, armorPkts[0].zone_hint);
        Assert.True((armorPkts[0].flags & LH_Flags.SuppressEms) != 0);

        // Identical JSON -> zero duplicate packets
        Feed(proc, """
        {
          "provider": { "steamid": "111" },
          "player": {
            "steamid": "111", "activity": "playing",
            "state": { "health": 80, "armor": 88, "helmet": true }
          }
        }
        """, 1100);
        Assert.Empty(sink.Drain());

        // Direct body hit (armor unchanged) -> SuppressEms (torso never uses PreferEms) + lower freq
        Feed(proc, """
        {
          "provider": { "steamid": "111" },
          "player": {
            "steamid": "111", "activity": "playing",
            "state": { "health": 60, "armor": 88, "helmet": true }
          }
        }
        """, 1150);
        var bodyPkts = sink.Drain();
        Assert.Single(bodyPkts);
        Assert.True((bodyPkts[0].flags & (LH_Flags.ActiveBraking | LH_Flags.SuppressEms)) == (LH_Flags.ActiveBraking | LH_Flags.SuppressEms));
        Assert.Equal(LH_Flags.None, bodyPkts[0].flags & LH_Flags.PreferEms);
        Assert.True(bodyPkts[0].decay_ms >= 120f);
        Assert.True(bodyPkts[0].base_freq_hz < armorPkts[0].base_freq_hz);

        // Helmet shatter / dink (helmet transitions true -> false with damage) -> Head + Torso collarbone dual-layer
        Feed(proc, """
        {
          "provider": { "steamid": "111" },
          "player": {
            "steamid": "111", "activity": "playing",
            "state": { "health": 35, "armor": 0, "helmet": false }
          }
        }
        """, 1200);
        var helmetPkts = sink.Drain();
        Assert.Equal(2, helmetPkts.Count);
        Assert.Equal(LH_ZoneHint.Head, helmetPkts[0].zone_hint);
        Assert.True((helmetPkts[0].flags & (LH_Flags.Headshot | LH_Flags.SuppressEms)) == (LH_Flags.Headshot | LH_Flags.SuppressEms));
        Assert.Equal(LH_ZoneHint.Torso, helmetPkts[1].zone_hint);
        Assert.True((helmetPkts[1].flags & LH_Flags.SuppressEms) != 0);
    }

    [Fact]
    public void BombStates_Planted_Defused_Exploded_And_Death()
    {
        var sink = new RecordingSink();
        var proc = new GsiHapticsProcessor(sink, new Cs2Config(), verboseLog: false);

        Feed(proc, """{"provider":{"steamid":"1"},"round":{"phase":"live","bomb":"planted"},"player":{"steamid":"1","activity":"playing","state":{"health":100}}}""", 1000);
        var planted = sink.Drain();
        Assert.Contains(planted, p => p.bus_id == LH_BusID.UiFeedback && p.effect_hash == LH_IpcConstants.ComputeEffectHash("Cs2BombPlanted"));

        Feed(proc, """{"provider":{"steamid":"1"},"round":{"phase":"live","bomb":"defused"},"player":{"steamid":"1","activity":"playing","state":{"health":100}}}""", 1100);
        var defused = sink.Drain();
        Assert.Single(defused);
        Assert.Equal(LH_BusID.UiFeedback, defused[0].bus_id);
        Assert.Equal(LH_IpcConstants.ComputeEffectHash("Cs2BombDefused"), defused[0].effect_hash);
        Assert.True((defused[0].flags & LH_Flags.SuppressEms) != 0);

        Feed(proc, """{"provider":{"steamid":"1"},"round":{"phase":"over","bomb":"exploded"},"player":{"steamid":"1","activity":"playing","state":{"health":0}}}""", 1200);
        var explodedAndDeath = sink.Drain();
        Assert.Contains(explodedAndDeath, p => p.bus_id == LH_BusID.Environment && (p.flags & (LH_Flags.BypassLimiter | LH_Flags.SuppressEms)) == (LH_Flags.BypassLimiter | LH_Flags.SuppressEms));
        Assert.Contains(explodedAndDeath, p => p.bus_id == LH_BusID.CriticalImpact && (p.flags & LH_Flags.SuppressEms) != 0 && p.decay_ms >= 400f);
    }

    [Fact]
    public void Menu_Spectator_And_NewRound_ResetTrackingState_WithoutFalseDeltas()
    {
        var sink = new RecordingSink();
        var proc = new GsiHapticsProcessor(sink, new Cs2Config(), verboseLog: false);

        Feed(proc, """
        {
          "provider": { "steamid": "111" },
          "map": { "phase": "live", "round": 1 },
          "player": {
            "steamid": "111", "activity": "playing",
            "state": { "health": 100, "armor": 100 }
          }
        }
        """, 1000);
        sink.Drain();

        // Enter menu -> resets _prevHealth
        Feed(proc, """
        {
          "provider": { "steamid": "111" },
          "player": { "steamid": "111", "activity": "menu", "state": { "health": 100 } }
        }
        """, 1100);
        Assert.Empty(sink.Drain());

        // Return to playing at 60 HP -> must NOT emit false damage because state was reset in menu
        Feed(proc, """
        {
          "provider": { "steamid": "111" },
          "map": { "phase": "live", "round": 1 },
          "player": { "steamid": "111", "activity": "playing", "state": { "health": 60, "armor": 50 } }
        }
        """, 1200);
        Assert.Empty(sink.Drain());

        // Switch to spectating another player -> ignored and resets state
        Feed(proc, """
        {
          "provider": { "steamid": "111" },
          "map": { "phase": "live", "round": 1 },
          "player": { "steamid": "999", "activity": "playing", "state": { "health": 15, "flashed": 255, "burning": 255 } }
        }
        """, 1300);
        Assert.Empty(sink.Drain());

        // Return to local player at 40 HP -> must NOT emit false damage against pre-spectate 60 HP
        Feed(proc, """
        {
          "provider": { "steamid": "111" },
          "map": { "phase": "live", "round": 1 },
          "player": { "steamid": "111", "activity": "playing", "state": { "health": 40, "armor": 50 } }
        }
        """, 1400);
        Assert.Empty(sink.Drain());

        // New round index -> resets state
        Feed(proc, """
        {
          "provider": { "steamid": "111" },
          "map": { "phase": "live", "round": 2 },
          "player": { "steamid": "111", "activity": "playing", "state": { "health": 30, "armor": 0 } }
        }
        """, 1500);
        Assert.Empty(sink.Drain());
    }

    [Fact]
    public void Kill_HeadshotKill_Mvp_And_RateLimitedLowHealthHeartbeat()
    {
        var sink = new RecordingSink();
        var cfg = new Cs2Config { LowHealthThreshold = 25 };
        var proc = new GsiHapticsProcessor(sink, cfg, verboseLog: false);

        // Baseline
        Feed(proc, """
        {
          "provider": { "steamid": "111" },
          "player": {
            "steamid": "111", "activity": "playing",
            "state": { "health": 100, "round_kills": 0, "round_killhs": 0 },
            "match_stats": { "mvps": 0 }
          }
        }
        """, 1000);
        sink.Drain();

        // Headshot kill + MVP
        Feed(proc, """
        {
          "provider": { "steamid": "111" },
          "player": {
            "steamid": "111", "activity": "playing",
            "state": { "health": 100, "round_kills": 1, "round_killhs": 1 },
            "match_stats": { "mvps": 1 }
          }
        }
        """, 1200);
        var rewardPkts = sink.Drain();
        Assert.Contains(rewardPkts, p => p.bus_id == LH_BusID.UiFeedback && p.effect_hash == LH_IpcConstants.ComputeEffectHash("Cs2KillHeadshot") && (p.flags & LH_Flags.SuppressEms) != 0);
        Assert.Contains(rewardPkts, p => p.bus_id == LH_BusID.UiFeedback && p.effect_hash == LH_IpcConstants.ComputeEffectHash("Cs2Mvp") && (p.flags & LH_Flags.SuppressEms) != 0);

        // Drop to low HP (15 HP) -> emits damage + first heartbeat
        Feed(proc, """
        {
          "provider": { "steamid": "111" },
          "player": {
            "steamid": "111", "activity": "playing",
            "state": { "health": 15, "round_kills": 1, "round_killhs": 1 },
            "match_stats": { "mvps": 1 }
          }
        }
        """, 1400);
        var lowHpPkts = sink.Drain();
        Assert.Contains(lowHpPkts, p => p.bus_id == LH_BusID.PlayerVitals && (p.flags & LH_Flags.SuppressEms) != 0);

        // 100 ms later at 15 HP -> heartbeat rate-limited (no pulse)
        Feed(proc, """
        {
          "provider": { "steamid": "111" },
          "player": {
            "steamid": "111", "activity": "playing",
            "state": { "health": 15, "round_kills": 1, "round_killhs": 1 },
            "match_stats": { "mvps": 1 }
          }
        }
        """, 1500);
        Assert.Empty(sink.Drain());

        // 1000 ms after first heartbeat -> emits next heartbeat
        Feed(proc, """
        {
          "provider": { "steamid": "111" },
          "player": {
            "steamid": "111", "activity": "playing",
            "state": { "health": 15, "round_kills": 1, "round_killhs": 1 },
            "match_stats": { "mvps": 1 }
          }
        }
        """, 2450);
        var nextBeat = sink.Drain();
        Assert.Single(nextBeat);
        Assert.Equal(LH_BusID.PlayerVitals, nextBeat[0].bus_id);
        Assert.True((nextBeat[0].flags & LH_Flags.SuppressEms) != 0);
    }

    [Fact]
    public void EffectToggles_And_Multipliers_ControlEmission()
    {
        var sink = new RecordingSink();
        var cfg = new Cs2Config
        {
            GlobalIntensity = 0.5f,
            Effects = new Cs2EffectToggles { Flashbang = false },
            Multipliers = new Cs2EffectMultipliers { Fire = 0.8f }
        };
        var proc = new GsiHapticsProcessor(sink, cfg, verboseLog: false);

        Feed(proc, """{"provider":{"steamid":"1"},"player":{"steamid":"1","activity":"playing","state":{"health":100,"flashed":0,"burning":0}}}""", 1000);
        sink.Drain();

        Feed(proc, """{"provider":{"steamid":"1"},"player":{"steamid":"1","activity":"playing","state":{"health":100,"flashed":255,"burning":255}}}""", 1100);
        var pkts = sink.Drain();

        // Flashbang disabled -> only Fire emitted, scaled by 0.5 * 0.8 = 0.4
        Assert.Single(pkts);
        Assert.Equal(LH_BusID.Environment, pkts[0].bus_id);
        Assert.InRange(pkts[0].energy, 0.30f, 0.42f);
    }

    [Fact]
    public void Reload_ViaWeaponState_PreservesAmmo_And_PlantDefuse_EmitsBombActionWithActiveBraking()
    {
        var sink = new RecordingSink();
        using var proc = new GsiHapticsProcessor(sink, new Cs2Config(), verboseLog: false);

        // Baseline: AK-47 with 20 bullets active
        Feed(proc, """
        {
          "provider": { "steamid": "111" },
          "round": { "phase": "live" },
          "player": {
            "steamid": "111", "activity": "playing",
            "state": { "health": 100 },
            "weapons": { "w0": { "name": "weapon_ak47", "type": "Rifle", "state": "active", "ammo_clip": 20 } }
          }
        }
        """, 1000);
        sink.Drain();

        // Reload via weapons.*.state == "reloading" even while player.activity stays "playing"
        Feed(proc, """
        {
          "provider": { "steamid": "111" },
          "round": { "phase": "live" },
          "player": {
            "steamid": "111", "activity": "playing",
            "state": { "health": 100 },
            "weapons": { "w0": { "name": "weapon_ak47", "type": "Rifle", "state": "reloading", "ammo_clip": 20 } }
          }
        }
        """, 1050);
        var reloadStart = sink.Drain();
        Assert.Contains(reloadStart, p => p.effect_hash == LH_IpcConstants.ComputeEffectHash("Cs2Reload") && (p.flags & LH_Flags.ActiveBraking) != 0);

        // Finish reload to 30 bullets -> emits reload completion, NO false weapon recoil
        Feed(proc, """
        {
          "provider": { "steamid": "111" },
          "round": { "phase": "live" },
          "player": {
            "steamid": "111", "activity": "playing",
            "state": { "health": 100 },
            "weapons": { "w0": { "name": "weapon_ak47", "type": "Rifle", "state": "active", "ammo_clip": 30 } }
          }
        }
        """, 2000);
        var reloadDone = sink.Drain();
        Assert.Single(reloadDone);
        Assert.Equal(LH_IpcConstants.ComputeEffectHash("Cs2Reload"), reloadDone[0].effect_hash);

        // Very next shot (30 -> 29) MUST fire recoil immediately because _activeWeapon/_prevAmmo were preserved
        Feed(proc, """
        {
          "provider": { "steamid": "111" },
          "round": { "phase": "live" },
          "player": {
            "steamid": "111", "activity": "playing",
            "state": { "health": 100 },
            "weapons": { "w0": { "name": "weapon_ak47", "type": "Rifle", "state": "active", "ammo_clip": 29 } }
          }
        }
        """, 2100);
        Assert.Contains(sink.Drain(), p => p.bus_id == LH_BusID.WeaponRecoil);

        // Planting detected via round.bomb == "planting" (NOT Cs2BombPlanted!)
        Feed(proc, """
        {
          "provider": { "steamid": "111" },
          "round": { "phase": "live", "bomb": "planting" },
          "player": {
            "steamid": "111", "activity": "playing",
            "state": { "health": 100 },
            "weapons": { "w0": { "name": "weapon_c4", "type": "C4", "state": "planting" } }
          }
        }
        """, 3000);
        var plantPkts = sink.Drain();
        Assert.Single(plantPkts);
        Assert.Equal(LH_IpcConstants.ComputeEffectHash("Cs2BombAction"), plantPkts[0].effect_hash);
        Assert.True((plantPkts[0].flags & LH_Flags.ActiveBraking) != 0);

        // Defusing detected via root bomb.state == "defusing"
        Feed(proc, """
        {
          "provider": { "steamid": "111" },
          "round": { "phase": "live", "bomb": "defusing" },
          "bomb": { "state": "defusing", "player": "111" },
          "player": {
            "steamid": "111", "activity": "playing",
            "state": { "health": 100 },
            "weapons": { "w0": { "name": "weapon_ak47", "type": "Rifle", "state": "active", "ammo_clip": 29 } }
          }
        }
        """, 3500);
        var defusePkts = sink.Drain();
        Assert.Contains(defusePkts, p => p.effect_hash == LH_IpcConstants.ComputeEffectHash("Cs2BombAction") && (p.flags & LH_Flags.ActiveBraking) != 0);
    }

    [Fact]
    public void LowHealthHeartbeat_EmitsCanonicalLubDubDuringIdle_AndStopsCleanlyOnHealAndDispose()
    {
        var sink = new RecordingSink();
        using (var proc = new GsiHapticsProcessor(sink, new Cs2Config { LowHealthThreshold = 25 }, verboseLog: false, enableBackgroundTimer: true))
        {
            long now = Environment.TickCount64;
            Feed(proc, """
            {
              "provider": { "steamid": "111" },
              "player": { "steamid": "111", "activity": "playing", "state": { "health": 15 } }
            }
            """, now);
            var first = sink.Drain();
            Assert.Single(first);
            Assert.Equal(LH_BusID.PlayerVitals, first[0].bus_id);
            Assert.Equal(-0.30f, first[0].entry_pos_x, 4);
            Assert.Equal(0.65f, first[0].entry_pos_y, 4);
            Assert.Equal(0.95f, first[0].entry_pos_z, 4);
            Assert.Equal(0.42f, first[0].spread_radius, 4);
            Assert.Equal(LH_WaveShape.Sine, first[0].wave_shape);

            // Background timer continues lub-dub during idle HTTP gaps (~1s)
            Thread.Sleep(950);
            var idleBeats = sink.Drain();
            Assert.True(idleBeats.Count >= 2, $"Expected >=2 lub-dub beats during 950 ms idle, got {idleBeats.Count}");
            Assert.Contains(idleBeats, p => MathF.Abs(p.decay_ms - 85f) < 1f || MathF.Abs(p.decay_ms - 95f) < 1f);

            // Healing above threshold stops timer cleanly
            Feed(proc, """
            {
              "provider": { "steamid": "111" },
              "player": { "steamid": "111", "activity": "playing", "state": { "health": 80 } }
            }
            """, Environment.TickCount64);
            sink.Drain();
            Thread.Sleep(450);
            Assert.Empty(sink.Drain());
        }
    }

    [Fact]
    public void WeaponClasses_DifferentiateSpreadDecayAndPistolShoulder_And_AvoidFalseHeadshotAndUseWave6Sustained()
    {
        var sink = new RecordingSink();
        using var proc = new GsiHapticsProcessor(sink, new Cs2Config(), verboseLog: false);

        (string Name, string Type, float ExpectedSpread, float MinTorsoDecay, float MinShoulder)[] cases =
        {
            ("weapon_glock", "Pistol", 0.34f, 72f, 0.25f),
            ("weapon_mp9", "Submachine Gun", 0.46f, 78f, 0.30f),
            ("weapon_m4a1", "Rifle", 0.58f, 92f, 0.48f),
            ("weapon_ak47", "Rifle", 0.72f, 108f, 0.60f),
            ("weapon_nova", "Shotgun", 0.95f, 125f, 0.80f),
            ("weapon_awp", "SniperRifle", 1.05f, 140f, 0.85f)
        };

        long t = 1000;
        foreach (var c in cases)
        {
            Feed(proc, $$"""
            {
              "provider": { "steamid": "1" },
              "player": {
                "steamid": "1", "activity": "playing",
                "state": { "health": 100, "armor": 100, "helmet": true },
                "weapons": { "w0": { "name": "{{c.Name}}", "type": "{{c.Type}}", "state": "active", "ammo_clip": 10 } }
              }
            }
            """, t);
            t += 40;
            sink.Drain();

            Feed(proc, $$"""
            {
              "provider": { "steamid": "1" },
              "player": {
                "steamid": "1", "activity": "playing",
                "state": { "health": 100, "armor": 100, "helmet": true },
                "weapons": { "w0": { "name": "{{c.Name}}", "type": "{{c.Type}}", "state": "active", "ammo_clip": 9 } }
              }
            }
            """, t);
            t += 40;

            var shot = sink.Drain();
            Assert.Equal(2, shot.Count);
            LH_EventPacket hand = shot[0];
            LH_EventPacket torso = shot[1];
            Assert.Equal(c.ExpectedSpread, torso.spread_radius, 4);
            Assert.True(torso.decay_ms >= c.MinTorsoDecay, $"{c.Name} torso decay {torso.decay_ms} < {c.MinTorsoDecay}");
            Assert.True(torso.energy >= hand.energy * (c.MinShoulder - 0.05f));
        }

        // Intact helmet + 55 dmg body shot must NOT false-trigger Headshot; Flashbang emits Head + Torso
        Feed(proc, """{"provider":{"steamid":"1"},"player":{"steamid":"1","activity":"playing","state":{"health":45,"armor":85,"helmet":true,"flashed":220,"burning":200,"smoked":180}}}""", t += 50);
        var hitAndEnv = sink.Drain();
        Assert.DoesNotContain(hitAndEnv, p => (p.flags & LH_Flags.Headshot) != 0 && p.effect_hash == LH_IpcConstants.ComputeEffectHash("Cs2DamageHelmet"));
        Assert.Contains(hitAndEnv, p => p.effect_hash == LH_IpcConstants.ComputeEffectHash("Cs2DamageArmor") && p.decay_ms >= 105f);
        Assert.Contains(hitAndEnv, p => p.effect_hash == LH_IpcConstants.ComputeEffectHash("Cs2Flashbang") && p.zone_hint == LH_ZoneHint.Head);
        Assert.Contains(hitAndEnv, p => p.effect_hash == LH_IpcConstants.ComputeEffectHash("Cs2Flashbang") && p.zone_hint == LH_ZoneHint.Torso);

        LH_EventPacket firePkt = hitAndEnv.Single(p => p.effect_hash == LH_IpcConstants.ComputeEffectHash("Cs2Fire"));
        Assert.Equal(LH_Flags.SuppressEms | LH_Flags.ReplaceByHash, firePkt.flags);
        Assert.Equal(0.20f, firePkt.attack_sharpness, 4);
        Assert.Equal(LH_WaveShape.Noise, firePkt.wave_shape);

        LH_EventPacket smokePkt = hitAndEnv.Single(p => p.effect_hash == LH_IpcConstants.ComputeEffectHash("Cs2Smoke"));
        Assert.Equal(LH_Flags.SuppressEms | LH_Flags.ReplaceByHash, smokePkt.flags);
        Assert.Equal(0.20f, smokePkt.attack_sharpness, 4);
        Assert.Equal(LH_WaveShape.Triangle, smokePkt.wave_shape);

        // Exiting burning & smoke emits explicit StopByHash
        sink.DrainStopped();
        Feed(proc, """{"provider":{"steamid":"1"},"player":{"steamid":"1","activity":"playing","state":{"health":45,"armor":85,"helmet":true,"flashed":0,"burning":0,"smoked":0}}}""", t += 100);
        var stopped = sink.DrainStopped();
        Assert.Contains(LH_IpcConstants.ComputeEffectHash("Cs2Fire"), stopped);
        Assert.Contains(LH_IpcConstants.ComputeEffectHash("Cs2Smoke"), stopped);
    }

    [Fact]
    public void HelmetDamage_ScalesProportionallyWithLowGlobalIntensity()
    {
        var sink = new RecordingSink();
        var cfg = new Cs2Config { GlobalIntensity = 0.2f };
        using var proc = new GsiHapticsProcessor(sink, cfg, verboseLog: false);

        Feed(proc, """{"provider":{"steamid":"1"},"player":{"steamid":"1","activity":"playing","state":{"health":100,"armor":100,"helmet":true}}}""", 1000);
        sink.Drain();

        Feed(proc, """{"provider":{"steamid":"1"},"player":{"steamid":"1","activity":"playing","state":{"health":80,"armor":90,"helmet":false}}}""", 1050);
        var pkts = sink.Drain();
        Assert.Equal(2, pkts.Count);

        LH_EventPacket head = pkts[0];
        LH_EventPacket collar = pkts[1];
        Assert.Equal(LH_ZoneHint.Head, head.zone_hint);
        Assert.Equal(LH_ZoneHint.Torso, collar.zone_hint);
        Assert.True(head.energy < 0.30f, $"Low GlobalIntensity head energy {head.energy} should not hit 0.40 floor");
        Assert.True(collar.energy < 0.20f, $"Low GlobalIntensity collar energy {collar.energy} should not hit 0.25 floor");
    }
}
