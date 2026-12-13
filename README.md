# LibreHaptics for Counter-Strike 2 (`pc-CS2`)

Cross-platform haptic feedback bridge for **Counter-Strike 2** on **Windows** and **Linux** (including Steam Deck, Bazzite, and Flatpak Steam).

## VAC Safety

This integration uses **only official Valve Game State Integration (GSI)** over local HTTP (`127.0.0.1`).

- **No memory reading**
- **No DLL injection**
- **No game file modifications** (only a standard Valve `.cfg` file in `game/csgo/cfg`)

Because it relies purely on Valve's built-in GSI feature, it is safe to use with VAC.

## Supported Haptic Effects

- **Weapon recoil:** Tuned per weapon class (AWP and snipers, shotguns, rifles and machine guns, SMGs, heavy and light pistols), with hand recoil and shoulder kick on long guns.
- **Damage impacts:** Distinct feedback for kevlar vest hits, helmet dinks and shatters, and direct unarmored body hits.
- **Combat and utility:** Flashbang head disorientation, Molotov and incendiary fire crackle, smoke cloud ambiance, and tactical or empty reloads.
- **Bomb (C4) events:** Planting and defusing pulses, bomb planted alert, bomb defused cue, and C4 explosion shockwave.
- **Match feedback and vitals:** Kill and headshot kill confirmation, round MVP cue, round phase cues, player death, and low-health heartbeat.
- **Spectator and menu filtering:** Automatically ignores spectated teammates and pauses cleanly in the main menu.

## Quick Setup: Windows

1. Open **LibreHaptics Player** and connect your haptic vest or gear.
2. Download `LibreHaptics-CS2-win-x64.zip` from [GitHub Releases](https://github.com/LibreHaptics/pc-CS2/releases) and extract it to a folder of your choice.
3. Open PowerShell or Command Prompt in that folder and install the CS2 GSI config automatically:
   ```powershell
   .\LibreHaptics.Cs2Gsi.exe --install-cfg
   ```
   *(If you installed the config from LibreHaptics Player's catalog, you can skip this step.)*
4. Start the bridge before launching Counter-Strike 2:
   ```powershell
   .\LibreHaptics.Cs2Gsi.exe
   ```
5. Launch **Counter-Strike 2** and join a match.

No Administrator privileges are required. The bridge binds only to `127.0.0.1:3000` by default.

## Quick Setup: Linux (Native Steam, Flatpak Steam, Steam Deck, Bazzite)

1. Start **LibreHaptics Player** and connect your haptic hardware.
2. Download `LibreHaptics-CS2-linux-x64.tar.gz` from [GitHub Releases](https://github.com/LibreHaptics/pc-CS2/releases) and extract it:
   ```bash
   tar -xzf LibreHaptics-CS2-linux-x64.tar.gz
   cd LibreHaptics-CS2-linux-x64
   chmod +x LibreHaptics.Cs2Gsi
   ```
3. Install the CS2 GSI config automatically (detects native Steam, Flatpak Steam, and Snap Steam libraries):
   ```bash
   ./LibreHaptics.Cs2Gsi --install-cfg
   ```
   If CS2 is in a custom folder, specify it directly:
   ```bash
   ./LibreHaptics.Cs2Gsi --install-cfg --cs2-dir "/path/to/Counter-Strike Global Offensive"
   ```
4. Run the bridge:
   ```bash
   ./LibreHaptics.Cs2Gsi
   ```
5. Launch **Counter-Strike 2** and join a match.

### Steam Deck / Bazzite / Flatpak Steam Notes

- Flatpak Steam stores CS2 under `~/.var/app/com.valvesoftware.Steam/.local/share/Steam/steamapps/common/Counter-Strike Global Offensive/` (or on an external SD card library listed in `libraryfolders.vdf`). `--install-cfg` scans all of these automatically.
- The bridge handles `SIGTERM` and `SIGINT` cleanly, so you can also run it as a `systemd --user` background service.
- On Linux, the bridge uses LibreHaptics 128 KB Shared Memory (`/dev/shm/librehaptics_loom_v1`) when available and automatically switches to local UDP (`127.0.0.1:19800`) if LibreHaptics Player restarts or is closed.

## Automatic Startup

You do not have to start the bridge manually every time you play:

- **Built-in LibreHaptics Player auto-start (easiest):** When **Counter-Strike 2 (`pc-CS2`)** is installed from LibreHaptics Player's catalog and **Auto-start Counter-Strike 2 GSI bridge (:3000) when CS2 runs** is enabled in Settings, LibreHaptics Player starts and stops the CS2 GSI receiver automatically whenever `cs2` / `cs2.exe` runs.
- **Standalone bridge on OS login (Linux `systemd --user` / XDG, Windows HKCU Run):**
  ```bash
  ./LibreHaptics.Cs2Gsi --install-autostart
  ```
  (On Windows: `.\LibreHaptics.Cs2Gsi.exe --install-autostart`, no Administrator rights required.) Remove it anytime with `--uninstall-autostart`.
- **Steam Launch Options (starts only while CS2 runs):**
  ```bash
  ./LibreHaptics.Cs2Gsi --steam-launch-options
  ```
  Paste the printed line into **Steam -> Counter-Strike 2 -> Properties -> Launch Options**.

## Configuration

Generate an editable JSON configuration file with:

```bash
./LibreHaptics.Cs2Gsi --init-config
```

Default config locations:

- **Linux:** `~/.config/librehaptics-cs2/config.json` (or `$XDG_CONFIG_HOME/librehaptics-cs2/config.json`)
- **Windows:** `%APPDATA%\LibreHaptics\cs2-gsi\config.json`

Inside `config.json`, you can customize:

- `gsiHost`, `gsiPort`: Local HTTP bind address and port (default `127.0.0.1:3000`).
- `authToken`: Shared secret checked against `auth.token` in CS2's GSI requests. If you change it, re-run `--install-cfg` so CS2 uses the same token.
- `globalIntensity`: Master strength multiplier (`0.0` to `2.0`).
- `preferEms`: Set to `false` to disable EMS pulses globally and use vibration only.
- `lowHealthThreshold`: HP value where the low-health heartbeat starts (default `25`).
- `effects`: Individual `true` / `false` toggles (`recoil`, `damage`, `flashbang`, `fire`, `smoke`, `reload`, `bomb`, `death`, `roundPhase`, `heartbeat`, `killFeedback`, `mvpFeedback`).
- `multipliers`: Individual strength multipliers (`0.0` to `2.0`) for each effect.

## Command-Line Options

| Option | Description |
|---|---|
| `--install-cfg` | Auto-detect CS2 and install `gamestate_integration_librehaptics.cfg` |
| `--uninstall-cfg` | Remove `gamestate_integration_librehaptics.cfg` without touching other `.cfg` files |
| `--install-autostart` | Register automatic background startup on OS login (`systemd --user` / XDG on Linux, HKCU Run on Windows) |
| `--uninstall-autostart` | Remove automatic background startup registration |
| `--steam-launch-options` | Print ready-to-paste Steam Launch Options to start the bridge with CS2 |
| `--cs2-dir <path>` | Manually specify the CS2 install folder for install or uninstall |
| `--init-config` | Create a default `config.json` file |
| `--config <path>` | Use a custom JSON config file path |
| `--gsi-url <url>` | Override GSI listener URL (default: `http://127.0.0.1:3000/`) |
| `--gsi-host <ip>` | Override GSI bind IP (default: `127.0.0.1`) |
| `--gsi-port <port>` | Override GSI bind port (default: `3000`) |
| `--allow-non-loopback` | Allow binding outside `127.0.0.1` / `::1` |
| `--token <secret>` | Override expected GSI `auth.token` (also supported via `CS2_GSI_TOKEN`) |
| `--disable-auth` | Explicitly disable GSI token verification |
| `--host <ip>` | Override LibreHaptics UDP fallback host (also `LH_UDP_HOST`) |
| `--port <port>` | Override LibreHaptics UDP fallback port (also `LH_UDP_PORT`) |
| `--udp-only` | Disable Shared Memory and send packets via UDP only |
| `--quiet`, `-q` | Hide per-event console output |
| `--self-test` | Run built-in ABI, GSI, SHM, and HTTP verification checks |
| `--version`, `-v` | Show bridge version |
| `--help`, `-h` | Show help message |

## Troubleshooting

- **No haptics in-game:**
  - Verify `gamestate_integration_librehaptics.cfg` exists in `Counter-Strike Global Offensive/game/csgo/cfg/`.
  - Restart Counter-Strike 2 after running `--install-cfg` (CS2 only loads GSI `.cfg` files on game startup).
  - Make sure LibreHaptics Player is running and your haptic device is connected.
- **Port 3000 already in use:**
  - Run with a different port, for example `--gsi-port 3010`, and update the CS2 file with `--install-cfg --gsi-port 3010`.
- **Token mismatch (403 Forbidden):**
  - Re-run `--install-cfg` with the same `--token` (or `config.json`) you use when launching the bridge.
- **Verify installation quickly:**
  - Run `./LibreHaptics.Cs2Gsi --self-test` (or `.\LibreHaptics.Cs2Gsi.exe --self-test`). All 4 self-tests should report `[PASS]`.

## Building from Source

Requires **.NET 8 SDK**:

```bash
dotnet test tests/LibreHaptics.Cs2Gsi.Tests/LibreHaptics.Cs2Gsi.Tests.csproj -c Release
dotnet run --project src/LibreHaptics.Cs2Gsi/LibreHaptics.Cs2Gsi.csproj -c Release -- --self-test
```

## License and Safety Disclaimer

Dual-licensed under [MIT](LICENSE-MIT) or [Apache-2.0](LICENSE-APACHE).

Counter-Strike 2 and Steam are trademarks of Valve Corporation. This project is an independent community integration and is not affiliated with or endorsed by Valve Corporation.

**Hardware and EMS Safety:** Always start with low intensity in LibreHaptics Player, especially on EMS-capable hardware. Follow your haptic device manufacturer's safety guidelines. You can disable EMS pulses in this bridge at any time by setting `"preferEms": false` in `config.json`.
