using System;
using System.Diagnostics;
using System.Drawing;
using System.Runtime.InteropServices;
using System.Threading;
using System.Windows.Forms;

namespace Kryox;

/// <summary>
/// Tray application host: NotifyIcon + a background thread that pushes monitor
/// frames to the LM-Series display at ~10 fps (paced), with sensor sampling at
/// 1 Hz. The panel firmware drops rendering when frames stop arriving, so the
/// frame stream is continuous while running.
///
/// Rendering: one design only — a native 1-bit dashboard rendered at 4 fps into
/// a cached RGB565 frame. The static 1-bit splash (white K centered) holds for
/// 10 seconds on every launch. Both paths send panel-ready pixels directly, so
/// the 10 fps watchdog stream performs no drawing or pixel conversion. The 1 Hz
/// LibreHardwareMonitor sample runs after each frame send, inside the watchdog
/// slack, so its ~70 ms cost never delays the frame stream.
/// </summary>
public sealed class TrayContext : ApplicationContext
{
    private readonly NotifyIcon _tray;
    private readonly Lm360Display _display = new();
    private readonly Sensors _sensors = new();
    private DashboardRenderer? _dash;

    private readonly ToolStripMenuItem _btnZen;
    private readonly ToolStripMenuItem _btnAutostart;

    /// <summary>App version (from the assembly), shown in the menu header and tooltip.</summary>
    private static readonly string Version =
        System.Reflection.Assembly.GetEntryAssembly()?.GetName().Version is { } v
            ? $"v{v.Major}.{v.Minor}.{v.Build}" : "";

    /// <summary>Splash hold starts on the first successful panel connection.</summary>
    private static readonly long SplashHoldTicks = Stopwatch.Frequency * SplashFrame.HoldDurationMs / 1000;
    private long _streamStarted;
    private string? _status;
    private int _brightnessDirection;

    private volatile bool _zen;

    /// <summary>Zen state as last applied by the stream thread (stream-thread-only).</summary>
    private bool _zenApplied;

    private Thread? _loop;
    private volatile bool _running = true;

    public TrayContext()
    {
        _tray = new NotifyIcon
        {
            Icon = LoadAppIcon(),
            Text = "Kryox",
            Visible = true,
        };

        var menu = new ContextMenuStrip();

        var header = (ToolStripMenuItem)menu.Items.Add($"Kryox {Version}");
        header.Enabled = false;

        _btnZen = (ToolStripMenuItem)menu.Items.Add("Zen mode", image: null, (_, _) =>
        {
            // Only flip the flag here. The stream thread owns the display,
            // sensors and dashboard, and applies the transition on its own
            // thread within ~0.5 s, so menu clicks never race shared state.
            _zen = !_zen;
            UpdateZenUi();
        });

        menu.Items.Add("Brightness +", image: null, (_, _) => Interlocked.Exchange(ref _brightnessDirection, 1));
        menu.Items.Add("Brightness −", image: null, (_, _) => Interlocked.Exchange(ref _brightnessDirection, -1));

        _btnAutostart = (ToolStripMenuItem)menu.Items.Add("Start with Windows", image: null, (_, _) =>
        {
            bool enable = !Autostart.IsEnabled();
            Autostart.Set(enable);
            UpdateAutostartUi();
        });

        menu.Items.Add(new ToolStripSeparator());
        menu.Items.Add("Exit", null, (_, _) => ExitApp());

        _tray.ContextMenuStrip = menu;

        UpdateZenUi();
        UpdateAutostartUi();

        _loop = new Thread(StreamLoop)
        {
            IsBackground = true,
            Name = "Kryox stream",
        };
        _loop.Start();
    }

    // ------------------------------------------------------------ stream loop

    private void StreamLoop()
    {
        long lastSample = -1;

        while (_running)
        {
            try
            {
                if (!_display.IsConnected && !_display.TryConnect())
                {
                    SetTrayText("LM360 not found");
                    Thread.Sleep(1000);   // no device: idle instead of spinning through SetupAPI
                    continue;
                }

                long now = Stopwatch.GetTimestamp();
                if (_streamStarted == 0) _streamStarted = now;

                // All USB operations—including brightness—belong to this thread,
                // so a command can never split the header/pixel frame pair.
                int brightness = Interlocked.Exchange(ref _brightnessDirection, 0);
                if (brightness > 0) _display.BrightnessUp();
                else if (brightness < 0) _display.BrightnessDown();

                if (_zen != _zenApplied)
                {
                    _zenApplied = _zen;
                    if (_zen)
                    {
                        _sensors.Sample();
                        lastSample = now;
                        bool sent = SendZenTemperature();
                        try { _dash?.Dispose(); } catch { }
                        _dash = null;
                        if (!sent)
                        {
                            Thread.Sleep(1000);
                            continue;
                        }
                    }
                }

                if (_zen)
                {
                    SetTrayText("zen mode");
                    now = Stopwatch.GetTimestamp();
                    if (lastSample < 0 || now - lastSample >= Stopwatch.Frequency)
                    {
                        _sensors.Sample();
                        lastSample = now;
                        if (!SendZenTemperature())
                        {
                            Thread.Sleep(1000);
                            continue;
                        }
                    }

                    Thread.Sleep(500);
                    continue;
                }

                // Create lazily so a missing panel costs no renderer memory.
                // Seed cached values immediately to avoid a zero/default flash after Zen.
                if (_dash is null)
                {
                    _dash = new DashboardRenderer();
                    _dash.Push(_sensors.CpuTempC, _sensors.GpuTempC,
                               _sensors.RamLoadPct, _sensors.RamUsedGB, _sensors.RamTotalGB,
                               immediate: true);
                }

                var dash = _dash;
                SetTrayText("1-bit dashboard");
                now = Stopwatch.GetTimestamp();

                // Render at 4 fps on this thread; watchdog re-sends at 10 fps
                // reuse the same RGB565 bytes without any rendering work.
                bool inBeat = now - _streamStarted < SplashHoldTicks;
                byte[] frame = inBeat ? SplashFrame.Frame565 : dash.Render();
                if (!_display.SendRgb565FrameUnpaced(frame, out long frameStart))
                {
                    _display.Disconnect();
                    SetTrayText("display write failed");
                    Thread.Sleep(1000);
                    continue;
                }

                // Sensor sampling takes ~70 ms in LibreHardwareMonitor. Run it
                // AFTER the frame is on the wire, inside the 100 ms watchdog
                // slack, so it never adds to the gap between panel frames.
                now = Stopwatch.GetTimestamp();
                if (lastSample < 0 || now - lastSample >= Stopwatch.Frequency)
                {
                    _sensors.Sample();
                    lastSample = now;
                    dash.Push(_sensors.CpuTempC, _sensors.GpuTempC,
                              _sensors.RamLoadPct, _sensors.RamUsedGB, _sensors.RamTotalGB);
                }

                _display.WaitForNextFrame(frameStart);
            }
            catch
            {
                try { _display.Disconnect(); } catch { }
                Thread.Sleep(1000);   // reconnect without a failure-driven busy loop
            }
        }
    }

    private bool SendZenTemperature()
    {
        int temperature = Math.Max(0, (int)Math.Round(_sensors.CpuTempC, 0, MidpointRounding.AwayFromZero));
        if (_display.SendZenIdle(temperature)) return true;

        _display.Disconnect();
        SetTrayText("display write failed");
        return false;
    }

    private void SetTrayText(string text)
    {
        if (_status == text) return;
        try
        {
            _tray.Text = $"Kryox {Version} — {text}";
            _status = text;
        }
        catch { }
    }

    private void UpdateZenUi() => _btnZen.Checked = _zen;

    private void UpdateAutostartUi() => _btnAutostart.Checked = Autostart.IsEnabled();

    private void ExitApp()
    {
        _running = false;
        try { _loop?.Join(500); } catch { }
        _tray.Visible = false;
        _tray.Dispose();
        try { _display.Disconnect(); } catch { }
        try { _dash?.Dispose(); } catch { }
        _sensors.Dispose();
        Application.Exit();
    }

    /// <summary>The app's own icon (embedded via ApplicationIcon); 1-bit teal square if unavailable.</summary>
    private static Icon LoadAppIcon()
    {
        try
        {
            return Icon.ExtractAssociatedIcon(Application.ExecutablePath) ?? MakeFallbackIcon();
        }
        catch { return MakeFallbackIcon(); }
    }

    private static Icon MakeFallbackIcon()
    {
        // generated once: 16x16 teal square = practically zero memory
        using var bmp = new Bitmap(16, 16);
        using var g = Graphics.FromImage(bmp);
        g.Clear(Color.FromArgb(0, 150, 150));
        IntPtr handle = bmp.GetHicon();
        try
        {
            using var icon = Icon.FromHandle(handle);
            return (Icon)icon.Clone();
        }
        finally
        {
            DestroyIcon(handle);
        }
    }

    [DllImport("user32.dll")]
    private static extern bool DestroyIcon(IntPtr hIcon);
}
