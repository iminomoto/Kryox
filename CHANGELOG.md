# Changelog

All notable changes to Kryox are documented here. Earlier releases were tagged
`v0.2.4`, `v0.2.6`, and `v0.2.7`.

## [1.0.0] — 2026-12-17

Major release: native dashboard rendering, the updated 1-bit dashboard design,
steady 10 fps panel cadence, a much smaller footprint, and repository cleanup.

### Added

- **Native GDI+ dashboard renderer** (`DashboardRenderer.cs`). Replaces the
  offscreen WebView2/HTML/PNG capture pipeline with one reusable 24 bpp bitmap
  and a cached 153,600-byte RGB565 frame. Rendering runs on the existing stream
  thread at a phase-locked average of 4 fps; watchdog re-sends at 10 fps reuse
  the cached pixels with no drawing or conversion.
- **Updated 1-bit dashboard design**, ported from the new HTML reference into
  the native renderer:
  - CPU/GPU rings with a 2×2 dithered track (r=52, 10 px stroke), solid arc,
    contrast-halo comet, and a session **peak tick** marker.
  - Eased value tweens (1 s), arc/comet transitions (1.1 s), and wide-value
    layout for 100+ temperatures.
  - Alert geometry: 1 px border normally, 3 px double border at warning, and a
    3 px solid border with inverted card at critical.
  - Thresholds: CPU 75/85 °C, GPU 78/86 °C, RAM 75/88 %.
  - RAM card with 44 px percentage readout, used/total memory, and a dual-layer
    wave tank. The wave path is the exact quadratic SVG curve, step-quantized
    to match the CSS animation; wave speed increases with alert level.
  - **RAM slosh + crest chop**: a ≥5 percentage-point RAM jump triggers a
    directional 1.4 s damped rotation and vertical wave stretch.
  - Subtle 1 px OLED burn-in shift cycling through six offsets every 3 minutes.
  - Strict `#000`/`#fff` output pixels (hard threshold before RGB565 emission).
- `CHANGELOG.md` and `docs/PERFORMANCE.md` with release notes, measurements, and
  methodology.

### Fixed

- **Panel fallback-screen flicker.** LibreHardwareMonitor's 1 Hz `Sample()` call
  takes about 70 ms. Running it before the frame send stretched every sample's
  frame gap to ~170–190 ms; with USB jitter, occasional gaps crossed the panel
  firmware's watchdog window and its built-in fallback screen appeared. Sensor
  sampling now runs *after* the frame is on the wire, inside the 100 ms pacing
  slack. A 60 s timing probe measured:
  - send gaps: avg **99.9 ms**, p95 **110.5 ms**, max **111.7 ms**; zero gaps
    ≥ 200 ms (before: p95 171.2 ms, max 191.1 ms);
  - 601 sends (10.01 Hz), 240 renders (4.0 fps), render cost avg 0.7 ms,
    max 4.0 ms.
- Kryox has no fallback or default dashboard asset; the only screens it sends
  are the 10 s startup splash and the single native dashboard.
- Brightness menu commands are queued to the stream thread so they can never
  split a header/pixel frame pair.
- Starting/stopping zen mode, renderer creation/disposal, and sensor sampling
  are owned by the stream thread; cached values are seeded immediately when
  leaving zen to avoid a zero/default frame flash.
- Reconnect/no-device paths now idle for 1 s instead of spinning through
  SetupAPI; splash hold starts on the first successful panel connection.
- Fixed the fallback tray icon handle leak.
- Removed the unused/racy diagnostics and preview-only APIs left behind by the
  browser and test-harness eras.

### Changed

- Simplified the target framework from `net8.0-windows10.0.19041.0` to
  `net8.0-windows`; the app only needs WinForms and Win32, so Windows SDK/WinRT
  projections are no longer bundled.
- Native frame path sends cached RGB565 bytes directly. The static splash is
  rendered and converted once at startup; only the cached RGB565 buffers remain.
- Single-file publish output: **3,555,986 bytes (3.39 MiB)**, down from
  30,032,907 bytes (28.64 MiB) in v0.2.7 — **88.2% smaller**.
- Renderer-only local comparison: **−38.3%** average working set (68.77 →
  42.40 MiB), **−67.2%** average CPU on one core (1.083% → 0.355%), and
  **−63.8%** managed memory at completion.
- Removed WebView2 runtime/package dependency and the embedded HTML asset; the
  app now requires only the .NET 8 Desktop Runtime (x64).
- Version bumped to **1.0.0**; informational version is deterministic (no
  source-revision suffix).

### Removed

- `src/Kryox/Web/dashboard-1bit.html` and `src/Kryox/WebDashboard.cs` (WebView2
  renderer and embedded HTML).
- `src/KryoxTest/` test harness, diagnostics, preview generators, and temporary
  artifacts.
- Diagnostic-only production APIs and buffers: RGB24 frame conversion path,
  preview bitmap helpers, pipe-description/error properties, and unused
  sensor-presence flags.

### Install and upgrade

- Download `Kryox.exe` from the v1.0.0 release; quit the running tray app first
  if upgrading, then run the new exe. It self-installs to
  `%LOCALAPPDATA%\Kryox\app\Kryox.exe`, registers the ONLOGON elevated task, and
  starts the installed copy.
- Requirements: Windows 10 19041+ or Windows 11, x64; .NET 8 Desktop Runtime
  (x64); DeepCool LM360 panel. No WebView2 Runtime is required.
- Quit DeepCreative if running — only one app can hold the panel's WinUSB
  interface.
- LibreHardwareMonitor stays at the verified 0.9.4 release. If Windows Defender
  blocks its kernel driver files, allow them; otherwise CPU temperature can read
  `0°C`.

### Release artifact

- `Kryox.exe` — 3,555,986 bytes
- SHA-256: `7FEA2A8905D2C4DA3AFA08A99376308AC1460A73F4C19C643A76CEFA251715D9`
