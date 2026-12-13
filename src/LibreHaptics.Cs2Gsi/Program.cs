using System.IO.MemoryMappedFiles;
using System.Net;
using System.Net.Http;
using System.Net.Sockets;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;

namespace LibreHaptics.Cs2Gsi;

internal sealed class Program
{
    private const string ModGameId = "pc-CS2";

    private static async Task<int> Main(string[] args)
    {
        CliOptions cli;
        try
        {
            cli = ParseArgs(args);
        }
        catch (ArgumentException ex)
        {
            Console.Error.WriteLine($"[ERROR] {ex.Message}");
            PrintUsage();
            return 2;
        }

        if (cli.ShowHelp)
        {
            PrintUsage();
            return 0;
        }

        if (cli.ShowVersion)
        {
            string ver = Assembly.GetExecutingAssembly().GetName().Version?.ToString(3) ?? "1.0.0";
            Console.WriteLine($"LibreHaptics.Cs2Gsi {ver} (ABI v1.1)");
            return 0;
        }

        if (cli.RunSelfTest)
        {
            return await RunSelfTestAsync().ConfigureAwait(false);
        }

        string configPath = string.IsNullOrWhiteSpace(cli.ConfigPath)
            ? Cs2Config.GetDefaultConfigPath()
            : Path.GetFullPath(cli.ConfigPath);

        Cs2Config config;
        bool loadedFromDisk;
        try
        {
            config = Cs2Config.LoadOrDefault(configPath, out loadedFromDisk);
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"[ERROR] Failed to read config file '{configPath}': {ex.Message}");
            return 1;
        }

        ApplyEnvironmentAndCliOverrides(config, cli);

        if (cli.InitConfig)
        {
            try
            {
                if (File.Exists(configPath))
                {
                    Console.WriteLine($"[CONFIG] Config file already exists: {configPath}");
                }
                else
                {
                    config.SaveAtomic(configPath);
                    Console.WriteLine($"[CONFIG] Created default config file: {configPath}");
                }
                return 0;
            }
            catch (Exception ex)
            {
                Console.Error.WriteLine($"[ERROR] Failed to write config file '{configPath}': {ex.Message}");
                return 1;
            }
        }

        if (cli.InstallCfg)
        {
            return RunInstallCfg(config, cli.Cs2Dir);
        }

        if (cli.UninstallCfg)
        {
            return RunUninstallCfg(cli.Cs2Dir);
        }

        if (cli.InstallAutostart)
        {
            AutostartOperationResult res = AutostartManager.InstallAutostart(customConfigPath: cli.ConfigPath);
            if (!res.Success)
            {
                Console.Error.WriteLine($"[ERROR] {res.Message}");
                return 1;
            }
            Console.WriteLine($"[OK] {res.Message}");
            Console.WriteLine($"     Location: {res.Location}");
            return 0;
        }

        if (cli.UninstallAutostart)
        {
            AutostartOperationResult res = AutostartManager.UninstallAutostart();
            if (!res.Success)
            {
                Console.Error.WriteLine($"[ERROR] {res.Message}");
                return 1;
            }
            Console.WriteLine($"[OK] {res.Message}");
            return 0;
        }

        if (cli.PrintSteamLaunchOptions)
        {
            string exePath = AutostartManager.ResolveExecutablePath()
                ?? (OperatingSystem.IsWindows() ? @"C:\Path\To\LibreHaptics.Cs2Gsi.exe" : "/path/to/LibreHaptics.Cs2Gsi");
            string launchLine = AutostartManager.BuildSteamLaunchOptions(exePath, cli.ConfigPath);
            Console.WriteLine("Paste this into Steam -> Counter-Strike 2 -> Properties -> Launch Options:");
            Console.WriteLine();
            Console.WriteLine(launchLine);
            return 0;
        }

        return await RunServerAsync(config, configPath, loadedFromDisk).ConfigureAwait(false);
    }

    private static int RunInstallCfg(Cs2Config config, string? explicitCs2Dir)
    {
        try
        {
            string targetRoot;
            if (!string.IsNullOrWhiteSpace(explicitCs2Dir))
            {
                targetRoot = Path.GetFullPath(explicitCs2Dir);
                if (!Directory.Exists(targetRoot))
                {
                    Console.Error.WriteLine($"[ERROR] Specified CS2 directory does not exist: {targetRoot}");
                    return 1;
                }
            }
            else
            {
                Cs2Installation? detected = SteamCs2Locator.FindCs2Installation();
                if (detected == null)
                {
                    Console.Error.WriteLine("[ERROR] Could not auto-detect Counter-Strike 2 (Steam AppID 730).");
                    Console.Error.WriteLine("        Pass --cs2-dir \"<path-to-Counter-Strike Global Offensive>\" to specify it manually.");
                    return 1;
                }
                targetRoot = detected.GameRootDirectory;
                Console.WriteLine($"[STEAM] Detected CS2 ({detected.Kind}): {targetRoot}");
            }

            string installedPath = SteamCs2Locator.InstallGsiConfig(targetRoot, config.GetGsiUri(), config.AuthToken);
            Console.WriteLine($"[OK] Installed CS2 GSI config: {installedPath}");
            Console.WriteLine($"     Target URI : {config.GetGsiUri()}");
            if (config.UsesDefaultAuthToken)
            {
                Console.WriteLine("[WARN] Using the default GSI auth token. Consider setting a custom token via --token or config.json.");
            }
            return 0;
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"[ERROR] Failed to install CS2 GSI config: {ex.Message}");
            return 1;
        }
    }

    private static int RunUninstallCfg(string? explicitCs2Dir)
    {
        try
        {
            string targetRoot;
            if (!string.IsNullOrWhiteSpace(explicitCs2Dir))
            {
                targetRoot = Path.GetFullPath(explicitCs2Dir);
            }
            else
            {
                Cs2Installation? detected = SteamCs2Locator.FindCs2Installation();
                if (detected == null)
                {
                    Console.Error.WriteLine("[ERROR] Could not auto-detect Counter-Strike 2 (Steam AppID 730).");
                    Console.Error.WriteLine("        Pass --cs2-dir \"<path-to-Counter-Strike Global Offensive>\" to specify it manually.");
                    return 1;
                }
                targetRoot = detected.GameRootDirectory;
            }

            if (SteamCs2Locator.UninstallGsiConfig(targetRoot, out string removedPath))
            {
                Console.WriteLine($"[OK] Removed CS2 GSI config: {removedPath}");
            }
            else
            {
                Console.WriteLine($"[INFO] GSI config was not present: {removedPath}");
            }
            return 0;
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"[ERROR] Failed to uninstall CS2 GSI config: {ex.Message}");
            return 1;
        }
    }

    private static async Task<int> RunServerAsync(Cs2Config config, string configPath, bool loadedFromDisk)
    {
        using var client = new LhClient(config.UdpHost, config.UdpPort, config.ForceUdpOnly);
        client.TransportChanged += (prev, curr, reason) =>
        {
            Console.WriteLine($"[LibreHaptics] Transport switch: {prev} -> {curr} ({reason})");
        };

        using var processor = new GsiHapticsProcessor(client, config, enableBackgroundTimer: true);
        var serverOptions = new GsiHttpServerOptions
        {
            BindHost = config.GsiHost,
            Port = config.GsiPort,
            AllowNonLoopback = config.AllowNonLoopback,
            RequireAuthToken = config.RequireAuthToken,
            ExpectedAuthToken = config.AuthToken
        };

        await using var server = new GsiHttpServer(
            serverOptions,
            root => processor.ProcessGameState(root, Environment.TickCount64),
            warn =>
            {
                if (!config.Quiet)
                {
                    Console.Error.WriteLine($"[WARN] {warn}");
                }
            });

        // Announce active game ID to LibreHaptics Player before accepting GSI HTTP traffic
        client.SendSetActiveGame(ModGameId);

        try
        {
            server.Start();
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"[ERROR] Could not start GSI HTTP server on {config.GetGsiUri()}: {ex.Message}");
            return 1;
        }

        Console.WriteLine($"[GSI Server] Listening on {server.BoundUrl} (POST only, max {GsiHttpServerOptions.DefaultMaxBodyBytes / 1024} KB)");
        Console.WriteLine($"[LibreHaptics] Active transport: {client.ActiveTransportLabel} (Dual-Transport: SHM 128 KB + UDP {client.UdpHost}:{client.UdpPort})");
        if (loadedFromDisk)
        {
            Console.WriteLine($"[CONFIG] Loaded: {configPath}");
        }

        if (!config.RequireAuthToken)
        {
            Console.WriteLine("[WARN] GSI authentication token validation is DISABLED (--disable-auth). Only use on trusted loopback interfaces.");
        }
        else if (config.UsesDefaultAuthToken)
        {
            Console.WriteLine("[WARN] Using the default GSI auth token. Set a custom token via --token, CS2_GSI_TOKEN, or config.json for better local isolation.");
        }

        if (!config.Quiet)
        {
            Console.WriteLine("[GSI Server] Launch Counter-Strike 2 and join a match. Press Ctrl+C or send SIGTERM to stop.\n");
        }

        using var cts = new CancellationTokenSource();
        void RequestShutdown(string signalName)
        {
            if (!cts.IsCancellationRequested)
            {
                Console.WriteLine($"\n[GSI Server] Received {signalName}, shutting down...");
                cts.Cancel();
            }
        }

        Console.CancelKeyPress += (_, e) =>
        {
            e.Cancel = true;
            RequestShutdown("SIGINT (Ctrl+C)");
        };

        using PosixSignalRegistration? sigTerm = TryRegisterPosixSignal(PosixSignal.SIGTERM, () => RequestShutdown("SIGTERM"));
        using PosixSignalRegistration? sigInt = TryRegisterPosixSignal(PosixSignal.SIGINT, () => RequestShutdown("SIGINT"));

        await server.RunAsync(cts.Token).ConfigureAwait(false);

        Console.WriteLine($"[LibreHaptics] Stopped cleanly. Packets sent: {client.PacketsSent}, transport errors: {client.SendErrors}.");
        return 0;
    }

    private static PosixSignalRegistration? TryRegisterPosixSignal(PosixSignal signal, Action handler)
    {
        try
        {
            return PosixSignalRegistration.Create(signal, ctx =>
            {
                ctx.Cancel = true;
                handler();
            });
        }
        catch (PlatformNotSupportedException)
        {
            return null;
        }
    }

    private static void ApplyEnvironmentAndCliOverrides(Cs2Config config, CliOptions cli)
    {
        string? envToken = Environment.GetEnvironmentVariable("CS2_GSI_TOKEN");
        if (!string.IsNullOrWhiteSpace(envToken))
            config.AuthToken = envToken.Trim();

        string? envUdpHost = Environment.GetEnvironmentVariable("LH_UDP_HOST");
        if (!string.IsNullOrWhiteSpace(envUdpHost))
            config.UdpHost = envUdpHost.Trim();

        string? envUdpPortRaw = Environment.GetEnvironmentVariable("LH_UDP_PORT");
        if (int.TryParse(envUdpPortRaw, out int envUdpPort) && envUdpPort is > 0 and <= 65535)
            config.UdpPort = envUdpPort;

        if (!string.IsNullOrWhiteSpace(cli.GsiUrl))
        {
            if (!Uri.TryCreate(cli.GsiUrl, UriKind.Absolute, out Uri? uri) ||
                !string.Equals(uri.Scheme, "http", StringComparison.OrdinalIgnoreCase))
            {
                throw new ArgumentException($"Invalid --gsi-url '{cli.GsiUrl}'. Expected an http:// URL such as http://127.0.0.1:3000/.");
            }
            config.GsiHost = uri.Host;
            config.GsiPort = uri.Port;
        }

        if (!string.IsNullOrWhiteSpace(cli.GsiHost))
            config.GsiHost = cli.GsiHost.Trim();

        if (cli.GsiPort.HasValue)
            config.GsiPort = cli.GsiPort.Value;

        if (cli.AllowNonLoopback)
            config.AllowNonLoopback = true;

        if (!string.IsNullOrWhiteSpace(cli.Token))
            config.AuthToken = cli.Token.Trim();

        if (cli.DisableAuth)
            config.RequireAuthToken = false;

        if (!string.IsNullOrWhiteSpace(cli.UdpHost))
            config.UdpHost = cli.UdpHost.Trim();

        if (cli.UdpPort.HasValue)
            config.UdpPort = cli.UdpPort.Value;

        if (cli.ForceUdpOnly)
            config.ForceUdpOnly = true;

        if (cli.Quiet)
            config.Quiet = true;

        config.Normalize();
    }

    private static CliOptions ParseArgs(string[] args)
    {
        var opts = new CliOptions();
        for (int i = 0; i < args.Length; i++)
        {
            string arg = args[i];
            switch (arg)
            {
                case "--help":
                case "-h":
                    opts.ShowHelp = true;
                    break;
                case "--version":
                case "-v":
                    opts.ShowVersion = true;
                    break;
                case "--self-test":
                    opts.RunSelfTest = true;
                    break;
                case "--init-config":
                    opts.InitConfig = true;
                    break;
                case "--install-cfg":
                    opts.InstallCfg = true;
                    break;
                case "--uninstall-cfg":
                    opts.UninstallCfg = true;
                    break;
                case "--install-autostart":
                    opts.InstallAutostart = true;
                    break;
                case "--uninstall-autostart":
                    opts.UninstallAutostart = true;
                    break;
                case "--steam-launch-options":
                    opts.PrintSteamLaunchOptions = true;
                    break;
                case "--udp-only":
                    opts.ForceUdpOnly = true;
                    break;
                case "--allow-non-loopback":
                    opts.AllowNonLoopback = true;
                    break;
                case "--disable-auth":
                    opts.DisableAuth = true;
                    break;
                case "--quiet":
                case "-q":
                    opts.Quiet = true;
                    break;
                case "--config":
                    opts.ConfigPath = RequireValue(args, ref i, "--config");
                    break;
                case "--cs2-dir":
                    opts.Cs2Dir = RequireValue(args, ref i, "--cs2-dir");
                    break;
                case "--gsi-url":
                    opts.GsiUrl = RequireValue(args, ref i, "--gsi-url");
                    break;
                case "--gsi-host":
                    opts.GsiHost = RequireValue(args, ref i, "--gsi-host");
                    break;
                case "--gsi-port":
                    opts.GsiPort = ParsePort(RequireValue(args, ref i, "--gsi-port"), "--gsi-port", allowZero: true);
                    break;
                case "--token":
                    opts.Token = RequireValue(args, ref i, "--token");
                    break;
                case "--host":
                    opts.UdpHost = RequireValue(args, ref i, "--host");
                    break;
                case "--port":
                    opts.UdpPort = ParsePort(RequireValue(args, ref i, "--port"), "--port", allowZero: false);
                    break;
                default:
                    throw new ArgumentException($"Unknown option: '{arg}'.");
            }
        }

        return opts;
    }

    private static string RequireValue(string[] args, ref int index, string flagName)
    {
        if (index + 1 >= args.Length)
            throw new ArgumentException($"Option '{flagName}' requires a value.");
        return args[++index];
    }

    private static int ParsePort(string raw, string flagName, bool allowZero)
    {
        int min = allowZero ? 0 : 1;
        if (!int.TryParse(raw, out int port) || port < min || port > 65535)
            throw new ArgumentException($"Invalid port for '{flagName}': '{raw}'. Expected {min}..65535.");
        return port;
    }

    private static void PrintUsage()
    {
        Console.WriteLine("LibreHaptics.Cs2Gsi - LibreHaptics ABI v1.1 Bridge for Counter-Strike 2 (Valve GSI)");
        Console.WriteLine();
        Console.WriteLine("Usage:");
        Console.WriteLine("  LibreHaptics.Cs2Gsi [options]");
        Console.WriteLine();
        Console.WriteLine("Setup commands:");
        Console.WriteLine("  --install-cfg              Auto-detect CS2 and install gamestate_integration_librehaptics.cfg");
        Console.WriteLine("  --uninstall-cfg            Remove gamestate_integration_librehaptics.cfg from CS2");
        Console.WriteLine("  --install-autostart        Register automatic background startup on OS login (systemd/XDG or Windows Run)");
        Console.WriteLine("  --uninstall-autostart      Remove automatic background startup registration");
        Console.WriteLine("  --steam-launch-options     Print ready-to-paste Steam Launch Options to auto-start with CS2");
        Console.WriteLine("  --cs2-dir <path>           Manually specify the Counter-Strike Global Offensive folder");
        Console.WriteLine("  --init-config              Generate a default JSON config file at the standard config path");
        Console.WriteLine("  --config <path>            Load or initialize config from a custom JSON file path");
        Console.WriteLine();
        Console.WriteLine("Server and transport options:");
        Console.WriteLine("  --gsi-url <url>            GSI HTTP listener URL (default: http://127.0.0.1:3000/)");
        Console.WriteLine("  --gsi-host <ip>            GSI bind IP (default: 127.0.0.1)");
        Console.WriteLine("  --gsi-port <port>          GSI bind port (default: 3000)");
        Console.WriteLine("  --allow-non-loopback       Allow binding GSI HTTP server outside 127.0.0.1 / ::1");
        Console.WriteLine("  --token <secret>           Expected GSI auth.token (or set CS2_GSI_TOKEN env var)");
        Console.WriteLine("  --disable-auth             Explicitly disable GSI auth.token verification");
        Console.WriteLine("  --host <ip>                LibreHaptics UDP fallback host (default: 127.0.0.1 or LH_UDP_HOST)");
        Console.WriteLine("  --port <port>              LibreHaptics UDP fallback port (default: 19800 or LH_UDP_PORT)");
        Console.WriteLine("  --udp-only                 Skip 128 KB Shared Memory and send over UDP only");
        Console.WriteLine("  --quiet, -q                Suppress per-event console logs");
        Console.WriteLine("  --self-test                Run built-in ABI, GSI, SHM, and HTTP verification tests");
        Console.WriteLine("  --version, -v              Print version information");
        Console.WriteLine("  --help, -h                 Show this help message");
    }

    // =========================================================================
    // Built-in verification suite (--self-test)
    // =========================================================================
    private static async Task<int> RunSelfTestAsync()
    {
        Console.WriteLine("=== [LibreHaptics.Cs2Gsi ABI v1.1 Self-Test] ===");
        int passed = 0;

        static void Assert(bool cond, string msg)
        {
            if (!cond) throw new InvalidOperationException("ASSERT FAILED: " + msg);
        }

        try
        {
            // 1. Strict ABI v1.1 struct sizes, offsets, and FNV-1a vectors
            Assert(Marshal.SizeOf<LH_EventPacket>() == 64, "sizeof(LH_EventPacket) must be 64");
            Assert(Marshal.SizeOf<LH_IPCHeader>() == 256, "sizeof(LH_IPCHeader) must be 256");
            Assert((ushort)LH_Flags.PreferEms == 0x0010, "LH_Flags.PreferEms must be 0x0010");
            Assert((ushort)LH_Flags.SuppressEms == 0x0020, "LH_Flags.SuppressEms must be 0x0020");
            Assert(LH_IpcConstants.ComputeEffectHash("Flashlight") == 0xE7060113u, "FNV-1a parity vector 'Flashlight'");
            Assert(LH_IpcConstants.ComputeEffectHash("Shotgun2x") == 0x850757E7u, "FNV-1a parity vector 'Shotgun2x'");

            var refPkt = LH_EventPacket.CreateParametric(
                LH_BusID.WeaponRecoil, LH_ZoneHint.HandRight,
                LH_Flags.ActiveBraking | LH_Flags.PreferEms,
                1.80f, 0.20f, 0.50f, 0.18f,
                0.95f, 0.92f, 145f, -55f, 52f, LH_WaveShape.Impulse);
            refPkt.target_display_time_ns = 0x1122334455667788UL;
            refPkt.sequence_id = 77;

            byte[] wire = new byte[64];
            LhClient.WritePacketLittleEndian(wire, in refPkt);
            Assert(BitConverter.ToUInt64(wire, 0x00) == 0x1122334455667788UL, "offset 0x00");
            Assert(BitConverter.ToUInt32(wire, 0x08) == 77u, "offset 0x08");
            Assert(wire[0x0C] == (byte)LH_BusID.WeaponRecoil, "offset 0x0C");
            Assert(wire[0x0D] == (byte)LH_PayloadType.Parametric, "offset 0x0D");
            Assert(wire[0x0E] == (byte)LH_ZoneHint.HandRight, "offset 0x0E");
            Assert(wire[0x0F] == 0, "offset 0x0F");
            Assert(BitConverter.ToUInt16(wire, 0x10) == (ushort)(LH_Flags.ActiveBraking | LH_Flags.PreferEms), "offset 0x10");
            Assert(BitConverter.ToUInt16(wire, 0x12) == 0, "offset 0x12");
            Assert(MathF.Abs(BitConverter.ToSingle(wire, 0x14) - 1.80f) < 1e-5f, "offset 0x14");
            Assert(MathF.Abs(BitConverter.ToSingle(wire, 0x24) - 0.95f) < 1e-5f, "offset 0x24");
            Assert(wire[0x38] == (byte)LH_WaveShape.Impulse, "offset 0x38");
            for (int i = 0x39; i < 64; i++) Assert(wire[i] == 0, $"reserved/hash byte 0x{i:X2} must be 0 when effectHash=0");
            Console.WriteLine("[PASS] Test 1: ABI v1.1 64-byte layout, offsets (0x00..0x3F), and FNV-1a parity");
            passed++;

            // 2. UDP loopback + CS2 GSI state machine verification
            using var rx = new UdpClient(new IPEndPoint(IPAddress.Loopback, 0));
            rx.Client.ReceiveTimeout = 1000;
            int rxPort = ((IPEndPoint)rx.Client.LocalEndPoint!).Port;

            using (var udpClient = new LhClient("127.0.0.1", rxPort, forceUdpOnly: true))
            {
                using var proc = new GsiHapticsProcessor(udpClient, verboseLog: false);

                static List<LH_EventPacket> ReceiveAll(UdpClient sock, int minExpected = 0, int waitMs = 150)
                {
                    var list = new List<LH_EventPacket>();
                    var ep = new IPEndPoint(IPAddress.Any, 0);
                    long deadline = Environment.TickCount64 + waitMs;
                    do
                    {
                        while (sock.Available > 0)
                        {
                            byte[] data = sock.Receive(ref ep);
                            Assert(data.Length > 0 && data.Length % 64 == 0, $"Datagram must be N*64 B, got {data.Length}");
                            for (int off = 0; off < data.Length; off += 64)
                            {
                                list.Add(LhClient.ReadPacketLittleEndian(data.AsSpan(off, 64)));
                            }
                        }
                        if (list.Count >= minExpected) break;
                        Thread.Sleep(5);
                    }
                    while (Environment.TickCount64 < deadline);
                    return list;
                }

                void Feed(string json, long nowMs)
                {
                    using var doc = JsonDocument.Parse(json);
                    proc.ProcessGameState(doc.RootElement, nowMs);
                    Thread.Sleep(5);
                }

                // Baseline freezetime
                Feed("""
                {
                  "provider": { "steamid": "111" },
                  "round": { "phase": "freezetime" },
                  "player": {
                    "steamid": "111", "activity": "playing",
                    "state": { "health": 100, "armor": 100, "helmet": true, "flashed": 0, "smoked": 0, "burning": 0 },
                    "weapons": { "w0": { "name": "weapon_ak47", "type": "Rifle", "state": "active", "ammo_clip": 30 } }
                  }
                }
                """, 1000);
                _ = ReceiveAll(rx, minExpected: 1);

                // AK-47 shot -> HandRight PreferEms + Torso shoulder SuppressEms
                Feed("""
                {
                  "provider": { "steamid": "111" },
                  "round": { "phase": "live" },
                  "player": {
                    "steamid": "111", "activity": "playing",
                    "state": { "health": 100, "armor": 100, "helmet": true, "flashed": 0, "smoked": 0, "burning": 0 },
                    "weapons": { "w0": { "name": "weapon_ak47", "type": "Rifle", "state": "active", "ammo_clip": 29 } }
                  }
                }
                """, 1050);
                var akPkts = ReceiveAll(rx, minExpected: 2);
                Assert(akPkts.Any(p => p.bus_id == LH_BusID.WeaponRecoil && p.zone_hint == LH_ZoneHint.HandRight && (p.flags & LH_Flags.PreferEms) != 0),
                    "AK-47 shot must emit HandRight WeaponRecoil with PreferEms");
                Assert(akPkts.Any(p => p.bus_id == LH_BusID.WeaponRecoil && p.zone_hint == LH_ZoneHint.Torso && (p.flags & LH_Flags.SuppressEms) != 0),
                    "AK-47 rifle must also emit Torso shoulder kick with SuppressEms");

                // Armor hit + duplicate suppression + body hit + spectator filter
                Feed("""
                {
                  "provider": { "steamid": "111" },
                  "round": { "phase": "live" },
                  "player": {
                    "steamid": "111", "activity": "playing",
                    "state": { "health": 80, "armor": 88, "helmet": true, "flashed": 0, "smoked": 0, "burning": 0 },
                    "weapons": { "w0": { "name": "weapon_ak47", "type": "Rifle", "state": "active", "ammo_clip": 29 } }
                  }
                }
                """, 1150);
                var armorPkts = ReceiveAll(rx, minExpected: 1);
                Assert(armorPkts.Count == 1 && armorPkts[0].bus_id == LH_BusID.CriticalImpact && (armorPkts[0].flags & LH_Flags.SuppressEms) != 0,
                    "Armor hit must emit 1 CriticalImpact with SuppressEms");

                Feed("""
                {
                  "provider": { "steamid": "111" },
                  "round": { "phase": "live" },
                  "player": {
                    "steamid": "999", "activity": "playing",
                    "state": { "health": 10, "armor": 0, "flashed": 255, "smoked": 0, "burning": 0 },
                    "weapons": {}
                  }
                }
                """, 1250);
                Assert(ReceiveAll(rx, minExpected: 0, waitMs: 25).Count == 0, "Spectator filter must ignore remote player state");

                Assert(udpClient.PacketsSent >= 3 && udpClient.SendErrors == 0, "UDP self-test packets delivered without errors");
                Console.WriteLine($"[PASS] Test 2: UDP loopback (127.0.0.1:{rxPort}) & CS2 GSI state machine ({udpClient.PacketsSent} packets)");
                passed++;
            }

            // 3. 128 KB Shared Memory SPSC ring write & Linux inode replacement refresh
            string tempShm = Path.Combine(Path.GetTempPath(), $"lh_cs2_selftest_{Guid.NewGuid():N}.shm");
            try
            {
                InitializeMockShmFile(tempShm);
                using (var shmClient = new LhClient(customShmFilePath: tempShm, shmInodeCheckIntervalMs: 0))
                {
                    Assert(shmClient.IsUsingSharedMemory, "LhClient must attach to valid 128 KB SHM segment");
                    var p1 = LH_EventPacket.CreateParametric(
                        LH_BusID.WeaponRecoil, LH_ZoneHint.HandRight,
                        LH_Flags.ActiveBraking | LH_Flags.PreferEms,
                        1.80f, 0.20f, 0.50f, 0.20f, 0.90f, 0.90f, 140f, -40f, 45f, LH_WaveShape.Impulse);
                    Assert(shmClient.Send(in p1), "Initial SHM Send must succeed");

                    if (OperatingSystem.IsLinux())
                    {
                        // Simulate LibreHaptics Player restart replacing the backing SHM file with a new inode
                        File.Delete(tempShm);
                        InitializeMockShmFile(tempShm);
                        Assert(shmClient.Send(in p1), "SHM Send after inode replacement must succeed");
                        Assert(shmClient.IsUsingSharedMemory && shmClient.ShmReconnectCount >= 1,
                            "LhClient must detect replaced Linux SHM inode and reattach");
                    }
                }

                using (var fs = new FileStream(tempShm, FileMode.Open, FileAccess.Read, FileShare.ReadWrite))
                {
                    byte[] dump = new byte[LH_IpcConstants.RingOffset + LH_EventPacket.PacketSizeBytes];
                    int read = fs.Read(dump, 0, dump.Length);
                    Assert(read == dump.Length, "Read SHM header + slot 0");
                    uint head = BitConverter.ToUInt32(dump, 8);
                    Assert(head == 1u, $"SHM ring_head must be 1 on active segment, got {head}");
                }

                Console.WriteLine("[PASS] Test 3: 128 KB SHM SPSC ring write & inode replacement recovery");
                passed++;
            }
            finally
            {
                try { File.Delete(tempShm); } catch { }
            }

            // 4. Loopback GSI HTTP server verification (method, auth, body limit, valid POST)
            int receivedValid = 0;
            const string selfTestToken = "SELF_TEST_SECRET_TOKEN";
            await using (var server = new GsiHttpServer(
                new GsiHttpServerOptions
                {
                    BindHost = "127.0.0.1",
                    Port = 0,
                    RequireAuthToken = true,
                    ExpectedAuthToken = selfTestToken,
                    MaxBodyBytes = 4096
                },
                _ => Interlocked.Increment(ref receivedValid)))
            {
                server.Start();
                using var serverCts = new CancellationTokenSource();
                Task runTask = server.RunAsync(serverCts.Token);

                using var http = new HttpClient { BaseAddress = new Uri(server.BoundUrl) };

                using var getResp = await http.GetAsync("/").ConfigureAwait(false);
                Assert(getResp.StatusCode == HttpStatusCode.MethodNotAllowed, $"GET must return 405, got {getResp.StatusCode}");

                using var badTokenResp = await http.PostAsync("/", new StringContent("""{"auth":{"token":"WRONG"}}""", Encoding.UTF8, "application/json")).ConfigureAwait(false);
                Assert(badTokenResp.StatusCode == HttpStatusCode.Forbidden, $"Wrong token must return 403, got {badTokenResp.StatusCode}");

                using (var tcp = new TcpClient())
                {
                    await tcp.ConnectAsync(IPAddress.Loopback, server.BoundPort).ConfigureAwait(false);
                    using NetworkStream ns = tcp.GetStream();
                    byte[] reqBytes = Encoding.ASCII.GetBytes("POST / HTTP/1.1\r\nHost: 127.0.0.1\r\nContent-Length: 5000\r\n\r\n");
                    await ns.WriteAsync(reqBytes).ConfigureAwait(false);
                    await ns.FlushAsync().ConfigureAwait(false);
                    using var sr = new StreamReader(ns, Encoding.ASCII);
                    string statusLine = await sr.ReadLineAsync().ConfigureAwait(false) ?? string.Empty;
                    Assert(statusLine.Contains("413", StringComparison.Ordinal), $"Oversized body must return 413, got '{statusLine}'");
                }

                using var validResp = await http.PostAsync("/", new StringContent("""{"auth":{"token":"SELF_TEST_SECRET_TOKEN"}}""", Encoding.UTF8, "application/json")).ConfigureAwait(false);
                Assert(validResp.StatusCode == HttpStatusCode.OK && Volatile.Read(ref receivedValid) == 1,
                    $"Valid POST must return 200 and invoke handler once, got {validResp.StatusCode}");

                serverCts.Cancel();
                await runTask.ConfigureAwait(false);
                Console.WriteLine("[PASS] Test 4: Loopback GSI HTTP server (405 method, 403 auth, 413 body limit, 200 valid POST)");
                passed++;
            }

            Console.WriteLine($"=== ALL {passed} SELF-TESTS PASSED ===");
            return 0;
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"[FAIL] {ex.Message}");
            return 1;
        }
    }

    private static void InitializeMockShmFile(string path)
    {
        using var fs = new FileStream(path, FileMode.Create, FileAccess.ReadWrite, FileShare.ReadWrite);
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
            ring_capacity = LH_IpcConstants.DefaultRingCapacity
        };
        acc.Write(0, ref hdr);
    }

    private sealed class CliOptions
    {
        public bool ShowHelp { get; set; }
        public bool ShowVersion { get; set; }
        public bool RunSelfTest { get; set; }
        public bool InitConfig { get; set; }
        public bool InstallCfg { get; set; }
        public bool UninstallCfg { get; set; }
        public bool InstallAutostart { get; set; }
        public bool UninstallAutostart { get; set; }
        public bool PrintSteamLaunchOptions { get; set; }
        public bool ForceUdpOnly { get; set; }
        public bool AllowNonLoopback { get; set; }
        public bool DisableAuth { get; set; }
        public bool Quiet { get; set; }

        public string? ConfigPath { get; set; }
        public string? Cs2Dir { get; set; }
        public string? GsiUrl { get; set; }
        public string? GsiHost { get; set; }
        public int? GsiPort { get; set; }
        public string? Token { get; set; }
        public string? UdpHost { get; set; }
        public int? UdpPort { get; set; }
    }
}
