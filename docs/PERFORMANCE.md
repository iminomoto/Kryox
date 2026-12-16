# Visuals and footprint

Kryox keeps the 1-bit design—8 px layout grid, rounded cards, dithered rings,
session peak ticks, comet markers, bold numeric hierarchy, dual-layer animated
RAM tank with slosh, double-border warnings, inverted critical alerts, and a
subtle 1 px burn-in shift—but implements it without a browser.

## Changes

- Replaced the WebView2 STA thread, message pump, CDP screenshots, PNG/base64
  decoding, and RGB24 capture buffers with one reusable native GDI+ bitmap.
- The renderer draws on the existing stream thread at a phase-locked average of
  **4 fps**. No additional render thread or timer exists. Constant glyph layouts
  and unit sizes are measured once; numeric/status strings change only when the
  displayed value changes.
- The 1 Hz sensor sample runs after each frame send, inside the 100 ms watchdog
  slack. This keeps streaming single-threaded while preventing the ~70 ms
  LibreHardwareMonitor update from delaying frames: the final 60 s timing probe
  measured avg 99.9 ms, p95 110.5 ms, max **111.7 ms**, with zero gaps ≥ 200 ms
  (before rescheduling: p95 171.2 ms, max 191.1 ms). The same probe produced
  240 renders in 60 s (4.0 fps) at 0.7 ms average render cost (4.0 ms max).
- Native rendering writes directly into a reusable **153,600-byte RGB565** frame.
  The 10 fps firmware-watchdog stream reuses that frame without redrawing or
  converting pixels. The splash is likewise converted once at startup; only the
  cached RGB565 buffers remain.
- Removed the WebView2 runtime/package and embedded HTML from the application.
- Changed the target from `net8.0-windows10.0.19041.0` to `net8.0-windows`.
  Kryox uses WinForms and Win32 only; the versioned target unnecessarily bundled
  Windows SDK/WinRT projections.
- Added a 1 s retry delay when no panel is present, avoiding a busy reconnect loop.
- Removed the temporary test harness and diagnostic-only APIs/buffers before the
  v1.0.0 release.

## Renderer comparison

Local comparison on Windows 11 (8 logical processors), .NET SDK 8.0.428 / runtime
8.0.34. Each probe ran for 20 s with the same changing sensor values. Process-tree
CPU and memory were sampled every 250 ms; the steady-state averages below use the
5–18 s window. CPU is normalized to one logical processor, so 100% means one full
core. Working set includes shared pages; private bytes are shown separately.

| Measurement | WebView2 baseline | Native renderer | Change |
|---|---:|---:|---:|
| Average working set | 68.77 MiB | **42.40 MiB** | **−38.3%** |
| Peak working set | 69.61 MiB | **43.51 MiB** | **−37.5%** |
| Average private memory | 18.87 MiB | **12.70 MiB** | **−32.7%** |
| Average CPU, one core | 1.083% | **0.355%** | **−67.2%** |
| Average CPU, whole machine | 0.135% | **0.044%** | **−67.4%** |
| Managed memory at completion | 2.60 MiB | **0.94 MiB** | **−63.8%** |

The final native probe produced **80 renders in 20 s**, confirming the intended
average 4 fps schedule. These are renderer-only comparisons intended to isolate
the dashboard stack; LibreHardwareMonitor, physical USB writes, and kernel-driver
activity are not included. Full-application usage depends on the host hardware
and sensor set. Results are indicative local measurements, not guarantees.

## Single-file size

The documented framework-dependent, single-file publish command produced:

| Build | Bytes | Size | Change |
|---|---:|---:|---:|
| Original v0.2.7 | 30,032,907 | 28.64 MiB | — |
| Native v1.0.0, simplified target | **3,555,986** | **3.39 MiB** | **−88.2%** |

Static .NET bundle inventory showed that the native build before target
simplification still contained a **24,877,600-byte `Microsoft.Windows.SDK.NET.dll`**
plus `WinRT.Runtime.dll`. The final 12-entry bundle contains neither projection.
The application still requires the .NET 8 Desktop Runtime; this is not a
self-contained or NativeAOT executable.

## Visual verification

During development the native renderer was checked at 320×240 in normal,
warning, critical, 100+ wide-value, and RAM-slosh states: frames are exactly
153,600 bytes, every pixel is pure black or white, and cached rendering reuses
the same frame buffer. The temporary harness and its artifacts were removed
before release. `docs/dashboard.png` is generated from the native renderer.
