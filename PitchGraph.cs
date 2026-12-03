using System;
using System.Globalization;
using System.Windows;
using System.Windows.Media;
using VoiceChanger.Audio;

namespace VoiceChanger;

/// <summary>
/// Pitch-contour plot with masculine / androgynous / feminine reference bands.
/// Shows the original voice (grey) and the processed voice (pink) on a
/// logarithmic frequency axis, so a semitone is the same height everywhere.
/// </summary>
public sealed class PitchGraph : FrameworkElement
{
    private const double MinHz = 60.0;
    private const double MaxHz = 420.0;
    private const double LeftPad = 40.0;
    private const double RightPad = 86.0;

    private static readonly Brush Background = Freeze(new SolidColorBrush(Color.FromRgb(0x13, 0x13, 0x1C)));
    private static readonly Brush MascBand = Freeze(new SolidColorBrush(Color.FromArgb(0x26, 0x4F, 0x8F, 0xFF)));
    private static readonly Brush AndroBand = Freeze(new SolidColorBrush(Color.FromArgb(0x26, 0xA8, 0x7C, 0xFF)));
    private static readonly Brush FemBand = Freeze(new SolidColorBrush(Color.FromArgb(0x26, 0xFF, 0x6E, 0xB4)));
    private static readonly Brush MascText = Freeze(new SolidColorBrush(Color.FromRgb(0x7F, 0xA8, 0xFF)));
    private static readonly Brush AndroText = Freeze(new SolidColorBrush(Color.FromRgb(0xB9, 0x9C, 0xFF)));
    private static readonly Brush FemText = Freeze(new SolidColorBrush(Color.FromRgb(0xFF, 0x8F, 0xC6)));
    private static readonly Brush AxisText = Freeze(new SolidColorBrush(Color.FromRgb(0x7A, 0x7A, 0x92)));
    private static readonly Pen GridPen = Freeze(new Pen(new SolidColorBrush(Color.FromArgb(0x30, 0xFF, 0xFF, 0xFF)), 1));
    private static readonly Pen InputPen = Freeze(new Pen(new SolidColorBrush(Color.FromRgb(0x9B, 0x9B, 0xB1)), 1.6)
        { LineJoin = PenLineJoin.Round, StartLineCap = PenLineCap.Round, EndLineCap = PenLineCap.Round });
    private static readonly Pen OutputPen = Freeze(new Pen(new SolidColorBrush(Color.FromRgb(0xFF, 0x7E, 0xC0)), 2.2)
        { LineJoin = PenLineJoin.Round, StartLineCap = PenLineCap.Round, EndLineCap = PenLineCap.Round });
    private static readonly Pen PlayheadPen = Freeze(new Pen(new SolidColorBrush(Color.FromArgb(0xC0, 0xFF, 0xFF, 0xFF)), 1.2));

    private float[]? _input;
    private float[]? _output;
    private double _playhead = -1;
    private string _placeholder = "Record, open a file or turn on Monitor to see your pitch here.";

    /// <summary>Replaces the plotted contours (one F0 value per frame, 0 = unvoiced).</summary>
    public void SetData(float[]? input, float[]? output, double playhead = -1)
    {
        _input = input;
        _output = output;
        _playhead = playhead;
        InvalidateVisual();
    }

    public string Placeholder
    {
        get => _placeholder;
        set { _placeholder = value; InvalidateVisual(); }
    }

    protected override void OnRender(DrawingContext dc)
    {
        double w = ActualWidth, h = ActualHeight;
        if (w < LeftPad + RightPad + 20 || h < 30) return;

        dc.DrawRoundedRectangle(Background, null, new Rect(0, 0, w, h), 10, 10);

        double plotW = w - LeftPad - RightPad;
        double top = 8, bottom = h - 8;
        double Y(double hz) =>
            bottom - (Math.Log(Math.Clamp(hz, MinHz, MaxHz) / MinHz) / Math.Log(MaxHz / MinHz)) * (bottom - top);

        double yAndro = Y(PitchStats.AndrogynousFromHz);
        double yFem = Y(PitchStats.FeminineFromHz);
        dc.DrawRectangle(FemBand, null, new Rect(LeftPad, top, plotW, yFem - top));
        dc.DrawRectangle(AndroBand, null, new Rect(LeftPad, yFem, plotW, yAndro - yFem));
        dc.DrawRectangle(MascBand, null, new Rect(LeftPad, yAndro, plotW, bottom - yAndro));

        double dip = VisualTreeHelper.GetDpi(this).PixelsPerDip;
        var face = new Typeface("Segoe UI");
        FormattedText Text(string s, Brush b, double size = 10.5, FontWeight? weight = null) =>
            new FormattedText(s, CultureInfo.CurrentUICulture, FlowDirection.LeftToRight,
                new Typeface(face.FontFamily, FontStyles.Normal, weight ?? FontWeights.Normal, FontStretches.Normal),
                size, b, dip);

        foreach (double g in new[] { 80.0, 100.0, 150.0, 200.0, 250.0, 300.0, 400.0 })
        {
            double y = Y(g);
            dc.DrawLine(GridPen, new Point(LeftPad, y), new Point(LeftPad + plotW, y));
            var t = Text(g.ToString("0"), AxisText, 10);
            dc.DrawText(t, new Point(LeftPad - 6 - t.Width, y - t.Height / 2));
        }

        void Label(string s, Brush b, double y0, double y1)
        {
            var t = Text(s, b, 10.5, FontWeights.SemiBold);
            double y = (y0 + y1) / 2 - t.Height / 2;
            dc.DrawText(t, new Point(LeftPad + plotW + 10, y));
        }
        Label("feminine", FemText, top, yFem);
        Label("androgynous", AndroText, yFem, yAndro);
        Label("masculine", MascText, yAndro, bottom);

        bool hasIn = HasVoiced(_input), hasOut = HasVoiced(_output);
        if (!hasIn && !hasOut)
        {
            var t = Text(_placeholder, AxisText, 12);
            dc.DrawText(t, new Point(LeftPad + (plotW - t.Width) / 2, (top + bottom - t.Height) / 2));
            return;
        }

        int frames = Math.Max(_input?.Length ?? 0, _output?.Length ?? 0);
        dc.PushClip(new RectangleGeometry(new Rect(LeftPad, top, plotW, bottom - top)));
        if (hasIn) DrawContour(dc, _input!, frames, InputPen, plotW, Y);
        if (hasOut) DrawContour(dc, _output!, frames, OutputPen, plotW, Y);
        if (_playhead >= 0)
        {
            double x = LeftPad + Math.Clamp(_playhead, 0, 1) * plotW;
            dc.DrawLine(PlayheadPen, new Point(x, top), new Point(x, bottom));
        }
        dc.Pop();
    }

    private static void DrawContour(DrawingContext dc, float[] f0, int frames, Pen pen,
                                    double plotW, Func<double, double> y)
    {
        if (frames < 2) return;
        double dx = plotW / (frames - 1);
        int offset = frames - f0.Length; // right-align shorter series
        var geo = new StreamGeometry();
        using (var ctx = geo.Open())
        {
            bool open = false;
            for (int i = 0; i < f0.Length; i++)
            {
                float v = f0[i];
                if (v <= 0f) { open = false; continue; }
                var p = new Point(LeftPad + (i + offset) * dx, y(v));
                if (!open)
                {
                    ctx.BeginFigure(p, false, false);
                    // A lone voiced frame still deserves a visible dot.
                    ctx.LineTo(new Point(p.X + 0.5, p.Y), true, false);
                    open = true;
                }
                else ctx.LineTo(p, true, true);
            }
        }
        geo.Freeze();
        dc.DrawGeometry(null, pen, geo);
    }

    private static bool HasVoiced(float[]? f0)
    {
        if (f0 == null) return false;
        foreach (float v in f0) if (v > 0f) return true;
        return false;
    }

    private static T Freeze<T>(T f) where T : Freezable
    {
        f.Freeze();
        return f;
    }
}
