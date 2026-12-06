using System.Drawing.Drawing2D;
using System.Runtime.InteropServices;

namespace PetrelRoute.Client;

/// <summary>
/// 托盘图标 —— 与 installer 用的 app.ico 同一套几何：
/// 琥珀圆角底 + 分流符号（主干分成两条支路，上支实心、下支淡出）。
/// </summary>
internal static class IconFactory
{
    [DllImport("user32.dll", CharSet = CharSet.Auto)]
    private static extern bool DestroyIcon(IntPtr handle);

    private static readonly Color AmberTop = Color.FromArgb(242, 173, 74);
    private static readonly Color AmberBottom = Color.FromArgb(196, 112, 24);
    private static readonly Color Glyph = Color.FromArgb(17, 21, 19);
    private static readonly Color GlyphFaint = Color.FromArgb(110, 17, 21, 19);

    private static Icon? _icon;

    public static Icon AppIcon => _icon ??= Create();

    private static Icon Create(int size = 32)
    {
        using var bmp = new Bitmap(size, size);
        using (var g = Graphics.FromImage(bmp))
        {
            g.SmoothingMode = SmoothingMode.AntiAlias;
            g.PixelOffsetMode = PixelOffsetMode.HighQuality;
            g.Clear(Color.Transparent);

            // 圆角底
            var rect = new Rectangle(0, 0, size, size);
            var radius = Math.Max(2f, size * 0.24f);
            using (var path = Rounded(rect, radius))
            using (var brush = new LinearGradientBrush(rect, AmberTop, AmberBottom, 60f))
            {
                g.FillPath(brush, path);
            }

            // 分流符号
            var penWidth = Math.Max(1.4f, size * 0.108f);
            var ax = size * 0.235f; var ay = size * 0.5f;
            var jx = size * 0.5f;   var jy = size * 0.5f;
            var ux = size * 0.775f; var uy = size * 0.285f;
            var dx = size * 0.775f; var dy = size * 0.715f;

            using var main = new Pen(Glyph, penWidth)
            {
                StartCap = LineCap.Round,
                EndCap = LineCap.Round
            };
            using var faint = new Pen(GlyphFaint, penWidth)
            {
                StartCap = LineCap.Round,
                EndCap = LineCap.Round
            };

            g.DrawLine(main, ax, ay, jx, jy);
            g.DrawLine(main, jx, jy, ux, uy);
            g.DrawLine(faint, jx, jy, dx, dy);
        }

        var handle = bmp.GetHicon();
        try
        {
            using var temp = Icon.FromHandle(handle);
            return (Icon)temp.Clone();
        }
        finally
        {
            DestroyIcon(handle);
        }
    }

    private static GraphicsPath Rounded(Rectangle rect, float radius)
    {
        var path = new GraphicsPath();
        var d = radius * 2;
        path.AddArc(rect.X, rect.Y, d, d, 180, 90);
        path.AddArc(rect.Right - d, rect.Y, d, d, 270, 90);
        path.AddArc(rect.Right - d, rect.Bottom - d, d, d, 0, 90);
        path.AddArc(rect.X, rect.Bottom - d, d, d, 90, 90);
        path.CloseFigure();
        return path;
    }
}
