using System.Text.Json;
using Xunit;

namespace LibreHaptics.Cs2Gsi.Tests;

public sealed class GsiHapticsProcessorTests
{
    private sealed class RecordingSink : ILhPacketSink
    {
        public List<LH_EventPacket> Packets { get; } = new();
        public string ActiveTransportLabel => "TEST";

        public bool Send(in LH_EventPacket packet)
        {
            Packets.Add(packet);
            return true;
        }

        public bool SendBatch(ReadOnlySpan<LH_EventPacket> packets)
        {
            foreach (LH_EventPacket p in packets)
            {
                Packets.Add(p);
            }
            return true;
        }

        public List<LH_EventPacket> Drain()
        {
            var copy = new List<LH_EventPacket>(Packets);
            Packets.Clear();
            return copy;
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
        Assert.Single(pistolPkts);
        Assert.Equal(LH_ZoneHint.HandRight, pistolPkts[0].zone_hint);
        Assert.True((pistolPkts[0].flags & LH_Flags.SuppressEms) != 0);
        Assert.True((pistolPkts[0].flags & LH_Flags.PreferEms) == 0);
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

        // Direct body hit (armor unchanged) -> PreferEms + lower freq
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
        Assert.True((bodyPkts[0].flags & (LH_Flags.ActiveBraking | LH_Flags.PreferEms)) == (LH_Flags.ActiveBraking | LH_Flags.PreferEms));
        Assert.True(bodyPkts[0].base_freq_hz < armorPkts[0].base_freq_hz);

        // Helmet shatter / dink (helmet transitions true -> false with damage)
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
        Assert.Single(helmetPkts);
        Assert.Equal(LH_ZoneHint.Head, helmetPkts[0].zone_hint);
        Assert.True((helmetPkts[0].flags & (LH_Flags.Headshot | LH_Flags.SuppressEms)) == (LH_Flags.Headshot | LH_Flags.SuppressEms));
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
}
