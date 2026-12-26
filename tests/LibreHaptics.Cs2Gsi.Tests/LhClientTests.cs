using System.IO.MemoryMappedFiles;
using System.Net;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Text;
using Xunit;

namespace LibreHaptics.Cs2Gsi.Tests;

public sealed class LhClientTests
{
    [Fact]
    public void AbiV11_StructSizes_And_Offsets_AreExact()
    {
        Assert.Equal(64, Marshal.SizeOf<LH_EventPacket>());
        Assert.Equal(256, Marshal.SizeOf<LH_IPCHeader>());
        Assert.Equal((ushort)0x0010, (ushort)LH_Flags.PreferEms);
        Assert.Equal((ushort)0x0020, (ushort)LH_Flags.SuppressEms);
        Assert.Equal(0xE7060113u, LH_IpcConstants.ComputeEffectHash("Flashlight"));
        Assert.Equal(0x850757E7u, LH_IpcConstants.ComputeEffectHash("Shotgun2x"));

        uint testHash = LH_IpcConstants.ComputeEffectHash("Cs2WeaponRifle");
        var pkt = LH_EventPacket.CreateParametric(
            LH_BusID.WeaponRecoil,
            LH_ZoneHint.HandRight,
            LH_Flags.ActiveBraking | LH_Flags.PreferEms,
            1.80f, 0.20f, 0.50f, 0.18f,
            0.95f, 0.92f, 145f, -55f, 52f,
            LH_WaveShape.Impulse,
            effectHash: testHash);
        pkt.target_display_time_ns = 0x1122334455667788UL;
        pkt.sequence_id = 77u;

        byte[] wire = new byte[64];
        LhClient.WritePacketLittleEndian(wire, in pkt);

        Assert.Equal(0x1122334455667788UL, BitConverter.ToUInt64(wire, 0x00));
        Assert.Equal(77u, BitConverter.ToUInt32(wire, 0x08));
        Assert.Equal((byte)LH_BusID.WeaponRecoil, wire[0x0C]);
        Assert.Equal((byte)LH_PayloadType.Parametric, wire[0x0D]);
        Assert.Equal((byte)LH_ZoneHint.HandRight, wire[0x0E]);
        Assert.Equal((byte)0, wire[0x0F]);
        Assert.Equal((ushort)(LH_Flags.ActiveBraking | LH_Flags.PreferEms), BitConverter.ToUInt16(wire, 0x10));
        Assert.Equal((ushort)0, BitConverter.ToUInt16(wire, 0x12));
        Assert.InRange(MathF.Abs(BitConverter.ToSingle(wire, 0x14) - 1.80f), 0f, 1e-5f);
        Assert.InRange(MathF.Abs(BitConverter.ToSingle(wire, 0x20) - 0.18f), 0f, 1e-5f);
        Assert.InRange(MathF.Abs(BitConverter.ToSingle(wire, 0x24) - 0.95f), 0f, 1e-5f);
        Assert.Equal((byte)LH_WaveShape.Impulse, wire[0x38]);
        Assert.Equal((byte)0, wire[0x39]);
        Assert.Equal((byte)0, wire[0x3A]);
        Assert.Equal((byte)0, wire[0x3B]);
        Assert.Equal(testHash, BitConverter.ToUInt32(wire, 0x3C));

        var roundTrip = LhClient.ReadPacketLittleEndian(wire);
        Assert.Equal(pkt.sequence_id, roundTrip.sequence_id);
        Assert.Equal(pkt.flags, roundTrip.flags);
        Assert.Equal(pkt.effect_hash, roundTrip.effect_hash);
    }

    [Fact]
    public void SetActiveGameControlBytes_EncodesGameIdAtOffset0x28()
    {
        byte[] frame = LH_EventPacket.CreateSetActiveGameControlBytes("pc-CS2");
        Assert.Equal(64, frame.Length);
        Assert.Equal((byte)LH_PayloadType.Control, frame[0x0D]);
        Assert.Equal((byte)LH_ControlOp.SetActiveGame, frame[0x24]);
        string decoded = Encoding.UTF8.GetString(frame, 0x28, 6);
        Assert.Equal(6, "pc-CS2".Length);
        Assert.Equal("pc-CS2", decoded);
        Assert.Equal(0, frame[0x28 + 6]);

        uint stopHash = LH_IpcConstants.ComputeEffectHash("Cs2Fire");
        byte[] stopFrame = LH_EventPacket.CreateStopByHashControlBytes(stopHash);
        Assert.Equal(64, stopFrame.Length);
        Assert.Equal((byte)LH_PayloadType.Control, stopFrame[0x0D]);
        Assert.Equal((byte)LH_ControlOp.StopByHash, stopFrame[0x24]);
        Assert.Equal(stopHash, BitConverter.ToUInt32(stopFrame, 0x3C));
    }

    [Fact]
    public void SetActiveGame_ReannouncesOnTransportTransitions_And_StopByHashTransmitsOverUdp()
    {
        string tempShm = Path.Combine(Path.GetTempPath(), $"lh_cs2_reannounce_{Guid.NewGuid():N}.shm");
        using var udpRx = new UdpClient(new IPEndPoint(IPAddress.Loopback, 0));
        udpRx.Client.ReceiveTimeout = 500;
        int udpPort = ((IPEndPoint)udpRx.Client.LocalEndPoint!).Port;

        try
        {
            CreateMockShm(tempShm);
            using var client = new LhClient(
                udpHost: "127.0.0.1",
                udpPort: udpPort,
                forceUdpOnly: false,
                customShmFilePath: tempShm,
                shmRetryIntervalMs: 60_000,
                shmInodeCheckIntervalMs: 0);

            Assert.True(client.SendSetActiveGame("pc-CS2"));

            // Invalidate SHM -> falls back to UDP, must re-announce SetActiveGame("pc-CS2") + deliver StopByHash
            ClearShmMagic(tempShm);
            uint fireHash = LH_IpcConstants.ComputeEffectHash("Cs2Fire");
            Assert.True(client.SendStopByHash(fireHash));

            var receivedControlOps = new List<byte>();
            var ep = new IPEndPoint(IPAddress.Any, 0);
            long deadline = Environment.TickCount64 + 500;
            while (receivedControlOps.Count < 2 && Environment.TickCount64 < deadline)
            {
                while (udpRx.Available > 0)
                {
                    byte[] dgram = udpRx.Receive(ref ep);
                    for (int off = 0; off + 64 <= dgram.Length; off += 64)
                    {
                        Assert.Equal((byte)LH_PayloadType.Control, dgram[off + 0x0D]);
                        receivedControlOps.Add(dgram[off + 0x24]);
                    }
                }
                if (receivedControlOps.Count < 2) Thread.Sleep(5);
            }

            Assert.Contains((byte)LH_ControlOp.SetActiveGame, receivedControlOps);
            Assert.Contains((byte)LH_ControlOp.StopByHash, receivedControlOps);
        }
        finally
        {
            try { File.Delete(tempShm); } catch { }
        }
    }

    [Fact]
    public void ShmClient_WritesSpscRing_And_RecoversFromReplacedInodeAndUnlinkFallback()
    {
        string tempShm = Path.Combine(Path.GetTempPath(), $"lh_cs2_test_{Guid.NewGuid():N}.shm");
        using var udpRx = new UdpClient(new IPEndPoint(IPAddress.Loopback, 0));
        udpRx.Client.ReceiveTimeout = 1000;
        int udpPort = ((IPEndPoint)udpRx.Client.LocalEndPoint!).Port;

        var transitions = new List<(string Prev, string Curr, string Reason)>();
        try
        {
            CreateMockShm(tempShm);

            using var client = new LhClient(
                udpHost: "127.0.0.1",
                udpPort: udpPort,
                forceUdpOnly: false,
                customShmFilePath: tempShm,
                shmRetryIntervalMs: 60_000,
                shmInodeCheckIntervalMs: 0);

            client.TransportChanged += (prev, curr, reason) => transitions.Add((prev, curr, reason));
            Assert.True(client.IsUsingSharedMemory);

            var pkt = LH_EventPacket.CreateParametric(
                LH_BusID.WeaponRecoil, LH_ZoneHint.HandRight,
                LH_Flags.ActiveBraking | LH_Flags.PreferEms,
                1.80f, 0.20f, 0.50f, 0.22f, 0.85f, 0.90f, 120f, -40f, 45f, LH_WaveShape.Impulse);

            Assert.True(client.Send(in pkt));
            Assert.Equal(1u, ReadRingHead(tempShm));

            if (OperatingSystem.IsLinux())
            {
                // Replace the SHM backing file with a fresh inode (simulating LibreHaptics Player restart)
                File.Delete(tempShm);
                CreateMockShm(tempShm);

                Assert.True(client.Send(in pkt));
                Assert.True(client.IsUsingSharedMemory);
                Assert.True(client.ShmReconnectCount >= 1);
                Assert.Equal(1u, ReadRingHead(tempShm));

                // Remove the POSIX SHM file completely -> must fall back to UDP and emit transition ONCE (no spam)
                File.Delete(tempShm);
            }
            else
            {
                // On Windows, mapped backing files cannot be unlinked while open; Player shutdown clears magic_signature to 0
                ClearShmMagic(tempShm);
            }

            int beforeCount = transitions.Count;
            Assert.True(client.Send(in pkt));
            Assert.False(client.IsUsingSharedMemory);
            Assert.True(client.Send(in pkt));
            Assert.Equal(beforeCount + 1, transitions.Count);

            // Verify both fallback packets arrived over UDP (bounded wait for loaded CI runners)
            int received = ReceiveUdpPacketCount(udpRx, expectedCount: 2, timeoutMs: 500);
            Assert.Equal(2, received);
        }
        finally
        {
            try { File.Delete(tempShm); } catch { }
        }
    }

    [Fact]
    public void ShmClient_FallsBackToUdp_WhenMagicSignatureIsCleared()
    {
        string tempShm = Path.Combine(Path.GetTempPath(), $"lh_cs2_magic_{Guid.NewGuid():N}.shm");
        using var udpRx = new UdpClient(new IPEndPoint(IPAddress.Loopback, 0));
        udpRx.Client.ReceiveTimeout = 500;
        int udpPort = ((IPEndPoint)udpRx.Client.LocalEndPoint!).Port;

        try
        {
            CreateMockShm(tempShm);
            using var client = new LhClient(
                udpHost: "127.0.0.1",
                udpPort: udpPort,
                forceUdpOnly: false,
                customShmFilePath: tempShm,
                shmRetryIntervalMs: 60_000,
                shmInodeCheckIntervalMs: 60_000);

            Assert.True(client.IsUsingSharedMemory);

            ClearShmMagic(tempShm);

            var pkt = LH_EventPacket.CreateParametric(
                LH_BusID.CriticalImpact, LH_ZoneHint.Torso,
                LH_Flags.ActiveBraking | LH_Flags.SuppressEms,
                0f, 0.2f, 0.9f, 0.5f, 0.7f, 0.8f, 180f, -50f, 60f, LH_WaveShape.Triangle);

            Assert.True(client.Send(in pkt));
            Assert.False(client.IsUsingSharedMemory);
            Assert.Equal(1, ReceiveUdpPacketCount(udpRx, expectedCount: 1, timeoutMs: 500));
        }
        finally
        {
            try { File.Delete(tempShm); } catch { }
        }
    }

    private static void ClearShmMagic(string path)
    {
        using var fs = new FileStream(path, FileMode.Open, FileAccess.ReadWrite, FileShare.ReadWrite | FileShare.Delete);
        fs.Seek(4, SeekOrigin.Begin);
        fs.Write(new byte[4], 0, 4);
        fs.Flush(flushToDisk: false);
    }

    private static void WriteRingHeadAndTail(string path, uint head, uint tail)
    {
        using var fs = new FileStream(path, FileMode.Open, FileAccess.ReadWrite, FileShare.ReadWrite | FileShare.Delete);
        byte[] buf = new byte[8];
        BitConverter.TryWriteBytes(buf.AsSpan(0, 4), head);
        BitConverter.TryWriteBytes(buf.AsSpan(4, 4), tail);
        fs.Seek(8, SeekOrigin.Begin);
        fs.Write(buf, 0, buf.Length);
        fs.Flush(flushToDisk: false);
    }

    private static int ReceiveUdpPacketCount(UdpClient udpRx, int expectedCount, int timeoutMs)
    {
        int received = 0;
        var ep = new IPEndPoint(IPAddress.Any, 0);
        long deadline = Environment.TickCount64 + timeoutMs;

        while (received < expectedCount && Environment.TickCount64 < deadline)
        {
            while (udpRx.Available > 0)
            {
                byte[] dgram = udpRx.Receive(ref ep);
                received += dgram.Length / 64;
            }
            if (received < expectedCount)
            {
                Thread.Sleep(5);
            }
        }
        return received;
    }

    private static void CreateMockShm(string path, uint ringCapacity = LH_IpcConstants.DefaultRingCapacity)
    {
        using var fs = new FileStream(path, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.ReadWrite | FileShare.Delete);
        fs.SetLength(LH_IpcConstants.TotalMemorySize);
        using var mmf = MemoryMappedFile.CreateFromFile(
            fs, null, LH_IpcConstants.TotalMemorySize,
            MemoryMappedFileAccess.ReadWrite, HandleInheritability.None, leaveOpen: true);
        using var acc = mmf.CreateViewAccessor(0, LH_IpcConstants.TotalMemorySize, MemoryMappedFileAccess.ReadWrite);
        var hdr = new LH_IPCHeader
        {
            protocol_version = LH_IpcConstants.ProtocolVersion,
            magic_signature = LH_IpcConstants.MagicSignature,
            ring_head = 0,
            ring_tail = 0,
            ring_capacity = ringCapacity
        };
        acc.Write(0, ref hdr);
    }

    private static uint ReadRingHead(string path)
    {
        using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        byte[] headerBytes = new byte[16];
        int read = fs.Read(headerBytes, 0, headerBytes.Length);
        Assert.Equal(16, read);
        return BitConverter.ToUInt32(headerBytes, 8);
    }

    [Fact]
    public async Task ConcurrentSendsOverUdp_AreThreadSafeAndDeliverAllPackets()
    {
        using var udpRx = new UdpClient(new IPEndPoint(IPAddress.Loopback, 0));
        udpRx.Client.ReceiveTimeout = 1000;
        int port = ((IPEndPoint)udpRx.Client.LocalEndPoint!).Port;

        using var client = new LhClient("127.0.0.1", port, forceUdpOnly: true);
        const int workers = 4;
        const int perWorker = 25;
        var tasks = new Task[workers];

        for (int w = 0; w < workers; w++)
        {
            tasks[w] = Task.Run(() =>
            {
                for (int i = 0; i < perWorker; i++)
                {
                    var pkt = LH_EventPacket.CreateParametric(
                        LH_BusID.WeaponRecoil, LH_ZoneHint.HandRight,
                        LH_Flags.ActiveBraking | LH_Flags.PreferEms,
                        1.80f, 0.20f, 0.50f, 0.22f, 0.85f, 0.90f, 120f, -40f, 45f, LH_WaveShape.Impulse);
                    Assert.True(client.Send(in pkt));
                }
            });
        }

        await Task.WhenAll(tasks);
        Assert.Equal(workers * perWorker, client.PacketsSent);
        Assert.Equal(0, client.SendErrors);
        int received = ReceiveUdpPacketCount(udpRx, expectedCount: workers * perWorker, timeoutMs: 1000);
        Assert.Equal(workers * perWorker, received);
    }

    [Fact]
    public void ShmClient_RingFull_FallsBackToUdp_WithoutDetachingShm_AndResumesAfterDrain()
    {
        string tempShm = Path.Combine(Path.GetTempPath(), $"lh_cs2_full_{Guid.NewGuid():N}.shm");
        using var udpRx = new UdpClient(new IPEndPoint(IPAddress.Loopback, 0));
        udpRx.Client.ReceiveTimeout = 500;
        int udpPort = ((IPEndPoint)udpRx.Client.LocalEndPoint!).Port;

        try
        {
            CreateMockShm(tempShm, ringCapacity: 4u);
            using var client = new LhClient(
                udpHost: "127.0.0.1",
                udpPort: udpPort,
                forceUdpOnly: false,
                customShmFilePath: tempShm,
                shmRetryIntervalMs: 60_000,
                shmInodeCheckIntervalMs: 60_000);

            Assert.True(client.IsUsingSharedMemory);

            var pkt = LH_EventPacket.CreateParametric(
                LH_BusID.WeaponRecoil, LH_ZoneHint.HandRight,
                LH_Flags.ActiveBraking | LH_Flags.PreferEms,
                1.80f, 0.20f, 0.50f, 0.22f, 0.85f, 0.90f, 120f, -40f, 45f, LH_WaveShape.Impulse);

            // Fill all 4 slots in the SHM ring
            for (int i = 0; i < 4; i++)
            {
                Assert.True(client.Send(in pkt));
            }
            Assert.Equal(4u, ReadRingHead(tempShm));

            // 5th packet hits ring-full guard: must keep SHM attached, preserve head=4, and deliver via UDP fallback
            Assert.True(client.Send(in pkt));
            Assert.True(client.IsUsingSharedMemory);
            Assert.Equal(4u, ReadRingHead(tempShm));
            Assert.Equal(1, ReceiveUdpPacketCount(udpRx, expectedCount: 1, timeoutMs: 500));

            // Simulate consumer draining the ring -> next Send resumes over SHM immediately
            WriteRingHeadAndTail(tempShm, head: 4u, tail: 4u);
            Assert.True(client.Send(in pkt));
            Assert.True(client.IsUsingSharedMemory);
            Assert.Equal(5u, ReadRingHead(tempShm));
        }
        finally
        {
            try { File.Delete(tempShm); } catch { }
        }
    }

    [Fact]
    public void ShmClient_Honors_LH_SHM_PATH_EnvironmentVariable()
    {
        if (OperatingSystem.IsWindows())
            return;

        string tempShm = Path.Combine(Path.GetTempPath(), $"lh_cs2_env_{Guid.NewGuid():N}.shm");
        string? prevEnv = Environment.GetEnvironmentVariable("LH_SHM_PATH");

        try
        {
            CreateMockShm(tempShm);
            Environment.SetEnvironmentVariable("LH_SHM_PATH", tempShm);

            using var client = new LhClient(
                udpHost: "127.0.0.1",
                udpPort: 19800,
                forceUdpOnly: false,
                customShmFilePath: null,
                shmRetryIntervalMs: 60_000,
                shmInodeCheckIntervalMs: 0);

            Assert.True(client.IsUsingSharedMemory);

            var pkt = LH_EventPacket.CreateParametric(
                LH_BusID.CriticalImpact, LH_ZoneHint.Torso,
                LH_Flags.ActiveBraking | LH_Flags.SuppressEms,
                0f, 0.2f, 0.9f, 0.5f, 0.7f, 0.8f, 180f, -50f, 60f, LH_WaveShape.Triangle);

            Assert.True(client.Send(in pkt));
            Assert.Equal(1u, ReadRingHead(tempShm));
        }
        finally
        {
            Environment.SetEnvironmentVariable("LH_SHM_PATH", prevEnv);
            try { File.Delete(tempShm); } catch { }
        }
    }
}
