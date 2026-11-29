using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Runtime.InteropServices;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using PixelFormat = System.Drawing.Imaging.PixelFormat;
using Color = System.Drawing.Color;

namespace FotoStapel;

internal static class BitmapTools
{
    public static Bitmap Load(string path, out ushort exifOrientation)
    {
        var bitmap = new Bitmap(path);
        exifOrientation = 1;
        if (bitmap.PropertyIdList.Contains(0x112))
        {
            byte[]? value = bitmap.GetPropertyItem(0x112)?.Value;
            if (value?.Length >= 2) exifOrientation = BitConverter.ToUInt16(value);
        }
        bitmap.RotateFlip(exifOrientation switch
        {
            2 => RotateFlipType.RotateNoneFlipX,
            3 => RotateFlipType.Rotate180FlipNone,
            4 => RotateFlipType.Rotate180FlipX,
            5 => RotateFlipType.Rotate90FlipX,
            6 => RotateFlipType.Rotate90FlipNone,
            7 => RotateFlipType.Rotate270FlipX,
            8 => RotateFlipType.Rotate270FlipNone,
            _ => RotateFlipType.RotateNoneFlipNone
        });
        return bitmap;
    }

    public static void Rotate(Bitmap bitmap, int degrees) => bitmap.RotateFlip((RotateFlipType)(degrees / 90));

    public static Bitmap Resize(Image image, Size size, Rectangle? source = null)
    {
        var bitmap = new Bitmap(size.Width, size.Height, PixelFormat.Format24bppRgb);
        if (image.HorizontalResolution > 0 && image.VerticalResolution > 0)
            bitmap.SetResolution(image.HorizontalResolution, image.VerticalResolution);
        using var graphics = Graphics.FromImage(bitmap);
        graphics.Clear(Color.White);
        graphics.InterpolationMode = InterpolationMode.HighQualityBicubic;
        var destination = new Rectangle(0, 0, size.Width, size.Height);
        graphics.DrawImage(image, destination, source ?? new Rectangle(0, 0, image.Width, image.Height), GraphicsUnit.Pixel);
        return bitmap;
    }

    public static BitmapSource Preview(string path, int maxSide, int degrees = 0, ImageCorrections? corrections = null)
    {
        using var original = Load(path, out _);
        Rotate(original, degrees);
        using var adjusted = corrections is { IsEmpty: false } ? Correct(original, corrections) : null;
        var image = adjusted ?? original;
        double factor = maxSide == 0 ? 1 : Math.Min(1.0, maxSide / (double)Math.Max(image.Width, image.Height));
        if (factor == 1) return Render(image);
        using var preview = Resize(image, new Size(Math.Max(1, (int)(image.Width * factor)), Math.Max(1, (int)(image.Height * factor))));
        return Render(preview);
    }

    public static Bitmap Correct(Bitmap original, ImageCorrections corrections)
    {
        using var straightened = corrections.Straighten != 0 ? Straighten(original, corrections.Straighten) : null;
        var image = straightened ?? original;
        var region = corrections.Crop is ImageRegion crop ? PixelRegion(image.Size, crop) : new Rectangle(Point.Empty, image.Size);
        return Resize(image, region.Size, region);
    }

    public static Bitmap Straighten(Bitmap image, double degrees)
    {
        var result = new Bitmap(image.Width, image.Height, PixelFormat.Format24bppRgb);
        result.SetResolution(image.HorizontalResolution, image.VerticalResolution);
        double radians = Math.Abs(degrees) * Math.PI / 180;
        float scale = (float)(Math.Cos(radians) + Math.Sin(radians) * Math.Max((double)image.Width / image.Height, (double)image.Height / image.Width));
        using var graphics = Graphics.FromImage(result);
        graphics.Clear(Color.White);
        graphics.InterpolationMode = InterpolationMode.HighQualityBicubic;
        graphics.TranslateTransform(image.Width / 2f, image.Height / 2f);
        graphics.RotateTransform((float)degrees);
        graphics.ScaleTransform(scale, scale);
        graphics.DrawImage(image, -image.Width / 2f, -image.Height / 2f, image.Width, image.Height);
        return result;
    }

    public static BitmapSource StampPreview(string path, StampRegion stamp)
    {
        using var original = Load(path, out _);
        Rotate(original, stamp.Angle);
        var crop = PixelRegion(original.Size, stamp.Region);
        double factor = Math.Min(1, 760d / Math.Max(crop.Width, crop.Height));
        using var image = Resize(original, new Size(Math.Max(1, (int)(crop.Width * factor)), Math.Max(1, (int)(crop.Height * factor))), crop);
        return Render(image);
    }

    private static Rectangle PixelRegion(Size bounds, ImageRegion region)
    {
        int left = Math.Clamp((int)Math.Round(region.X * bounds.Width), 0, bounds.Width - 1);
        int top = Math.Clamp((int)Math.Round(region.Y * bounds.Height), 0, bounds.Height - 1);
        int right = Math.Clamp((int)Math.Round((region.X + region.Width) * bounds.Width), left + 1, bounds.Width);
        int bottom = Math.Clamp((int)Math.Round((region.Y + region.Height) * bounds.Height), top + 1, bounds.Height);
        return Rectangle.FromLTRB(left, top, right, bottom);
    }

    public static BitmapSource Render(Bitmap bitmap)
    {
        var bgr = ReadBgr(bitmap);
        var image = BitmapSource.Create(bitmap.Width, bitmap.Height, 96, 96, PixelFormats.Bgr24, null, bgr, bitmap.Width * 3);
        image.Freeze();
        return image;
    }

    public static byte[] ReadBgr(Bitmap bitmap)
    {
        int rowLength = bitmap.Width * 3;
        var pixels = new byte[rowLength * bitmap.Height];
        var locking = bitmap.LockBits(new Rectangle(Point.Empty, bitmap.Size), ImageLockMode.ReadOnly, PixelFormat.Format24bppRgb);
        try
        {
            for (int y = 0; y < bitmap.Height; y++)
                Marshal.Copy(IntPtr.Add(locking.Scan0, y * locking.Stride), pixels, y * rowLength, rowLength);
        }
        finally { bitmap.UnlockBits(locking); }
        return pixels;
    }

    public static void SaveJpeg(Bitmap bitmap, string path)
    {
        using var rgb = Resize(bitmap, bitmap.Size);
        using var options = new EncoderParameters(1);
        options.Param[0] = new EncoderParameter(System.Drawing.Imaging.Encoder.Quality, 96L);
        rgb.Save(path, ImageCodecInfo.GetImageEncoders().Single(codec => codec.FormatID == ImageFormat.Jpeg.Guid), options);
    }
}
