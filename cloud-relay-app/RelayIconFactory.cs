using System.Drawing;
using System.Drawing.Drawing2D;
using System.Runtime.InteropServices;

namespace AISessionCloudRelay;

/// <summary>
/// 方案 B · 极简哨铃（云中继版：纯白底 + 炭墨哨铃 + 钴蓝圆点 + 右下角在线状态点）
/// </summary>
public static class RelayIconFactory
{
    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool DestroyIcon(IntPtr hIcon);

    public static Bitmap CreateBitmap(int size, bool active, bool drawBadge)
    {
        var bmp = new Bitmap(size, size, System.Drawing.Imaging.PixelFormat.Format32bppArgb);
        using var g = Graphics.FromImage(bmp);
        g.SmoothingMode = SmoothingMode.AntiAlias;
        g.PixelOffsetMode = PixelOffsetMode.HighQuality;
        g.Clear(Color.Transparent);

        float s = size / 120f;
        float pad = Math.Max(1f, 4f * s);
        using var bgPath = CreateRoundedRect(pad, pad, size - 2 * pad, size - 2 * pad, 26f * s);
        using var whiteBrush = new SolidBrush(Color.White);
        using var borderPen = new Pen(Color.FromArgb(255, 203, 213, 225), Math.Max(1f, 2.8f * s));
        g.FillPath(whiteBrush, bgPath);
        g.DrawPath(borderPen, bgPath);

        var bellColor = active ? Color.FromArgb(255, 24, 24, 27) : Color.FromArgb(255, 148, 163, 184);
        var dotColor = active ? Color.FromArgb(255, 37, 99, 235) : Color.FromArgb(255, 186, 196, 209);

        using var inkBrush = new SolidBrush(bellColor);
        using var bellPath = new GraphicsPath();
        bellPath.AddArc(35f * s, 27f * s, 50f * s, 50f * s, 180f, 180f);
        bellPath.AddLine(85f * s, 52f * s, 85f * s, 69f * s);
        bellPath.AddLine(85f * s, 69f * s, 92f * s, 78f * s);
        bellPath.AddLine(92f * s, 78f * s, 92f * s, 81.5f * s);
        bellPath.AddLine(92f * s, 81.5f * s, 28f * s, 81.5f * s);
        bellPath.AddLine(28f * s, 81.5f * s, 28f * s, 78f * s);
        bellPath.AddLine(28f * s, 78f * s, 35f * s, 69f * s);
        bellPath.CloseFigure();
        g.FillPath(inkBrush, bellPath);

        using var clapperPath = new GraphicsPath();
        clapperPath.AddArc(49f * s, 76f * s, 22f * s, 18f * s, 0f, 180f);
        clapperPath.CloseFigure();
        g.FillPath(inkBrush, clapperPath);

        float cx = 85f * s, cy = 35f * s;
        using var dotBrush = new SolidBrush(dotColor);
        g.FillEllipse(whiteBrush, cx - 15.5f * s, cy - 15.5f * s, 31f * s, 31f * s);
        g.FillEllipse(dotBrush, cx - 11.5f * s, cy - 11.5f * s, 23f * s, 23f * s);

        if (drawBadge)
        {
            float d = 30f * s;
            float bx = size - d - 2f * s, by = size - d - 2f * s;
            using var bBrush = new SolidBrush(active ? Color.FromArgb(255, 22, 163, 74) : Color.FromArgb(255, 156, 163, 175));
            g.FillEllipse(whiteBrush, bx - 4f * s, by - 4f * s, d + 8f * s, d + 8f * s);
            g.FillEllipse(bBrush, bx, by, d, d);
        }

        return bmp;
    }

    public static Icon CreateIcon(int size, bool active, bool drawBadge)
    {
        using var bmp = CreateBitmap(size, active, drawBadge);
        IntPtr hIcon = bmp.GetHicon();
        try
        {
            using var tmp = Icon.FromHandle(hIcon);
            return (Icon)tmp.Clone();
        }
        finally
        {
            DestroyIcon(hIcon);
        }
    }

    public static GraphicsPath CreateRoundedRect(float x, float y, float w, float h, float r)
    {
        var path = new GraphicsPath();
        float d = Math.Min(r * 2f, Math.Min(w, h));
        if (d <= 0.5f) { path.AddRectangle(new RectangleF(x, y, w, h)); return path; }
        path.AddArc(x, y, d, d, 180, 90);
        path.AddArc(x + w - d, y, d, d, 270, 90);
        path.AddArc(x + w - d, y + h - d, d, d, 0, 90);
        path.AddArc(x, y + h - d, d, d, 90, 90);
        path.CloseFigure();
        return path;
    }
}
