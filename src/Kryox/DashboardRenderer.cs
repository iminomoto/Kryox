using System;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Drawing.Text;
using System.Globalization;

namespace Kryox;

/// <summary>
/// Native, single-threaded renderer for the updated 320×240 1-bit dashboard.
///
/// This replaces the browser/PNG pipeline with one reusable GDI+ bitmap and a
/// panel-ready RGB565 buffer. Rendering happens only on the stream thread at
/// 4 fps; the panel can re-send the cached frame at its required 10 fps without
/// redrawing text, decoding PNGs, allocating an RGB24 image, or converting pixels.
///
/// Design parity with the hand-authored 1-bit HTML dashboard:
///   * CPU/GPU rings: dithered 2×2 track, solid arc, session peak tick, comet,
///     1 s eased value tween, double-border warning, inverted critical.
///   * RAM card: 44 px percentage, used/total, dual-layer animated wave tank,
///     damped slosh + crest-chop on ≥5 percentage-point jumps, warning/critical
///     borders at 75/88 %.
///   * 1 px burn-in shift every 3 minutes; strict black/white output pixels.
/// </summary>
public sealed class DashboardRenderer : IDisposable
{
    public const int Width = Lm360Display.Width;
    public const int Height = Lm360Display.Height;

    private const int RenderPeriodMs = 250;

    private const int TankX = 164;
    private const int TankY = 158;
    private const int TankWidth = 136;
    private const int TankHeight = 64;
    private const int TankInnerX = TankX + 1;
    private const int TankInnerY = TankY + 1;
    private const int TankInnerWidth = TankWidth - 2;
    private const int TankInnerHeight = TankHeight - 2;

    private const int SloshBleed = 24;
    private const int WavePoints = (int)TankWidth + SloshBleed * 2 + 1;
    private const int WavePeriod = 76;
    private const int WaveHalf = 38;

    private const double CpuWarningAt = 75;
    private const double CpuCriticalAt = 85;
    private const double GpuWarningAt = 78;
    private const double GpuCriticalAt = 86;
    private const double RamWarningAt = 75;
    private const double RamCriticalAt = 88;
    private const double SloshThreshold = 5;
    private const double SloshSeconds = 1.4;
    private const double OledShiftSeconds = 180;

    // Subtle OLED burn-in pixel shift: [[0,0],[1,0],[1,1],[0,1],[-1,1],[-1,0]].
    private static readonly int[] ShiftX = [0, 1, 1, 0, -1, -1];
    private static readonly int[] ShiftY = [0, 0, 1, 1, 1, 0];

    private readonly Bitmap _bitmap = new(Width, Height, PixelFormat.Format24bppRgb);
    private readonly Graphics _g;
    private readonly byte[] _rgb565 = new byte[Width * Height * 2];

    private readonly SolidBrush _brush = new(Color.White);
    private readonly Pen _pen = new(Color.White, 1);
    private readonly HatchBrush _trackBrush = new(HatchStyle.Percent50, Color.White, Color.Black);
    private readonly HatchBrush _trackInvertedBrush = new(HatchStyle.Percent50, Color.Black, Color.White);
    private readonly Pen _trackPen;
    private readonly Pen _trackInvertedPen;

    private readonly Font _labelFont = new("Segoe UI", 12f, FontStyle.Bold, GraphicsUnit.Pixel);
    private readonly Font _valueFont = new("Segoe UI", 38f, FontStyle.Bold, GraphicsUnit.Pixel);
    private readonly Font _wideValueFont = new("Segoe UI", 31f, FontStyle.Bold, GraphicsUnit.Pixel);
    private readonly Font _unitFont = new("Segoe UI", 13f, FontStyle.Bold, GraphicsUnit.Pixel);
    private readonly Font _wideUnitFont = new("Segoe UI", 11f, FontStyle.Bold, GraphicsUnit.Pixel);
    private readonly Font _ramValueFont = new("Segoe UI", 44f, FontStyle.Bold, GraphicsUnit.Pixel);
    private readonly Font _ramUnitFont = new("Segoe UI", 20f, FontStyle.Bold, GraphicsUnit.Pixel);
    private readonly Font _usedFont = new("Segoe UI", 13f, FontStyle.Bold, GraphicsUnit.Pixel);
    private readonly StringFormat _textFormat = new(StringFormat.GenericTypographic)
    {
        Alignment = StringAlignment.Near,
        LineAlignment = StringAlignment.Near,
        Trimming = StringTrimming.None,
        FormatFlags = StringFormatFlags.NoClip,
    };
    private readonly SizeF _unitSize;
    private readonly SizeF _wideUnitSize;

    private readonly GraphicsPath _cpuCard = Rounded(new RectangleF(8, 8, 148, 132), 16);
    private readonly GraphicsPath _cpuCardInner = Rounded(new RectangleF(10, 10, 144, 128), 14);
    private readonly GraphicsPath _gpuCard = Rounded(new RectangleF(164, 8, 148, 132), 16);
    private readonly GraphicsPath _gpuCardInner = Rounded(new RectangleF(166, 10, 144, 128), 14);
    private readonly GraphicsPath _ramCard = Rounded(new RectangleF(8, 148, 304, 84), 16);
    private readonly GraphicsPath _ramCardInner = Rounded(new RectangleF(10, 150, 300, 80), 14);
    private readonly GraphicsPath _tank = Rounded(new RectangleF(TankX, TankY, TankWidth, TankHeight), 12);
    private readonly GraphicsPath _tankInner = Rounded(
        new RectangleF(TankInnerX, TankInnerY, TankInnerWidth, TankInnerHeight), 11);

    private readonly PointF[] _frontWave = new PointF[WavePoints + 2];
    private readonly PointF[] _backWave = new PointF[WavePoints];

    private Tween _cpuText;
    private Tween _gpuText;
    private Tween _ramText;
    private Tween _ramUsed;
    private Tween _cpuArc;
    private Tween _gpuArc;
    private Tween _ramFill;

    private double _cpuTarget;
    private double _gpuTarget;
    private double _ramTarget;
    private double _cpuPeak = double.NegativeInfinity;
    private double _gpuPeak = double.NegativeInfinity;
    private double? _lastRamPct;
    private double _ramTotal = 16;

    private long _sloshStart;
    private int _sloshDirection;

    private TrackedLabel? _cpuLabel;
    private TrackedLabel? _gpuLabel;
    private TrackedLabel? _ramLabel;
    private int _cpuRounded = int.MinValue;
    private int _gpuRounded = int.MinValue;
    private int _ramRounded = int.MinValue;
    private string _cpuValue = "0";
    private string _gpuValue = "0";
    private string _ramValue = "0";
    private int _usedTenths = -1;
    private int _totalTenths = -1;
    private string _usedText = "";
    private long _nextRender;
    private bool _rendered;
    private bool _disposed;

    public DashboardRenderer()
    {
        _g = Graphics.FromImage(_bitmap);
        _g.CompositingQuality = CompositingQuality.HighSpeed;
        _g.InterpolationMode = InterpolationMode.NearestNeighbor;
        _g.PixelOffsetMode = PixelOffsetMode.Half;
        _g.SmoothingMode = SmoothingMode.AntiAlias;
        _g.TextRenderingHint = TextRenderingHint.AntiAlias;

        _trackPen = new Pen(_trackBrush, 10) { Alignment = PenAlignment.Center };
        _trackInvertedPen = new Pen(_trackInvertedBrush, 10) { Alignment = PenAlignment.Center };
        _unitSize = Measure("°C", _unitFont);
        _wideUnitSize = Measure("°C", _wideUnitFont);
    }

    /// <summary>Sets new sensor targets. Existing values ease toward them unless immediate is true.</summary>
    public void Push(double cpu, double gpu, double ramPct, double ramUsedGB, double ramTotalGB, bool immediate = false)
    {
        cpu = Finite(cpu);
        gpu = Finite(gpu);
        double ram = Math.Clamp(Finite(ramPct), 0, 100);
        double total = Finite(ramTotalGB);
        if (total <= 0) total = 16;
        double used = Math.Clamp(Finite(ramUsedGB), 0, total);

        _cpuTarget = cpu;
        _gpuTarget = gpu;
        _ramTarget = ram;
        _ramTotal = total;

        long now = Stopwatch.GetTimestamp();
        if (immediate)
        {
            _cpuText.Set(cpu);
            _gpuText.Set(gpu);
            _ramText.Set(ram);
            _ramUsed.Set(used);
            _cpuArc.Set(cpu);
            _gpuArc.Set(gpu);
            _ramFill.Set(ram);
            _lastRamPct = ram;
            _sloshDirection = 0;
        }
        else
        {
            _cpuText.Push(cpu, now, 1.0, false);
            _gpuText.Push(gpu, now, 1.0, false);
            _ramText.Push(ram, now, 1.0, false);
            _ramUsed.Push(used, now, 1.0, false);
            _cpuArc.Push(cpu, now, 1.1, true);
            _gpuArc.Push(gpu, now, 1.1, true);
            _ramFill.Push(ram, now, 1.4, true);

            if (_lastRamPct is { } last && Math.Abs(ram - last) >= SloshThreshold)
            {
                _sloshDirection = ram > last ? 1 : -1;
                _sloshStart = now;
            }
            _lastRamPct = ram;
        }

        if (cpu > _cpuPeak) _cpuPeak = cpu;
        if (gpu > _gpuPeak) _gpuPeak = gpu;
    }

    /// <summary>
    /// Renders at most four times per second and always returns the cached frame.
    /// Call this on the same thread as <see cref="Push"/>; no synchronization,
    /// timer, message pump, or additional worker thread is required.
    /// </summary>
    public byte[] Render()
    {
        ObjectDisposedException.ThrowIf(_disposed, this);

        long now = Stopwatch.GetTimestamp();
        long period = Stopwatch.Frequency * RenderPeriodMs / 1000;
        if (_rendered && now < _nextRender) return _rgb565;

        // Phase-lock to the 250 ms grid instead of resetting a timeout after
        // each render. A 100 ms caller alternates 200/300 ms render gaps,
        // averaging 4 fps rather than drifting down to 3.3 fps.
        if (_nextRender == 0) _nextRender = now;
        do { _nextRender += period; } while (_nextRender <= now);

        Draw(now);
        ConvertToRgb565();

        _rendered = true;
        return _rgb565;
    }

    private void Draw(long now)
    {
        _g.ResetClip();
        _g.ResetTransform();
        _g.SmoothingMode = SmoothingMode.AntiAlias;
        _g.Clear(Color.Black);

        double seconds = now / (double)Stopwatch.Frequency;

        // Subtle burn-in shift, cycling through six 1 px offsets every 3 minutes.
        int shift = (int)(seconds / OledShiftSeconds) % ShiftX.Length;
        if (ShiftX[shift] != 0 || ShiftY[shift] != 0)
            _g.TranslateTransform(ShiftX[shift], ShiftY[shift]);

        DrawRing(_cpuCard, _cpuCardInner, 82, 74, "CPU",
            _cpuTarget, _cpuText.Value(now), _cpuArc.Value(now), _cpuPeak,
            CpuWarningAt, CpuCriticalAt, ref _cpuRounded, ref _cpuValue);
        DrawRing(_gpuCard, _gpuCardInner, 238, 74, "GPU",
            _gpuTarget, _gpuText.Value(now), _gpuArc.Value(now), _gpuPeak,
            GpuWarningAt, GpuCriticalAt, ref _gpuRounded, ref _gpuValue);
        DrawRam(_ramTarget, _ramText.Value(now), _ramUsed.Value(now), _ramFill.Value(now), now);

        _g.ResetTransform();
    }

    private void DrawRing(GraphicsPath card, GraphicsPath inner, float cx, float cy,
        string label, double target, double textValue, double arcValue, double peakValue,
        double warningAt, double criticalAt, ref int roundedCache, ref string valueText)
    {
        var level = LevelFor(target, warningAt, criticalAt);
        bool inverted = level == AlertLevel.Critical;
        Color paper = inverted ? Color.White : Color.Black;
        Color ink = inverted ? Color.Black : Color.White;
        FillCard(card, inner, level, paper, ink);

        float percent = (float)Math.Clamp((arcValue - 20) / 80, 0, 1);
        var track = inverted ? _trackInvertedPen : _trackPen;

        // 2×2 checkerboard track; antialiasing is reserved for the arc, peak
        // tick, comet, rounded cards, and type before the final threshold.
        _g.SmoothingMode = SmoothingMode.None;
        _g.DrawEllipse(track, cx - 52, cy - 52, 104, 104);
        _g.SmoothingMode = SmoothingMode.AntiAlias;

        _pen.Color = ink;
        _pen.Width = 10;
        _pen.Alignment = PenAlignment.Center;
        _pen.StartCap = LineCap.Flat;
        _pen.EndCap = LineCap.Flat;
        if (percent > 0)
            _g.DrawArc(_pen, cx - 52, cy - 52, 104, 104, -90, percent * 360);

        if (!double.IsNegativeInfinity(peakValue))
        {
            double peakPct = Math.Clamp((peakValue - 20) / 80, 0, 1);
            double peakAngle = (-90 + peakPct * 360) * Math.PI / 180;
            float pc = (float)Math.Cos(peakAngle);
            float ps = (float)Math.Sin(peakAngle);
            _pen.Width = 2;
            _g.DrawLine(_pen, cx + pc * 58, cy + ps * 58, cx + pc * 46, cy + ps * 46);
        }

        double angle = (-90 + percent * 360) * Math.PI / 180;
        float dotX = cx + (float)(Math.Cos(angle) * 52);
        float dotY = cy + (float)(Math.Sin(angle) * 52);
        _brush.Color = paper;
        _g.FillEllipse(_brush, dotX - 6.5f, dotY - 6.5f, 13, 13);
        _brush.Color = ink;
        _g.FillEllipse(_brush, dotX - 4.5f, dotY - 4.5f, 9, 9);

        _brush.Color = ink;
        DrawCenteredLabel(label, cx, 46f);

        string value = FormatValue(textValue, ref roundedCache, ref valueText);
        bool wide = target >= 100;
        var valueFont = wide ? _wideValueFont : _valueFont;
        var unitFont = wide ? _wideUnitFont : _unitFont;
        float valueY = wide ? 61f : 56f;
        SizeF valueSize = Measure(value, valueFont);
        SizeF unitSize = wide ? _wideUnitSize : _unitSize;
        float totalWidth = valueSize.Width + 1 + unitSize.Width;
        float x = cx - totalWidth / 2;
        _g.DrawString(value, valueFont, _brush, x, valueY, _textFormat);
        _g.DrawString("°C", unitFont, _brush, x + valueSize.Width + 1,
            valueY + (wide ? 8 : 11), _textFormat);
    }

    private void DrawRam(double target, double textPercent, double used, double fillPercent, long now)
    {
        var level = LevelFor(target, RamWarningAt, RamCriticalAt);
        bool inverted = level == AlertLevel.Critical;
        Color paper = inverted ? Color.White : Color.Black;
        Color ink = inverted ? Color.Black : Color.White;
        FillCard(_ramCard, _ramCardInner, level, paper, ink);

        _brush.Color = ink;
        DrawLeftLabel("RAM", 24, 153f);

        string pct = FormatValue(textPercent, ref _ramRounded, ref _ramValue);
        SizeF pctSize = Measure(pct, _ramValueFont);
        _g.DrawString(pct, _ramValueFont, _brush, 24, 163f, _textFormat);
        _g.DrawString("%", _ramUnitFont, _brush, 24 + pctSize.Width + 2, 185f, _textFormat);

        int usedTenths = (int)Math.Round(used * 10, 0, MidpointRounding.AwayFromZero);
        int totalTenths = (int)Math.Round(_ramTotal * 10, 0, MidpointRounding.AwayFromZero);
        if (usedTenths != _usedTenths || totalTenths != _totalTenths)
        {
            _usedTenths = usedTenths;
            _totalTenths = totalTenths;
            _usedText = string.Create(CultureInfo.InvariantCulture,
                $"{usedTenths / 10.0:0.0} / {totalTenths / 10.0:0.#} GB");
        }
        _g.DrawString(_usedText, _usedFont, _brush, 24, 212f, _textFormat);

        DrawTank(level, fillPercent, now, ink);
    }

    private void DrawTank(AlertLevel level, double fillPercent, long now, Color ink)
    {
        _g.SetClip(_tankInner);
        _g.SmoothingMode = SmoothingMode.None;
        _pen.Color = ink;
        _brush.Color = ink;

        double fill = Math.Clamp(fillPercent, 8, 92);
        int offset = (int)Math.Floor(TankInnerHeight * (100 - fill) / 100 + 0.5);
        float waterTop = TankInnerY + offset;

        // Slosh runs for 1.4 s: 14 rotation steps and 10 crest-chop steps.
        double rotation = 0;
        double chop = 1;
        if (_sloshDirection != 0)
        {
            double elapsed = (now - _sloshStart) / (double)Stopwatch.Frequency;
            if (elapsed >= 0 && elapsed < SloshSeconds)
            {
                double rp = Math.Floor(elapsed / SloshSeconds * 14) / 14;
                double cp = Math.Floor(elapsed / SloshSeconds * 10) / 10;
                rotation = SloshAngle(rp) * _sloshDirection;
                chop = SloshChop(cp);
            }
            else if (elapsed >= SloshSeconds)
            {
                _sloshDirection = 0;
            }
        }

        double frontDuration = level == AlertLevel.Critical ? 1.8
                             : level == AlertLevel.Warning ? 3.5 : 6.0;
        double backDuration = level == AlertLevel.Critical ? 2.8
                            : level == AlertLevel.Warning ? 5.5 : 9.0;
        double seconds = now / (double)Stopwatch.Frequency;
        int frontStep = (int)((long)Math.Floor(seconds * WavePeriod / frontDuration) % WavePeriod);
        int backStep = (int)((long)Math.Floor(seconds * WavePeriod / backDuration) % WavePeriod);
        int frontPhase = (frontStep * 4) % WavePeriod;
        int backPhase = (WavePeriod - (backStep * 4) % WavePeriod) % WavePeriod;

        double angleRad = rotation * Math.PI / 180;
        float cos = (float)Math.Cos(angleRad);
        float sin = (float)Math.Sin(angleRad);
        float pivotX = TankInnerX + TankInnerWidth / 2f;
        float pivotY = waterTop;
        float xStart = TankX - SloshBleed;

        for (int i = 0; i < WavePoints; i++)
        {
            float x = xStart + i;
            double frontLocal = WaveY(x + frontPhase);
            float frontY = waterTop + 2 + (float)chop * (float)(frontLocal - 14);
            _frontWave[i] = Rotate(x, frontY, pivotX, pivotY, cos, sin);

            double backLocal = WaveY(x + backPhase);
            float backY = waterTop - 5 + (float)chop * (float)(backLocal - 14);
            _backWave[i] = Rotate(x, backY, pivotX, pivotY, cos, sin);
        }

        _pen.Width = 2;
        _pen.Alignment = PenAlignment.Center;
        _pen.StartCap = LineCap.Flat;
        _pen.EndCap = LineCap.Flat;
        _pen.LineJoin = LineJoin.Miter;
        _g.DrawLines(_pen, _backWave);

        float bottomY = TankY + TankHeight + 40;
        _frontWave[WavePoints] = Rotate(xStart + WavePoints - 1, bottomY, pivotX, pivotY, cos, sin);
        _frontWave[WavePoints + 1] = Rotate(xStart, bottomY, pivotX, pivotY, cos, sin);
        _g.FillPolygon(_brush, _frontWave);

        _g.ResetClip();
        _g.SmoothingMode = SmoothingMode.AntiAlias;
        _pen.Color = ink;
        _pen.Width = 1;
        _pen.Alignment = PenAlignment.Inset;
        _pen.LineJoin = LineJoin.Round;
        _g.DrawPath(_pen, _tank);
    }

    private void FillCard(GraphicsPath card, GraphicsPath inner, AlertLevel level, Color paper, Color ink)
    {
        _g.SmoothingMode = SmoothingMode.AntiAlias;
        _brush.Color = paper;
        _g.FillPath(_brush, card);
        _pen.Color = ink;
        _pen.Alignment = PenAlignment.Inset;
        _pen.StartCap = LineCap.Flat;
        _pen.EndCap = LineCap.Flat;
        _pen.LineJoin = LineJoin.Round;

        if (level == AlertLevel.Warning)
        {
            _pen.Width = 1;
            _g.DrawPath(_pen, card);
            _g.DrawPath(_pen, inner);
        }
        else
        {
            _pen.Width = level == AlertLevel.Critical ? 3 : 1;
            _g.DrawPath(_pen, card);
        }
    }

    private void DrawCenteredLabel(string text, float cx, float y)
    {
        var layout = text == "CPU"
            ? _cpuLabel ??= CreateLabel(text)
            : _gpuLabel ??= CreateLabel(text);

        float x = cx - layout.Width / 2;
        for (int i = 0; i < layout.Glyphs.Length; i++)
        {
            _g.DrawString(layout.Glyphs[i], _labelFont, _brush, x, y, _textFormat);
            x += layout.Advances[i];
        }
    }

    private void DrawLeftLabel(string text, float x, float y)
    {
        var layout = _ramLabel ??= CreateLabel(text);
        for (int i = 0; i < layout.Glyphs.Length; i++)
        {
            _g.DrawString(layout.Glyphs[i], _labelFont, _brush, x, y, _textFormat);
            x += layout.Advances[i];
        }
    }

    private TrackedLabel CreateLabel(string text)
    {
        const float tracking = 1.2f; // .lbl { letter-spacing: .1em } at 12 px
        var glyphs = new string[text.Length];
        var advances = new float[text.Length];
        float width = 0;
        for (int i = 0; i < text.Length; i++)
        {
            glyphs[i] = text[i].ToString();
            advances[i] = Measure(glyphs[i], _labelFont).Width + tracking;
            width += advances[i];
        }
        return new TrackedLabel(glyphs, advances, width - tracking);
    }

    private SizeF Measure(string text, Font font)
        => _g.MeasureString(text, font, PointF.Empty, _textFormat);

    private void ConvertToRgb565()
    {
        var data = _bitmap.LockBits(new Rectangle(0, 0, Width, Height),
            ImageLockMode.ReadOnly, PixelFormat.Format24bppRgb);
        try
        {
            unsafe
            {
                for (int y = 0; y < Height; y++)
                {
                    byte* src = (byte*)data.Scan0 + y * data.Stride;
                    int dst = y * Width * 2;
                    for (int x = 0; x < Width; x++)
                    {
                        // All source colors are monochrome. A single threshold
                        // removes font/shape antialiasing and emits 0x0000/0xffff.
                        bool white = src[0] + src[1] + src[2] >= 3 * 128;
                        _rgb565[dst++] = white ? byte.MaxValue : (byte)0;
                        _rgb565[dst++] = white ? byte.MaxValue : (byte)0;
                        src += 3;
                    }
                }
            }
        }
        finally { _bitmap.UnlockBits(data); }
    }

    private static string FormatValue(double value, ref int cached, ref string text)
    {
        int rounded = (int)Math.Round(value, 0, MidpointRounding.AwayFromZero);
        if (rounded != cached)
        {
            cached = rounded;
            text = rounded.ToString("0", CultureInfo.InvariantCulture);
        }
        return text;
    }

    private static AlertLevel LevelFor(double value, double warningAt, double criticalAt)
        => value >= criticalAt ? AlertLevel.Critical
         : value >= warningAt ? AlertLevel.Warning
         : AlertLevel.Normal;

    private static double Finite(double value)
        => double.IsFinite(value) ? Math.Max(0, value) : 0;

    // Quadratic wave path from the HTML SVG, period 76 px, center y=7, crest 3,
    // trough 11. Sampling the base curve at x + phase yields the stepped drift.
    private static double WaveY(double x)
    {
        double u = x % WavePeriod;
        if (u < 0) u += WavePeriod;
        if (u < WaveHalf)
        {
            double t = u / WaveHalf;
            return 7.0 - 16.0 * t * (1.0 - t);
        }
        double v = (u - WaveHalf) / WaveHalf;
        return 7.0 + 16.0 * v * (1.0 - v);
    }

    private static double SloshAngle(double p)
    {
        if (p < 0.16) return Lerp(0, 4.5, p / 0.16);
        if (p < 0.38) return Lerp(4.5, -3.0, (p - 0.16) / 0.22);
        if (p < 0.60) return Lerp(-3.0, 1.8, (p - 0.38) / 0.22);
        if (p < 0.80) return Lerp(1.8, -0.8, (p - 0.60) / 0.20);
        return Lerp(-0.8, 0, (p - 0.80) / 0.20);
    }

    private static double SloshChop(double p)
    {
        if (p < 0.20) return Lerp(1, 1.55, p / 0.20);
        if (p < 0.48) return Lerp(1.55, 0.85, (p - 0.20) / 0.28);
        if (p < 0.72) return Lerp(0.85, 1.25, (p - 0.48) / 0.24);
        return Lerp(1.25, 1, (p - 0.72) / 0.28);
    }

    private static double Lerp(double a, double b, double t) => a + (b - a) * t;

    private static PointF Rotate(float x, float y, float cx, float cy, float cos, float sin)
    {
        float dx = x - cx;
        float dy = y - cy;
        return new PointF(cx + dx * cos - dy * sin, cy + dx * sin + dy * cos);
    }

    private static GraphicsPath Rounded(RectangleF rect, float radius)
    {
        var path = new GraphicsPath();
        float d = Math.Min(radius * 2, Math.Min(rect.Width, rect.Height));
        path.AddArc(rect.X, rect.Y, d, d, 180, 90);
        path.AddArc(rect.Right - d, rect.Y, d, d, 270, 90);
        path.AddArc(rect.Right - d, rect.Bottom - d, d, d, 0, 90);
        path.AddArc(rect.X, rect.Bottom - d, d, d, 90, 90);
        path.CloseFigure();
        return path;
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;

        _g.Dispose();
        _bitmap.Dispose();
        _brush.Dispose();
        _pen.Dispose();
        _trackPen.Dispose();
        _trackInvertedPen.Dispose();
        _trackBrush.Dispose();
        _trackInvertedBrush.Dispose();
        _labelFont.Dispose();
        _valueFont.Dispose();
        _wideValueFont.Dispose();
        _unitFont.Dispose();
        _wideUnitFont.Dispose();
        _ramValueFont.Dispose();
        _ramUnitFont.Dispose();
        _usedFont.Dispose();
        _textFormat.Dispose();
        _cpuCard.Dispose();
        _cpuCardInner.Dispose();
        _gpuCard.Dispose();
        _gpuCardInner.Dispose();
        _ramCard.Dispose();
        _ramCardInner.Dispose();
        _tank.Dispose();
        _tankInner.Dispose();
    }

    private sealed class TrackedLabel
    {
        public TrackedLabel(string[] glyphs, float[] advances, float width)
        {
            Glyphs = glyphs;
            Advances = advances;
            Width = width;
        }

        public string[] Glyphs { get; }
        public float[] Advances { get; }
        public float Width { get; }
    }

    private enum AlertLevel { Normal, Warning, Critical }

    private struct Tween
    {
        private double _from;
        private double _target;
        private long _started;
        private double _duration;

        public void Set(double target)
        {
            _from = target;
            _target = target;
            _started = 0;
            _duration = 0;
        }

        public void Push(double target, long now, double duration, bool cssEase)
        {
            _from = Value(now);
            _target = target;
            _started = now;
            _duration = duration;
            CssEase = cssEase;
        }

        private bool CssEase { get; set; }

        public readonly double Value(long now)
        {
            if (_started == 0 || _duration <= 0) return _target;
            double t = Math.Clamp((now - _started) / (Stopwatch.Frequency * _duration), 0, 1);
            double eased = CssEase ? CssBezier(t) : 1 - Math.Pow(1 - t, 3);
            return _from + (_target - _from) * eased;
        }

        // cubic-bezier(.22, 1, .36, 1): solve x(u)=t, then evaluate y(u).
        private static double CssBezier(double t)
        {
            double u = t;
            for (int i = 0; i < 4; i++)
            {
                double v = 1 - u;
                double x = 3 * v * v * u * 0.22 + 3 * v * u * u * 0.36 + u * u * u;
                double dx = 3 * v * v * 0.22 + 6 * v * u * (0.36 - 0.22) + 3 * u * u * (1 - 0.36);
                if (Math.Abs(dx) < 1e-6) break;
                u = Math.Clamp(u - (x - t) / dx, 0, 1);
            }
            double w = 1 - u;
            return 3 * w * w * u * 1.0 + 3 * w * u * u * 1.0 + u * u * u;
        }
    }
}
