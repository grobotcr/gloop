using System.Drawing.Drawing2D;
using System.Runtime.InteropServices;

namespace GLoop.App.UI;

public enum TrayLook { Idle, Active, Activity, Warning }

/// <summary>Dibuja el ícono de la bandeja (un conector MIDI de 5 pines) sin archivos externos.</summary>
internal static class IconFactory
{
    private static readonly Dictionary<TrayLook, Icon> Cache = new();

    public static Icon Get(TrayLook look)
    {
        if (Cache.TryGetValue(look, out var icon)) return icon;
        icon = Draw(look switch
        {
            TrayLook.Active => Color.FromArgb(46, 160, 67),
            TrayLook.Activity => Color.FromArgb(88, 214, 110),
            TrayLook.Warning => Color.FromArgb(230, 150, 20),
            _ => Color.FromArgb(120, 120, 120),
        });
        Cache[look] = icon;
        return icon;
    }

    private static Icon Draw(Color color)
    {
        const int size = 32;
        using var bmp = new Bitmap(size, size);
        using (var g = Graphics.FromImage(bmp))
        {
            g.SmoothingMode = SmoothingMode.AntiAlias;
            g.Clear(Color.Transparent);
            using var fill = new SolidBrush(color);
            g.FillEllipse(fill, 1, 1, size - 2, size - 2);

            using var hole = new SolidBrush(Color.White);
            // Cinco pines en semicírculo + muesca superior
            var center = new PointF(size / 2f, size / 2f + 1);
            const float r = 9f, pin = 4.5f;
            for (int i = 0; i < 5; i++)
            {
                double angle = Math.PI * (1 - i / 4.0); // 180° .. 0°
                float x = center.X + (float)(Math.Cos(angle) * r);
                float y = center.Y + (float)(Math.Sin(angle) * r * 0.9) - 2;
                if (i is 0 or 4) y -= 3;
                g.FillEllipse(hole, x - pin / 2, y - pin / 2 + 4, pin, pin);
            }
            g.FillRectangle(hole, size / 2f - 2.5f, 3, 5, 4);
        }

        IntPtr h = bmp.GetHicon();
        var icon = (Icon)Icon.FromHandle(h).Clone();
        DestroyIcon(h);
        return icon;
    }

    [DllImport("user32.dll")]
    private static extern bool DestroyIcon(IntPtr handle);
}
