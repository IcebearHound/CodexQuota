using System;
using System.IO;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace Quota.Desktop;

internal enum QuotaToastIcon { CodexLow, ApiLow, ApiGranted, ApiExpiring, ResetCardExpiring, ResetCardExpired }

internal static class QuotaToastIcons
{
    private const string Credit = "M5,5 H19 Q21.5,5 21.5,7.5 V16.5 Q21.5,19 19,19 H5 Q2.5,19 2.5,16.5 V7.5 Q2.5,5 5,5 Z M2.5,9.5 H21.5";
    private const string Ticket = "M5,5 H19 Q21.5,5 21.5,7.5 V9 A3,3 0 0 0 21.5,15 V16.5 Q21.5,19 19,19 H5 Q2.5,19 2.5,16.5 V15 A3,3 0 0 0 2.5,9 V7.5 Q2.5,5 5,5 Z M8.5,8 V9 M8.5,11.5 V12.5 M8.5,15 V16";
    private static readonly (Color Fill, Color Ink) Amber = (Color.FromRgb(60, 44, 26), Color.FromRgb(255, 208, 139));
    private static readonly (Color Fill, Color Ink) Mint = (Color.FromRgb(20, 52, 42), Color.FromRgb(141, 239, 199));
    private static readonly (Color Fill, Color Ink) Rose = (Color.FromRgb(61, 33, 41), Color.FromRgb(255, 167, 178));

    internal static byte[] Render(QuotaToastIcon icon)
    {
        var (paths, colors) = icon switch
        {
            QuotaToastIcon.CodexLow => ("M5.1,18.8 A9,9 0 1 1 18.9,18.8 M7.5,10.5 L12,15 M10,18.8 H14", Amber),
            QuotaToastIcon.ApiLow => (Credit + " M6.5,14.5 H12.5", Amber),
            QuotaToastIcon.ApiGranted => (Credit + " M12,12 V16.5 M9.75,14.25 H14.25", Mint),
            QuotaToastIcon.ApiExpiring => ("M21,12 A9,9 0 1 1 3,12 A9,9 0 1 1 21,12 Z M12,7 V12 L15.25,14", Amber),
            QuotaToastIcon.ResetCardExpiring => (Ticket + " M18,12 A3.25,3.25 0 1 1 11.5,12 A3.25,3.25 0 1 1 18,12 Z M14.75,10.5 V12 L15.85,12.7", Amber),
            QuotaToastIcon.ResetCardExpired => (Ticket + " M12.5,9.75 L17,14.25 M17,9.75 L12.5,14.25", Rose),
            _ => throw new ArgumentOutOfRangeException(nameof(icon))
        };
        // Author at 48 DIPs and rasterize at 3x for crisp system thumbnails on high-DPI screens.
        const int size = 48, scale = 3;
        var ink = new SolidColorBrush(colors.Ink);
        var glyphPen = new Pen(ink, 1.65) { StartLineCap = PenLineCap.Round, EndLineCap = PenLineCap.Round, LineJoin = PenLineJoin.Round };
        var rim = new Pen(new SolidColorBrush(Color.FromArgb(62, colors.Ink.R, colors.Ink.G, colors.Ink.B)), 1);
        var visual = new DrawingVisual();
        using (var drawing = visual.RenderOpen())
        {
            drawing.DrawRoundedRectangle(new SolidColorBrush(colors.Fill), rim, new Rect(1, 1, size - 2, size - 2), 13, 13);
            drawing.PushTransform(new TranslateTransform(9, 9));
            drawing.PushTransform(new ScaleTransform(1.25, 1.25));
            drawing.DrawGeometry(null, glyphPen, Geometry.Parse(paths));
            drawing.Pop();
            drawing.Pop();
        }
        var image = new RenderTargetBitmap(size * scale, size * scale, 96 * scale, 96 * scale, PixelFormats.Pbgra32);
        image.Render(visual);
        var encoder = new PngBitmapEncoder();
        encoder.Frames.Add(BitmapFrame.Create(image));
        using var stream = new MemoryStream();
        encoder.Save(stream);
        return stream.ToArray();
    }
}
