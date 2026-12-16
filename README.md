# Kryox — dead-simple LM360 display monitor

A small tray app (C#/.NET 8) that replaces DeepCreative (420 MB installer, heavy
GUI) with just what a DeepCool **LM360** cooler display actually needs:

* CPU temperature  (LibreHardwareMonitor, ring-0 kernel driver included)
* GPU temperature  (NVIDIA/AMD/Intel — NVIDIA via NVAPI, no admin needed)
* RAM load         (Win32 `GlobalMemoryStatusEx`)
* 320×240 monitor page streamed live to the cooler screen at **~10 fps** over
  **WinUSB** bulk writes (no libusb — the in-box driver is enough)

No wallpaper engine, no overlay 3D engine, no browser runtime, no giant GUI
suite — the whole surface is one hand-authored **1-bit dashboard** (pure
black/white, dithered rings with session peak ticks, comet markers, alert
borders, and a dual-layer wave tank that sloshes on RAM jumps), drawn natively
at exactly 320×240. It renders at up to 4 fps into a cached RGB565 frame; the
panel's 10 fps watchdog stream reuses those bytes without redrawing or
converting pixels. A static 1-bit splash (bordered card, white K centered)
covers the first ten seconds and is also converted only once. The goal:
**distinctive visuals with the minimum practical CPU and RAM footprint**.

![The 1-bit dashboard, exactly as pushed to the panel](docs/dashboard.png)
*Panel-exact render (320×240, shown at ×3).*

## Install

**One file is all you need** — a single ~3.4 MB `Kryox.exe`, downloadable from
the [Releases](https://github.com/iminomoto/Kryox/releases) page.

### Requirements

* Windows 10 (build 19041 or later) or Windows 11, 64-bit
* [.NET 8 Desktop Runtime](https://dotnet.microsoft.com/en-us/download/dotnet/8.0) (x64) — the exe is framework-dependent
* the DeepCool LM360 panel (internal USB header)

Double-click it anywhere:

1. one UAC prompt (the sensor kernel driver needs admin),
2. it copies itself to `%LOCALAPPDATA%\Kryox\app\Kryox.exe`,
3. registers the `Kryox` scheduled task (ONLOGON, highest privileges), so it
   starts silently in the tray on every boot,
4. launches the installed copy and exits — from then on the app runs from
   `%LOCALAPPDATA%\Kryox\app`, never touching the folder you launched it from.

Running the desktop file again later is a no-op while the app is already
running, and an instant self-update when it is not.

**Quit DeepCreative first** if you use it: only one app can hold the display's
WinUSB interface, and DeepCreative streams your panels every ~300 ms on its own.

Tray icon options: zen mode (the firmware's own zen screen shows the live CPU
temp; while it is on, the native dashboard renderer is released — near-zero
CPU/RAM), brightness ± (one step per click — the firmware debounces), "Start with
Windows" (silent scheduled task), and Exit. While running, the panel is
continuously refreshed; leaving one final frame is not possible — the panel
blanks ~½ s after the stream stops (firmware watchdog).

To uninstall: tray → Exit, then `schtasks /Delete /TN Kryox /F` and delete the
`%LOCALAPPDATA%\Kryox` folder.

### Building from source

```powershell
dotnet build src\Kryox\Kryox.csproj -c Release
.\src\Kryox\bin\Release\net8.0-windows\Kryox.exe    # dev run — set KRYOX_NODEPLOY=1 to skip self-install

dotnet publish src\Kryox\Kryox.csproj -c Release -r win-x64 --self-contained false `
  -p:PublishSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=true `
  -p:DebugType=None -p:DebugSymbols=false
```

## How it talks to the display

The wire protocol was fully reverse-engineered from DeepCreative's native
`L122/index.node` module (Ghidra decompile via REA) and **live-verified on the
physical panel**:

* 13-byte command header (`AA 08 00 00 01 00 58 02 00 2C 01 BC 11`) as one bulk
  transfer, then the 320×240 frame as **RGB565 little-endian** (153,600 B) as a
  second bulk transfer, endpoint `0x01`, paced to a 100 ms period (~10 fps).
* General commands (`AA + len + payload + CRC16/XMODEM-LE`) for brightness/zen.

All details, CRC algorithm, decompiled function references and live-test
results: [`docs/PROTOCOL.md`](docs/PROTOCOL.md).

## Building blocks

| File | Purpose |
|---|---|
| `WinUsbDevice.cs` | Zero-dependency WinUSB client (VID `0x3633` / PID `0x0026`) |
| `Lm360Display.cs` | Wire protocol: header + RGB565 frames, brightness/zen |
| `Sensors.cs` | CPU/GPU temp via LibreHardwareMonitor + RAM load/used/total via Win32 |
| `SplashFrame.cs` | 1-bit splash rendered and converted to RGB565 once at startup |
| `DashboardRenderer.cs` | Native 1-bit dashboard: rings, peak ticks, alerts, type, wave tank, slosh at ≤4 fps |
| `TrayContext.cs` | Tray host: ~10 fps paced stream thread, 1 Hz sampling, zen/brightness panel controls |
| `Autostart.cs` | schtasks ONLOGON boot task, highest privileges (elevation-friendly) |
| `Program.cs` | Entry point + self-installer: copies to `%LOCALAPPDATA%\Kryox\app`, registers the boot task, starts the installed copy |

## Performance

The native renderer and simplified Windows target substantially reduced the
footprint: **38% lower renderer working set, 67% lower renderer CPU, and an 88%
smaller single-file executable** in the local before/after comparison. Sensor
sampling runs after each frame send inside the 100 ms watchdog slack, keeping
the measured 60 s frame gap at **111.7 ms max** (no gaps ≥ 200 ms). See
[`docs/PERFORMANCE.md`](docs/PERFORMANCE.md) for measurements and methodology,
and [`CHANGELOG.md`](CHANGELOG.md) for the full v1.0.0 release notes.

## Credits

* Display protocol reverse-engineering references the open-source
  [daedlock/deepcool-lm](https://github.com/daedlock/deepcool-lm) driver (MIT)
  and was completed via REA/Ghidra decompilation of DeepCreative's `index.node`.
* The 1-bit dashboard was hand-authored in this project and is rendered
  natively by `src\Kryox\DashboardRenderer.cs`.
* Sensor readings via [LibreHardwareMonitor](https://github.com/LibreHardwareMonitor/LibreHardwareMonitor) (MPL-2.0).

## License

[MIT](LICENSE).
