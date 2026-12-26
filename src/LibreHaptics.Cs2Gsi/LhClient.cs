using System.Buffers.Binary;
using System.IO.MemoryMappedFiles;
using System.Net;
using System.Net.Sockets;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text;

namespace LibreHaptics.Cs2Gsi;

/// <summary>
/// Haptic mixer bus identifier (LibreHaptics ABI v1.1).
/// </summary>
public enum LH_BusID : byte
{
    CriticalImpact = 0,
    WeaponRecoil = 1,
    Environment = 2,
    PlayerVitals = 3,
    UiFeedback = 4
}

/// <summary>
/// Payload union discriminator in the 64-byte <see cref="LH_EventPacket"/> (ABI v1.1).
/// </summary>
public enum LH_PayloadType : byte
{
    Parametric = 0,
    PcmStream = 1,
    Legacy = 2,
    Control = 3
}

/// <summary>
/// Control operation code for <see cref="LH_PayloadType.Control"/> packets (offset 0x24, ABI v1.1).
/// </summary>
public enum LH_ControlOp : byte
{
    None = 0,
    SetActiveGame = 1,
    StopByHash = 2
}

/// <summary>
/// Anatomical zone hint in the Torso Coordinate System (TCS, ABI v1.1).
/// </summary>
public enum LH_ZoneHint : byte
{
    Torso = 0,
    Head = 1,
    ArmLeft = 2,
    ArmRight = 3,
    HandLeft = 4,
    HandRight = 5,
    Feet = 6
}

/// <summary>
/// Event packet modifier bitmask (offset 0x10, ABI v1.1).
/// </summary>
[Flags]
public enum LH_Flags : ushort
{
    None = 0,
    ActiveBraking = 1 << 0, // 0x0001
    BypassLimiter = 1 << 1, // 0x0002
    Penetration = 1 << 2,   // 0x0004
    Headshot = 1 << 3,      // 0x0008
    PreferEms = 1 << 4,     // 0x0010 (ABI v1.1)
    SuppressEms = 1 << 5,   // 0x0020 (ABI v1.1)
    ReplaceByHash = 1 << 6, // 0x0040 (ABI v1.1)
    StopByHash = 1 << 7,    // 0x0080 (ABI v1.1)
    Sustained = 1 << 8,     // 0x0100 (ABI v1.1)
    SuppressVibro = 1 << 9  // 0x0200 (ABI v1.1)
}

/// <summary>
/// Base waveform shape for parametric synthesis (offset 0x38, ABI v1.1).
/// </summary>
public enum LH_WaveShape : byte
{
    Sine = 0,
    Triangle = 1,
    Square = 2,
    Noise = 3,
    Impulse = 4
}

/// <summary>
/// Shared ABI v1.1 IPC constants for 128 KB Shared Memory and UDP fallback.
/// </summary>
public static class LH_IpcConstants
{
    public const string WindowsChannelName = @"Local\LH_SharedHapticInterface_v1";
    public const string PosixChannelName = "/librehaptics_loom_v1";
    public const string PosixShmFileName = "librehaptics_loom_v1";

    public const int TotalMemorySize = 131072; // 128 KB
    public const int HeaderSize = 256;
    public const int RingOffset = 256;
    public const int DefaultRingCapacity = 1020;
    public const int PcmBufferOffset = 0x10000;
    public const int TelemetryOffset = 0x1FF00;

    public const string DefaultUdpHost = "127.0.0.1";
    public const int DefaultUdpPort = 19800;

    public const uint MagicSignature = 0x4D4F4F4Cu; // 'LOOM'
    public const uint ProtocolVersion = 0x00010000u;
    public const uint ProtocolMajorMask = 0xFFFF0000u;

    /// <summary>
    /// Computes the canonical 32-bit FNV-1a lowercase ASCII effect hash for LHFX override matching.
    /// </summary>
    public static uint ComputeEffectHash(string? effectId)
    {
        if (string.IsNullOrEmpty(effectId))
            return 0u;

        uint hash = 0x811C9DC5u;
        foreach (char c in effectId)
        {
            byte b = (byte)(c is >= 'A' and <= 'Z' ? c + 32 : c);
            hash ^= b;
            hash *= 0x01000193u;
        }
        return hash;
    }
}

/// <summary>
/// Strict 64-byte LibreHaptics ABI v1.1 event packet (Little-Endian, Pack = 8).
/// </summary>
[StructLayout(LayoutKind.Explicit, Size = 64, Pack = 8)]
public struct LH_EventPacket
{
    public const int PacketSizeBytes = 64;

    [FieldOffset(0x00)] public ulong target_display_time_ns;
    [FieldOffset(0x08)] public uint sequence_id;
    [FieldOffset(0x0C)] public LH_BusID bus_id;
    [FieldOffset(0x0D)] public LH_PayloadType payload_type;
    [FieldOffset(0x0E)] public LH_ZoneHint zone_hint;
    [FieldOffset(0x0F)] public byte reserved_byte;
    [FieldOffset(0x10)] public LH_Flags flags;
    [FieldOffset(0x12)] public ushort reserved_flags;
    [FieldOffset(0x14)] public float entry_pos_x;
    [FieldOffset(0x18)] public float entry_pos_y;
    [FieldOffset(0x1C)] public float entry_pos_z;
    [FieldOffset(0x20)] public float spread_radius;

    // Parametric synthesis union (0x24 .. 0x3F)
    [FieldOffset(0x24)] public float energy;
    [FieldOffset(0x28)] public float attack_sharpness;
    [FieldOffset(0x2C)] public float base_freq_hz;
    [FieldOffset(0x30)] public float freq_glide_hz;
    [FieldOffset(0x34)] public float decay_ms;
    [FieldOffset(0x38)] public LH_WaveShape wave_shape;
    [FieldOffset(0x39)] public byte reserved_0;
    [FieldOffset(0x3A)] public byte reserved_1;
    [FieldOffset(0x3B)] public byte reserved_2;
    [FieldOffset(0x3C)] public uint effect_hash;

    public static LH_EventPacket CreateParametric(
        LH_BusID bus,
        LH_ZoneHint zone,
        LH_Flags flags,
        float x, float y, float z,
        float spreadRadius,
        float energy,
        float sharpness,
        float baseFreqHz,
        float freqGlideHz,
        float decayMs,
        LH_WaveShape waveShape,
        uint effectHash = 0u)
    {
        return new LH_EventPacket
        {
            target_display_time_ns = 0,
            sequence_id = 0,
            bus_id = bus,
            payload_type = LH_PayloadType.Parametric,
            zone_hint = zone,
            reserved_byte = 0,
            flags = flags,
            reserved_flags = 0,
            entry_pos_x = Sanitize(x, 0f),
            entry_pos_y = Sanitize(y, 0f),
            entry_pos_z = Sanitize(z, 1f),
            spread_radius = Math.Clamp(Sanitize(spreadRadius, 0.50f), 0.01f, 2.50f),
            energy = Math.Clamp(Sanitize(energy, 0f), 0f, 2.0f),
            attack_sharpness = Math.Clamp(Sanitize(sharpness, 0.5f), 0f, 1.0f),
            base_freq_hz = Math.Clamp(Sanitize(baseFreqHz, 120f), 5.0f, 500.0f),
            freq_glide_hz = Math.Clamp(Sanitize(freqGlideHz, 0f), -450.0f, 450.0f),
            decay_ms = Math.Clamp(Sanitize(decayMs, 60f), 1.0f, 2000.0f),
            wave_shape = waveShape,
            reserved_0 = 0,
            reserved_1 = 0,
            reserved_2 = 0,
            effect_hash = effectHash
        };
    }

    /// <summary>
    /// Creates a 64-byte ABI v1.1 Control frame announcing the active game ID (up to 24 UTF-8 bytes).
    /// </summary>
    public static byte[] CreateSetActiveGameControlBytes(string gameId)
    {
        byte[] buffer = new byte[PacketSizeBytes];
        buffer[0x0D] = (byte)LH_PayloadType.Control;
        buffer[0x24] = (byte)LH_ControlOp.SetActiveGame;

        if (!string.IsNullOrWhiteSpace(gameId))
        {
            byte[] utf8 = Encoding.UTF8.GetBytes(gameId.Trim());
            int len = Math.Min(utf8.Length, 24);
            Buffer.BlockCopy(utf8, 0, buffer, 0x28, len);
        }

        return buffer;
    }

    /// <summary>
    /// Creates a 64-byte ABI v1.1 Control frame stopping active sustained voices matching <paramref name="effectHash"/>.
    /// </summary>
    public static byte[] CreateStopByHashControlBytes(uint effectHash)
    {
        byte[] buffer = new byte[PacketSizeBytes];
        buffer[0x0D] = (byte)LH_PayloadType.Control;
        buffer[0x24] = (byte)LH_ControlOp.StopByHash;
        BinaryPrimitives.WriteUInt32LittleEndian(buffer.AsSpan(0x3C, 4), effectHash);
        return buffer;
    }

    private static float Sanitize(float v, float fallback) => float.IsFinite(v) ? v : fallback;
}

/// <summary>
/// 128 KB Shared Memory segment header (offset 0x00000 .. 0x000FF, 256 bytes).
/// </summary>
[StructLayout(LayoutKind.Explicit, Size = 256, Pack = 8)]
public struct LH_IPCHeader
{
    [FieldOffset(0x00)] public uint protocol_version;
    [FieldOffset(0x04)] public uint magic_signature;
    [FieldOffset(0x08)] public uint ring_head;
    [FieldOffset(0x0C)] public uint ring_tail;
    [FieldOffset(0x10)] public uint ring_capacity;
    [FieldOffset(0x14)] public uint dropped_packets;
    [FieldOffset(0x18)] public uint pcm_write_head;
}

/// <summary>
/// Interface for haptic packet dispatch (implemented by <see cref="LhClient"/> and test doubles).
/// </summary>
public interface ILhPacketSink
{
    string ActiveTransportLabel { get; }
    bool Send(in LH_EventPacket packet);
    bool SendBatch(ReadOnlySpan<LH_EventPacket> packets);
    bool SendStopByHash(uint effectHash);
}

/// <summary>
/// Dual-transport LibreHaptics ABI v1.1 client for .NET 8 (Linux + Windows):
/// 1) Primary: 128 KB Shared Memory SPSC lock-free ring buffer (with Linux inode replacement detection),
/// 2) Fallback: non-blocking UDP datagrams (N x 64 B) to LH_UDP_HOST:LH_UDP_PORT (default 127.0.0.1:19800).
/// </summary>
public sealed class LhClient : ILhPacketSink, IDisposable
{
    private readonly object _sendLock = new();
    private readonly long _shmRetryIntervalMs;
    private readonly long _shmInodeCheckIntervalMs;
    private readonly string _udpHost;
    private readonly int _udpPort;
    private readonly bool _forceUdpOnly;
    private readonly string? _customShmFilePath;

    private MemoryMappedFile? _mmf;
    private MemoryMappedViewAccessor? _accessor;
    private string? _attachedShmFilePath;
    private PosixFileId? _attachedPosixFileId;
    private uint _ringCapacity = LH_IpcConstants.DefaultRingCapacity;
    private long _lastShmAttemptMs;
    private long _lastInodeCheckMs;
    private string _lastNotifiedTransportLabel;

    private UdpClient? _udpClient;
    private IPEndPoint? _udpEndPoint;
    private byte[] _udpScratch = new byte[LH_EventPacket.PacketSizeBytes * 8];

    private uint _sequence;
    private string? _activeGameId;
    private bool _suppressTransportChangedReannounce;
    private bool _disposed;
    private long _packetsSent;
    private long _sendErrors;
    private long _shmReconnectCount;

    public bool IsUsingSharedMemory
    {
        get
        {
            lock (_sendLock)
            {
                return _accessor != null;
            }
        }
    }

    public string UdpHost => _udpHost;
    public int UdpPort => _udpPort;
    public long PacketsSent => Interlocked.Read(ref _packetsSent);
    public long SendErrors => Interlocked.Read(ref _sendErrors);
    public long ShmReconnectCount => Interlocked.Read(ref _shmReconnectCount);

    public string ActiveTransportLabel =>
        IsUsingSharedMemory ? "SHM (128 KB)" : $"UDP ({_udpHost}:{_udpPort})";

    /// <summary>
    /// Raised once whenever the active transport switches between SHM and UDP (or reattaches to a new SHM inode).
    /// Parameters: (previousLabel, currentLabel, reason).
    /// </summary>
    public event Action<string, string, string>? TransportChanged;

    public LhClient(
        string? udpHost = null,
        int? udpPort = null,
        bool forceUdpOnly = false,
        string? customShmFilePath = null,
        long shmRetryIntervalMs = 2000,
        long shmInodeCheckIntervalMs = 500)
    {
        _shmRetryIntervalMs = Math.Max(0, shmRetryIntervalMs);
        _shmInodeCheckIntervalMs = Math.Max(0, shmInodeCheckIntervalMs);
        _lastShmAttemptMs = -_shmRetryIntervalMs;

        string? envHost = Environment.GetEnvironmentVariable("LH_UDP_HOST");
        string? envPortRaw = Environment.GetEnvironmentVariable("LH_UDP_PORT");

        _udpHost = !string.IsNullOrWhiteSpace(udpHost)
            ? udpHost.Trim()
            : (!string.IsNullOrWhiteSpace(envHost) ? envHost.Trim() : LH_IpcConstants.DefaultUdpHost);

        int resolvedPort = LH_IpcConstants.DefaultUdpPort;
        if (udpPort is > 0 and <= 65535)
        {
            resolvedPort = udpPort.Value;
        }
        else if (int.TryParse(envPortRaw, out int envPort) && envPort is > 0 and <= 65535)
        {
            resolvedPort = envPort;
        }

        _udpPort = resolvedPort;
        _forceUdpOnly = forceUdpOnly;
        _customShmFilePath = customShmFilePath;

        if (!_forceUdpOnly)
        {
            TryConnectSharedMemory(notifyOnChange: false);
        }

        EnsureUdpSocket();
        _lastNotifiedTransportLabel = ActiveTransportLabel;
    }

    public bool TryConnectSharedMemory()
    {
        lock (_sendLock)
        {
            return TryConnectSharedMemory(notifyOnChange: true);
        }
    }

    private bool TryConnectSharedMemory(bool notifyOnChange)
    {
        if (_disposed || _forceUdpOnly) return false;
        if (_accessor != null) return true;

        _lastShmAttemptMs = Environment.TickCount64;
        FileStream? fs = null;
        string? backingPath = null;
        PosixFileId? posixId = null;

        try
        {
            string? explicitFilePath = !string.IsNullOrWhiteSpace(_customShmFilePath)
                ? _customShmFilePath.Trim()
                : null;

            if (explicitFilePath == null && !OperatingSystem.IsWindows())
            {
                string? envShmPath = Environment.GetEnvironmentVariable("LH_SHM_PATH");
                explicitFilePath = !string.IsNullOrWhiteSpace(envShmPath)
                    ? envShmPath.Trim()
                    : Path.Combine("/dev/shm", LH_IpcConstants.PosixShmFileName);
            }

            if (explicitFilePath != null)
            {
                backingPath = explicitFilePath;
                if (!File.Exists(backingPath)) return false;

                fs = new FileStream(
                    backingPath,
                    FileMode.Open,
                    FileAccess.ReadWrite,
                    FileShare.ReadWrite | FileShare.Delete);
                if (fs.Length < LH_IpcConstants.TotalMemorySize)
                {
                    fs.Dispose();
                    return false;
                }

                if (OperatingSystem.IsLinux())
                {
                    PosixFileIdentity.TryGetForHandle(fs.SafeFileHandle, out posixId);
                }

                _mmf = MemoryMappedFile.CreateFromFile(
                    fs, mapName: null, capacity: LH_IpcConstants.TotalMemorySize,
                    MemoryMappedFileAccess.ReadWrite, HandleInheritability.None, leaveOpen: false);
                fs = null;
            }
            else if (OperatingSystem.IsWindows())
            {
                try
                {
                    _mmf = MemoryMappedFile.OpenExisting(
                        LH_IpcConstants.WindowsChannelName,
                        MemoryMappedFileRights.ReadWrite);
                }
                catch (FileNotFoundException)
                {
                    string? envShmPath = Environment.GetEnvironmentVariable("LH_SHM_PATH");
                    if (string.IsNullOrWhiteSpace(envShmPath))
                        return false;

                    backingPath = envShmPath.Trim();
                    if (!File.Exists(backingPath)) return false;

                    fs = new FileStream(
                        backingPath,
                        FileMode.Open,
                        FileAccess.ReadWrite,
                        FileShare.ReadWrite | FileShare.Delete);
                    if (fs.Length < LH_IpcConstants.TotalMemorySize)
                    {
                        fs.Dispose();
                        return false;
                    }

                    _mmf = MemoryMappedFile.CreateFromFile(
                        fs, mapName: null, capacity: LH_IpcConstants.TotalMemorySize,
                        MemoryMappedFileAccess.ReadWrite, HandleInheritability.None, leaveOpen: false);
                    fs = null;
                }
            }

            if (_mmf == null)
                return false;

            _accessor = _mmf.CreateViewAccessor(0, LH_IpcConstants.TotalMemorySize, MemoryMappedFileAccess.ReadWrite);
            _accessor.Read(0, out LH_IPCHeader header);

            long maxRingBytes = LH_IpcConstants.PcmBufferOffset - LH_IpcConstants.RingOffset;
            bool versionValid = (header.protocol_version & LH_IpcConstants.ProtocolMajorMask) ==
                                (LH_IpcConstants.ProtocolVersion & LH_IpcConstants.ProtocolMajorMask);
            bool valid = versionValid
                         && header.magic_signature == LH_IpcConstants.MagicSignature
                         && header.ring_capacity > 0
                         && (long)header.ring_capacity * LH_EventPacket.PacketSizeBytes <= maxRingBytes;

            if (!valid)
            {
                CleanupSharedMemory();
                return false;
            }

            _ringCapacity = header.ring_capacity;
            _attachedShmFilePath = backingPath;
            _attachedPosixFileId = posixId;
            _lastInodeCheckMs = Environment.TickCount64;

            if (notifyOnChange)
            {
                NotifyTransportChangeIfNeeded("Attached to LibreHaptics Shared Memory");
            }
            return true;
        }
        catch
        {
            try { fs?.Dispose(); } catch { }
            CleanupSharedMemory();
            return false;
        }
    }

    /// <summary>
    /// Announces the active game identifier via ABI v1.1 Control.SetActiveGame.
    /// </summary>
    public bool SendSetActiveGame(string gameId)
    {
        if (string.IsNullOrWhiteSpace(gameId))
            return false;

        string trimmed = gameId.Trim();
        byte[] controlBytes = LH_EventPacket.CreateSetActiveGameControlBytes(trimmed);
        LH_EventPacket controlPacket = ReadPacketLittleEndian(controlBytes);

        lock (_sendLock)
        {
            if (_disposed)
                return false;

            _activeGameId = trimmed;
            return Send(in controlPacket);
        }
    }

    /// <summary>
    /// Stops active sustained voices matching <paramref name="effectHash"/> via ABI v1.1 Control.StopByHash.
    /// </summary>
    public bool SendStopByHash(uint effectHash)
    {
        if (effectHash == 0u)
            return false;

        byte[] controlBytes = LH_EventPacket.CreateStopByHashControlBytes(effectHash);
        LH_EventPacket controlPacket = ReadPacketLittleEndian(controlBytes);

        lock (_sendLock)
        {
            if (_disposed)
                return false;

            return Send(in controlPacket);
        }
    }

    public bool Send(in LH_EventPacket packet)
    {
        ReadOnlySpan<LH_EventPacket> single = MemoryMarshal.CreateReadOnlySpan(ref Unsafe.AsRef(in packet), 1);
        return SendBatch(single);
    }

    public bool SendBatch(ReadOnlySpan<LH_EventPacket> packets)
    {
        if (packets.IsEmpty) return false;

        lock (_sendLock)
        {
            if (_disposed) return false;

            long now = Environment.TickCount64;

            // Detect POSIX SHM file unlink or inode replacement (e.g., LibreHaptics Player restarted)
            if (_accessor != null && _attachedShmFilePath != null &&
                (now - _lastInodeCheckMs) >= _shmInodeCheckIntervalMs)
            {
                _lastInodeCheckMs = now;
                if (HasBackingShmFileChanged())
                {
                    CleanupSharedMemory();
                    if (TryConnectSharedMemory(notifyOnChange: false))
                    {
                        Interlocked.Increment(ref _shmReconnectCount);
                        string label = ActiveTransportLabel;
                        _lastNotifiedTransportLabel = label;
                        TransportChanged?.Invoke(label, label, "Reattached to recreated Linux SHM inode");
                        ReannounceActiveGameIfNeeded();
                    }
                    else
                    {
                        NotifyTransportChangeIfNeeded("SHM segment closed or replaced; falling back to UDP");
                    }
                }
            }

            if (!_forceUdpOnly && _accessor == null)
            {
                if (now - _lastShmAttemptMs >= _shmRetryIntervalMs)
                {
                    TryConnectSharedMemory(notifyOnChange: true);
                }
            }

            if (_accessor != null)
            {
                try
                {
                    for (int i = 0; i < packets.Length; i++)
                    {
                        LH_EventPacket copy = packets[i];
                        if (copy.payload_type != LH_PayloadType.Control && copy.sequence_id == 0)
                        {
                            copy.sequence_id = ++_sequence;
                        }

                        ShmWriteStatus writeStatus = WritePacketShmSpsc(in copy);
                        if (writeStatus == ShmWriteStatus.RingFull)
                        {
                            // Keep SHM attached; fall back to UDP for remaining packets so unread ring slots are never overwritten.
                            return SendBatchUdp(packets.Slice(i));
                        }

                        if (writeStatus == ShmWriteStatus.Invalidated)
                        {
                            CleanupSharedMemory();
                            // Attempt an immediate reattach in case Player already recreated the segment
                            if (TryConnectSharedMemory(notifyOnChange: false) &&
                                WritePacketShmSpsc(in copy) == ShmWriteStatus.Ok)
                            {
                                Interlocked.Increment(ref _shmReconnectCount);
                                string label = ActiveTransportLabel;
                                _lastNotifiedTransportLabel = label;
                                TransportChanged?.Invoke(label, label, "Reattached to refreshed SHM segment");
                                ReannounceActiveGameIfNeeded();
                                Interlocked.Increment(ref _packetsSent);
                                continue;
                            }

                            NotifyTransportChangeIfNeeded("SHM magic invalidated; falling back to UDP");
                            return SendBatchUdp(packets.Slice(i));
                        }

                        Interlocked.Increment(ref _packetsSent);
                    }

                    return true;
                }
                catch
                {
                    CleanupSharedMemory();
                    NotifyTransportChangeIfNeeded("SHM write failed; falling back to UDP");
                }
            }

            return SendBatchUdp(packets);
        }
    }

    private bool HasBackingShmFileChanged()
    {
        string? path = _attachedShmFilePath;
        if (string.IsNullOrEmpty(path))
            return false;

        if (!File.Exists(path))
            return true;

        if (_attachedPosixFileId.HasValue && OperatingSystem.IsLinux())
        {
            if (!PosixFileIdentity.TryGetForPath(path, out PosixFileId? currentId) || !currentId.HasValue)
                return true;

            return !currentId.Value.Equals(_attachedPosixFileId.Value);
        }

        return false;
    }

    private void NotifyTransportChangeIfNeeded(string reason)
    {
        string current = ActiveTransportLabel;
        if (string.Equals(_lastNotifiedTransportLabel, current, StringComparison.Ordinal))
            return;

        string prev = _lastNotifiedTransportLabel;
        _lastNotifiedTransportLabel = current;
        TransportChanged?.Invoke(prev, current, reason);
        ReannounceActiveGameIfNeeded();
    }

    private void ReannounceActiveGameIfNeeded()
    {
        string? gameId = _activeGameId;
        if (_disposed || _suppressTransportChangedReannounce || string.IsNullOrWhiteSpace(gameId))
            return;

        _suppressTransportChangedReannounce = true;
        try
        {
            byte[] controlBytes = LH_EventPacket.CreateSetActiveGameControlBytes(gameId);
            LH_EventPacket controlPacket = ReadPacketLittleEndian(controlBytes);
            Send(in controlPacket);
        }
        finally
        {
            _suppressTransportChangedReannounce = false;
        }
    }

    private bool SendBatchUdp(ReadOnlySpan<LH_EventPacket> packets)
    {
        if (!EnsureUdpSocket() || _udpClient == null || _udpEndPoint == null)
        {
            Interlocked.Increment(ref _sendErrors);
            return false;
        }

        int totalBytes = packets.Length * LH_EventPacket.PacketSizeBytes;
        if (_udpScratch.Length < totalBytes)
        {
            _udpScratch = new byte[totalBytes];
        }

        for (int i = 0; i < packets.Length; i++)
        {
            LH_EventPacket copy = packets[i];
            if (copy.payload_type != LH_PayloadType.Control && copy.sequence_id == 0)
            {
                copy.sequence_id = ++_sequence;
            }
            WritePacketLittleEndian(_udpScratch.AsSpan(i * LH_EventPacket.PacketSizeBytes, LH_EventPacket.PacketSizeBytes), in copy);
        }

        try
        {
            int sent = _udpClient.Send(_udpScratch, totalBytes, _udpEndPoint);
            if (sent == totalBytes)
            {
                Interlocked.Add(ref _packetsSent, packets.Length);
                return true;
            }
            Interlocked.Increment(ref _sendErrors);
            return false;
        }
        catch (SocketException)
        {
            // Isolate socket errors (e.g. EWOULDBLOCK or no active UDP listener)
            Interlocked.Increment(ref _sendErrors);
            return false;
        }
        catch (ObjectDisposedException)
        {
            return false;
        }
    }

    private enum ShmWriteStatus
    {
        Ok,
        RingFull,
        Invalidated
    }

    private unsafe ShmWriteStatus WritePacketShmSpsc(in LH_EventPacket pkt)
    {
        if (_accessor == null) return ShmWriteStatus.Invalidated;

        byte* basePtr = null;
        _accessor.SafeMemoryMappedViewHandle.AcquirePointer(ref basePtr);
        try
        {
            if (basePtr == null) return ShmWriteStatus.Invalidated;
            byte* ptr = basePtr + _accessor.PointerOffset;

            // Verify magic signature 'LOOM' is still active
            uint magic = Volatile.Read(ref Unsafe.AsRef<uint>(ptr + 4));
            if (magic != LH_IpcConstants.MagicSignature) return ShmWriteStatus.Invalidated;

            ref uint ringHeadRef = ref Unsafe.AsRef<uint>(ptr + 8);
            ref uint ringTailRef = ref Unsafe.AsRef<uint>(ptr + 12);
            uint currentHead = Volatile.Read(ref ringHeadRef);
            uint currentTail = Volatile.Read(ref ringTailRef);
            if (unchecked(currentHead - currentTail) >= _ringCapacity)
            {
                return ShmWriteStatus.RingFull;
            }

            uint slot = currentHead % _ringCapacity;
            long packetOffset = LH_IpcConstants.RingOffset + (long)slot * LH_EventPacket.PacketSizeBytes;

            Unsafe.WriteUnaligned(ptr + packetOffset, pkt);
            Thread.MemoryBarrier();
            Volatile.Write(ref ringHeadRef, unchecked(currentHead + 1u));
            return ShmWriteStatus.Ok;
        }
        finally
        {
            if (basePtr != null)
            {
                _accessor.SafeMemoryMappedViewHandle.ReleasePointer();
            }
        }
    }

    private bool EnsureUdpSocket()
    {
        if (_udpClient != null && _udpEndPoint != null) return true;

        try
        {
            if (!IPAddress.TryParse(_udpHost, out IPAddress? ip))
            {
                ip = IPAddress.Loopback;
            }
            _udpEndPoint = new IPEndPoint(ip, _udpPort);
            _udpClient = new UdpClient(ip.AddressFamily);
            _udpClient.Client.Blocking = false;
            _udpClient.Client.SendTimeout = 20;
            return true;
        }
        catch
        {
            CleanupUdp();
            return false;
        }
    }

    public static void WritePacketLittleEndian(Span<byte> dest, in LH_EventPacket pkt)
    {
        if (dest.Length < LH_EventPacket.PacketSizeBytes)
        {
            throw new ArgumentException("Destination buffer must be at least 64 bytes.", nameof(dest));
        }

        if (pkt.payload_type == LH_PayloadType.Control)
        {
            // Preserve raw 64-byte layout for Control frames (offset 0x24..0x3F holds op + UTF-8 gameId)
            MemoryMarshal.Write(dest.Slice(0, LH_EventPacket.PacketSizeBytes), in pkt);
            return;
        }

        dest.Slice(0, LH_EventPacket.PacketSizeBytes).Clear();
        BinaryPrimitives.WriteUInt64LittleEndian(dest.Slice(0x00, 8), pkt.target_display_time_ns);
        BinaryPrimitives.WriteUInt32LittleEndian(dest.Slice(0x08, 4), pkt.sequence_id);
        dest[0x0C] = (byte)pkt.bus_id;
        dest[0x0D] = (byte)pkt.payload_type;
        dest[0x0E] = (byte)pkt.zone_hint;
        dest[0x0F] = 0;
        BinaryPrimitives.WriteUInt16LittleEndian(dest.Slice(0x10, 2), (ushort)pkt.flags);
        BinaryPrimitives.WriteUInt16LittleEndian(dest.Slice(0x12, 2), 0);
        BinaryPrimitives.WriteSingleLittleEndian(dest.Slice(0x14, 4), pkt.entry_pos_x);
        BinaryPrimitives.WriteSingleLittleEndian(dest.Slice(0x18, 4), pkt.entry_pos_y);
        BinaryPrimitives.WriteSingleLittleEndian(dest.Slice(0x1C, 4), pkt.entry_pos_z);
        BinaryPrimitives.WriteSingleLittleEndian(dest.Slice(0x20, 4), pkt.spread_radius);
        BinaryPrimitives.WriteSingleLittleEndian(dest.Slice(0x24, 4), pkt.energy);
        BinaryPrimitives.WriteSingleLittleEndian(dest.Slice(0x28, 4), pkt.attack_sharpness);
        BinaryPrimitives.WriteSingleLittleEndian(dest.Slice(0x2C, 4), pkt.base_freq_hz);
        BinaryPrimitives.WriteSingleLittleEndian(dest.Slice(0x30, 4), pkt.freq_glide_hz);
        BinaryPrimitives.WriteSingleLittleEndian(dest.Slice(0x34, 4), pkt.decay_ms);
        dest[0x38] = (byte)pkt.wave_shape;
        BinaryPrimitives.WriteUInt32LittleEndian(dest.Slice(0x3C, 4), pkt.effect_hash);
    }

    public static LH_EventPacket ReadPacketLittleEndian(ReadOnlySpan<byte> src)
    {
        if (src.Length < LH_EventPacket.PacketSizeBytes)
        {
            throw new ArgumentException("Source buffer must be at least 64 bytes.", nameof(src));
        }

        if ((LH_PayloadType)src[0x0D] == LH_PayloadType.Control)
        {
            return MemoryMarshal.Read<LH_EventPacket>(src.Slice(0, LH_EventPacket.PacketSizeBytes));
        }

        return new LH_EventPacket
        {
            target_display_time_ns = BinaryPrimitives.ReadUInt64LittleEndian(src.Slice(0x00, 8)),
            sequence_id = BinaryPrimitives.ReadUInt32LittleEndian(src.Slice(0x08, 4)),
            bus_id = (LH_BusID)src[0x0C],
            payload_type = (LH_PayloadType)src[0x0D],
            zone_hint = (LH_ZoneHint)src[0x0E],
            reserved_byte = src[0x0F],
            flags = (LH_Flags)BinaryPrimitives.ReadUInt16LittleEndian(src.Slice(0x10, 2)),
            reserved_flags = BinaryPrimitives.ReadUInt16LittleEndian(src.Slice(0x12, 2)),
            entry_pos_x = BinaryPrimitives.ReadSingleLittleEndian(src.Slice(0x14, 4)),
            entry_pos_y = BinaryPrimitives.ReadSingleLittleEndian(src.Slice(0x18, 4)),
            entry_pos_z = BinaryPrimitives.ReadSingleLittleEndian(src.Slice(0x1C, 4)),
            spread_radius = BinaryPrimitives.ReadSingleLittleEndian(src.Slice(0x20, 4)),
            energy = BinaryPrimitives.ReadSingleLittleEndian(src.Slice(0x24, 4)),
            attack_sharpness = BinaryPrimitives.ReadSingleLittleEndian(src.Slice(0x28, 4)),
            base_freq_hz = BinaryPrimitives.ReadSingleLittleEndian(src.Slice(0x2C, 4)),
            freq_glide_hz = BinaryPrimitives.ReadSingleLittleEndian(src.Slice(0x30, 4)),
            decay_ms = BinaryPrimitives.ReadSingleLittleEndian(src.Slice(0x34, 4)),
            wave_shape = (LH_WaveShape)src[0x38],
            reserved_0 = src[0x39],
            reserved_1 = src[0x3A],
            reserved_2 = src[0x3B],
            effect_hash = BinaryPrimitives.ReadUInt32LittleEndian(src.Slice(0x3C, 4))
        };
    }

    private void CleanupSharedMemory()
    {
        try { _accessor?.Dispose(); } catch { }
        _accessor = null;
        try { _mmf?.Dispose(); } catch { }
        _mmf = null;
        _attachedShmFilePath = null;
        _attachedPosixFileId = null;
    }

    private void CleanupUdp()
    {
        try { _udpClient?.Dispose(); } catch { }
        _udpClient = null;
        _udpEndPoint = null;
    }

    public void Dispose()
    {
        lock (_sendLock)
        {
            if (_disposed) return;
            _disposed = true;
            CleanupSharedMemory();
            CleanupUdp();
        }
    }

    internal readonly record struct PosixFileId(uint DevMajor, uint DevMinor, ulong Inode);

    /// <summary>
    /// Architecture-independent Linux file identity lookup using <c>statx(2)</c>.
    /// </summary>
    private static class PosixFileIdentity
    {
        private const int AtFdCwd = -100;
        private const int AtEmptyPath = 0x1000;
        private const uint StatxIno = 0x00000100u;

        // Fixed Linux kernel UAPI struct statx offsets (identical on x86_64 and aarch64)
        private const int StatxStructSize = 256;
        private const int OffsetIno = 0x20;
        private const int OffsetDevMajor = 0x88;
        private const int OffsetDevMinor = 0x8C;

        [DllImport("libc", EntryPoint = "statx", SetLastError = true)]
        private static extern unsafe int StatxPath(
            int dirfd,
            [MarshalAs(UnmanagedType.LPUTF8Str)] string pathname,
            int flags,
            uint mask,
            byte* statxbuf);

        public static unsafe bool TryGetForPath(string path, out PosixFileId? fileId)
        {
            fileId = null;
            if (!OperatingSystem.IsLinux() || string.IsNullOrEmpty(path))
                return false;

            try
            {
                byte* buf = stackalloc byte[StatxStructSize];
                new Span<byte>(buf, StatxStructSize).Clear();
                int rc = StatxPath(AtFdCwd, path, 0, StatxIno, buf);
                if (rc != 0)
                    return false;

                fileId = Parse(new ReadOnlySpan<byte>(buf, StatxStructSize));
                return true;
            }
            catch (DllNotFoundException)
            {
                return false;
            }
            catch (EntryPointNotFoundException)
            {
                return false;
            }
        }

        public static unsafe bool TryGetForHandle(SafeHandle handle, out PosixFileId? fileId)
        {
            fileId = null;
            if (!OperatingSystem.IsLinux() || handle.IsInvalid || handle.IsClosed)
                return false;

            bool addedRef = false;
            try
            {
                handle.DangerousAddRef(ref addedRef);
                int fd = (int)handle.DangerousGetHandle();
                byte* buf = stackalloc byte[StatxStructSize];
                new Span<byte>(buf, StatxStructSize).Clear();
                int rc = StatxPath(fd, string.Empty, AtEmptyPath, StatxIno, buf);
                if (rc != 0)
                    return false;

                fileId = Parse(new ReadOnlySpan<byte>(buf, StatxStructSize));
                return true;
            }
            catch (DllNotFoundException)
            {
                return false;
            }
            catch (EntryPointNotFoundException)
            {
                return false;
            }
            finally
            {
                if (addedRef)
                {
                    handle.DangerousRelease();
                }
            }
        }

        private static PosixFileId Parse(ReadOnlySpan<byte> buf)
        {
            ulong ino = BinaryPrimitives.ReadUInt64LittleEndian(buf.Slice(OffsetIno, 8));
            uint devMajor = BinaryPrimitives.ReadUInt32LittleEndian(buf.Slice(OffsetDevMajor, 4));
            uint devMinor = BinaryPrimitives.ReadUInt32LittleEndian(buf.Slice(OffsetDevMinor, 4));
            return new PosixFileId(devMajor, devMinor, ino);
        }
    }
}
