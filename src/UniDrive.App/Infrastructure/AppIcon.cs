using System.Drawing;
using System.Drawing.Drawing2D;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace UniDrive.App.Infrastructure;

/// <summary>Draws the cloud glyph at runtime, so no image files are needed.</summary>
internal static class AppIcon
{
    public static Icon Create(int size)
    {
        using var bitmap = new Bitmap(size, size);
        using (var g = Graphics.FromImage(bitmap))
        {
            g.SmoothingMode = SmoothingMode.AntiAlias;
            g.ScaleTransform(size / 32f, size / 32f);

            using var background = new SolidBrush(System.Drawing.Color.FromArgb(0x4F, 0x8E, 0xF7));
            g.FillEllipse(background, 0, 0, 31, 31);

            using var cloud = new SolidBrush(System.Drawing.Color.White);
            g.FillEllipse(cloud, 5, 13, 11, 11);
            g.FillEllipse(cloud, 10, 7, 14, 14);
            g.FillEllipse(cloud, 18, 13, 10, 11);
            g.FillRectangle(cloud, 10.5f, 16, 12.5f, 8);
        }

        var handle = bitmap.GetHicon();
        try
        {
            using var temporary = Icon.FromHandle(handle);
            return (Icon)temporary.Clone();
        }
        finally
        {
            NativeMethods.DestroyIcon(handle);
        }
    }

    public static ImageSource CreateImageSource()
    {
        using var icon = Create(64);
        var source = Imaging.CreateBitmapSourceFromHIcon(icon.Handle, Int32Rect.Empty, BitmapSizeOptions.FromEmptyOptions());
        source.Freeze();
        return source;
    }
}
