# OpenQCY Desktop (MeloBuds N70 & N65)

[![build](https://github.com/LeoMartlns/OpenQCY-Desktop-n65/actions/workflows/build.yml/badge.svg)](https://github.com/LeoMartlns/OpenQCY-Desktop-n65/actions/workflows/build.yml)
[![release](https://img.shields.io/github/v/release/LeoMartlns/OpenQCY-Desktop-n65?display_name=tag&sort=semver)](https://github.com/LeoMartlns/OpenQCY-Desktop-n65/releases/latest)
[![license](https://img.shields.io/github/license/LeoMartlns/OpenQCY-Desktop-n65)](LICENSE)

## Download

[![Download for Windows](https://img.shields.io/badge/Download-Windows_11_x64-25c98b?style=for-the-badge&logo=windows11&logoColor=white)](https://github.com/LeoMartlns/OpenQCY-Desktop-n65/releases/latest/download/OpenQCY-Desktop-Setup.exe)
[![Download for Linux (.deb)](https://img.shields.io/badge/Download-Linux_amd64_.deb-25c98b?style=for-the-badge&logo=ubuntu&logoColor=white)](https://github.com/LeoMartlns/OpenQCY-Desktop-n65/releases/latest)

- **Windows 11 (x64):** Download and run `OpenQCY-Desktop-Setup.exe` (self-contained, per-user, no .NET runtime or admin required) or grab the [Portable ZIP](https://github.com/LeoMartlns/OpenQCY-Desktop-n65/releases/latest/download/OpenQCY-Desktop-win-x64.zip).
- **Linux (Debian / Ubuntu / Mint / Pop!_OS amd64):** Download `openqcy-desktop_0.5.1_amd64.deb` from [Releases](https://github.com/LeoMartlns/OpenQCY-Desktop-n65/releases/latest) and install with:
  ```bash
  sudo apt install ./openqcy-desktop_0.5.1_amd64.deb
  ```
  A [Portable Linux tarball](https://github.com/LeoMartlns/OpenQCY-Desktop-n65/releases/latest/download/OpenQCY-Desktop-linux-x64.tar.gz) is also attached to every release.

[All releases](https://github.com/LeoMartlns/OpenQCY-Desktop-n65/releases)

> [!NOTE]
> Community builds are currently unsigned. Verify downloads using the release's `SHA256SUMS.txt` file. On Linux, make sure the `bluetooth` (BlueZ) service is active and your earbuds are nearby or paired.

OpenQCY Desktop is an open-source **Windows and Linux** controller for QCY earbuds, supporting the **QCY MeloBuds N70 (HT18)** and **QCY MeloBuds N65**.

Based on [GiorgioRafael/OpenQCY-Desktop](https://github.com/GiorgioRafael/OpenQCY-Desktop) and the N65 Jieli protocol research by [MatheusFerreiraS](https://github.com/MatheusFerreiraS/OpenQCY-Desktop-n65) ([PR #6](https://github.com/GiorgioRafael/OpenQCY-Desktop/pull/6)), with additional support for N65 vendor ID `32891` (`0x807B`), live Portuguese (Brazil) / English language switching, stability fixes for Game Mode / LDAC link restarts, faster N65 BLE discovery, live tray tooltip status, and built-in protocol diagnostics.

> [!IMPORTANT]
> This is an independent community project. It is not affiliated with, endorsed by, or supported by QCY or Dongguan Hele Electronics Co., Ltd. QCY and MeloBuds are trademarks of their respective owners.

[Leia em Português](README.pt-BR.md)

## Project status

OpenQCY Desktop now has a hardware-backed QCY MeloBuds N70 implementation. On August 3, 2026, the Windows app was validated against vendor ID `23877`, firmware `L 3.0.13 · R 3.0.13`:

- active BLE discovery through QCY manufacturer data (`0x521C`)
- connection to service `A001` and notification-based command responses
- real firmware and left/right/case battery readings
- automatic reconnect from the locally remembered control address, cached Windows GATT service, or the next N70 advertisement
- optional startup with Windows, running silently from the notification area until opened
- English desktop and notification-area interfaces
- state reads for ANC, game mode, sleep mode, LDAC, multipoint, wind detection, prompt volume, and auto power-off
- wear detection enabled and disabled from the desktop UI, followed by device readback
- a local profile that is reapplied when the N70 reconnects

![OpenQCY Desktop settings](docs/screenshots/main.png)

![OpenQCY Desktop notification-area panel](docs/screenshots/tray.png)

Implemented daily controls:

- Left, right, and case battery state
- ANC, transparency, normal mode, and the five real N70 ANC scenes (adaptive, indoor, commuting, noisy, and anti-wind)
- EQ presets and a custom multi-band curve
- Touch gesture mapping
- Wear detection with automatic reapply on reconnect
- LDAC, multipoint, game mode, sleep mode, and wind-noise handling
- Prompt volume and auto power-off

The N70 firmware tested here exposes touch mappings directly and supports the parametric EQ command, but does not expose the legacy `0000000B` preset characteristic. OpenQCY therefore enables custom ten-band curves and only enables direct preset switching when that characteristic is actually available. Not every write path has yet been exercised on every N70 firmware variant; unsupported capabilities stay disabled instead of sending guessed commands.

Firmware flashing, account features, telemetry, ads, and store pages are explicitly out of scope.

## Technology

- C# 14 and .NET 10 LTS
- **Windows:** WinUI 3 / Windows App SDK + Windows Bluetooth GATT APIs
- **Linux:** Avalonia UI 11 + BlueZ over D-Bus (`Tmds.DBus.Protocol`) + Freedesktop XDG Autostart / StatusNotifier tray
- Shared protocol (`OpenQCY.Protocol`) and device (`OpenQCY.Device`) core with MVVM (`CommunityToolkit.Mvvm`)
- Self-contained Windows 11 installer (`.exe`), Debian/Ubuntu package (`.deb`), and portable archives

The UI design language is called **OpenQCY Glass**: a native interpretation of the clarity, depth, large radii, and contextual expansion found in modern desktop interfaces. It uses original project assets and does not ship third-party proprietary fonts, icons, or artwork.

## Build

### Windows

Prerequisites: Windows 11, .NET 10 SDK, Inno Setup 6.7+ (only for installer).

```powershell
dotnet restore -r win-x64
dotnet build -c Debug -p:Platform=x64 -p:RuntimeIdentifier=win-x64
dotnet test tests/OpenQCY.Desktop.Tests.csproj -c Release
pwsh ./scripts/build-installer.ps1 -Version 0.5.0
```

### Linux (Debian / Ubuntu)

Prerequisites: .NET 10 SDK, `bluez`, `dpkg-deb`.

```bash
dotnet test tests/Linux/OpenQCY.Linux.Tests.csproj -c Release
dotnet publish Linux/OpenQCY.Linux.csproj -c Release -r linux-x64 --self-contained true -p:Version=0.5.0 -o artifacts/publish-linux
./Linux/packaging/build-deb.sh --version 0.5.0 --publish-dir artifacts/publish-linux --output-dir artifacts/deb
```

On Linux you can also run read-only BlueZ CLI diagnostics directly:

```bash
openqcy-desktop --probe
openqcy-desktop --probe --game-mode on
```

> [!TIP]
> **Linux BLE stability tip (MediaTek / combo Wi-Fi+BT adapters):** The Linux kernel defaults to a very short **420 ms** BLE supervision timeout (versus 4–5 s on Windows/Android). If the BLE control channel drops with `Connection Timeout (0x08)` while streaming A2DP audio, OpenQCY automatically pauses background retries and reconnects on demand when you click any control — and you can eliminate the 420 ms timeout system-wide by adding the following to `/etc/bluetooth/main.conf`:
> ```ini
> [LE]
> ConnectionSupervisionTimeout=400
> ```
> Then restart Bluetooth: `sudo systemctl restart bluetooth`. Diagnostic logs (with MAC addresses redacted) are saved to `~/.config/openqcy-desktop/app.log`.

The GitHub Actions pipeline builds Windows and Linux distributions automatically. Pushing a semantic version tag such as `v0.5.0` publishes the `.deb`, Linux tarball, Windows installer, Windows portable ZIP, and combined `SHA256SUMS.txt` to GitHub Releases. See the [release guide](docs/releasing.md), [Architecture](docs/architecture.md), [Protocol research](docs/protocol-research.md), and the [performance baseline](docs/performance.md).

## Safety

OpenQCY Desktop never guesses or brute-forces commands against connected earbuds. A command must have public interoperability evidence or a redacted capture from user-owned hardware, deterministic tests, and a readback/acknowledgement path before it is enabled. See the exact N70 evidence in [Protocol research](docs/protocol-research.md).

## License

[MIT](LICENSE)
