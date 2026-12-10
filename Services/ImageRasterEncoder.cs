using System;
using System.IO;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace FicheroStudio.Services;

public enum ImageDitherMode
{
    Threshold,
    Ordered4x4,
    FloydSteinberg
}

public sealed record ImageRasterOptions
{
    public int PrintWidth { get; init; } = 384;
    public int MaxHeight { get; init; } = 4096;
    public byte Threshold { get; init; } = 160;
    public double Contrast { get; init; } = 1.0;
    public double Brightness { get; init; } = 0.0; // -1.0 .. +1.0
    public bool Invert { get; init; }
    public ImageDitherMode DitherMode { get; init; } = ImageDitherMode.FloydSteinberg;
    public bool UseStoredZlib { get; init; }
}

public static class ImageRasterEncoder
{
    public static int PrinterWidthDots => 384;

    public static byte[] CreatePrinterFrame(
        BitmapSource source,
        ImageRasterOptions? options = null)
    {
        ArgumentNullException.ThrowIfNull(source);
        options ??= new ImageRasterOptions();

        if (options.PrintWidth != PrinterWidthDots)
            throw new ArgumentOutOfRangeException(nameof(options),
                "The Crafts & Co 4777 raster width is fixed at 384 dots.");
        if (options.MaxHeight < 1 || options.MaxHeight > 16384)
            throw new ArgumentOutOfRangeException(nameof(options.MaxHeight));

        BitmapSource normalized = new FormatConvertedBitmap(
            source, PixelFormats.Bgra32, null, 0);

        double scale = options.PrintWidth / (double)normalized.PixelWidth;
        int height = Math.Max(1, (int)Math.Round(normalized.PixelHeight * scale));
        if (height > options.MaxHeight)
        {
            scale = options.MaxHeight / (double)normalized.PixelHeight;
            height = options.MaxHeight;
        }

        var visual = new DrawingVisual();
        using (DrawingContext dc = visual.RenderOpen())
        {
            dc.DrawRectangle(Brushes.White, null,
                new Rect(0, 0, options.PrintWidth, height));
            dc.DrawImage(normalized,
                new Rect(0, 0, options.PrintWidth, height));
        }

        var rendered = new RenderTargetBitmap(
            options.PrintWidth, height, 96, 96, PixelFormats.Pbgra32);
        rendered.Render(visual);

        return EncodeRendered(rendered, options);
    }

    private static byte[] EncodeRendered(
        BitmapSource bitmap,
        ImageRasterOptions options)
    {
        int width = bitmap.PixelWidth;
        int height = bitmap.PixelHeight;
        int sourceStride = width * 4;
        byte[] bgra = new byte[sourceStride * height];
        bitmap.CopyPixels(bgra, sourceStride, 0);

        double[] gray = new double[width * height];
        for (int i = 0; i < gray.Length; i++)
        {
            int p = i * 4;
            double b = bgra[p];
            double g = bgra[p + 1];
            double r = bgra[p + 2];
            double luminance = (0.114 * b) + (0.587 * g) + (0.299 * r);
            luminance = ((luminance / 255.0 - 0.5) * options.Contrast + 0.5
                         + options.Brightness) * 255.0;
            luminance = Math.Clamp(luminance, 0, 255);
            if (options.Invert) luminance = 255 - luminance;
            gray[i] = luminance;
        }

        bool[] black = options.DitherMode switch
        {
            ImageDitherMode.Ordered4x4 => Ordered(gray, width, height, options.Threshold),
            ImageDitherMode.FloydSteinberg => FloydSteinberg(gray, width, height, options.Threshold),
            _ => Threshold(gray, options.Threshold)
        };

        int widthBytes = width / 8;
        byte[] raster = new byte[widthBytes * height];
        for (int y = 0; y < height; y++)
        for (int x = 0; x < width; x++)
        {
            if (!black[y * width + x]) continue;
            raster[y * widthBytes + (x >> 3)] |= (byte)(0x80 >> (x & 7));
        }

        byte[] zlib = options.UseStoredZlib
            ? CraftsCoRasterEncoder.CompressStoredZlibForImage(raster)
            : DeflateFixedWindowCompressor.CompressZlib(raster);

        return BuildFrame(zlib, widthBytes, height);
    }

    public static BitmapSource CreateMonochromePreview(
        BitmapSource source,
        ImageRasterOptions? options = null)
    {
        ArgumentNullException.ThrowIfNull(source);
        options ??= new ImageRasterOptions();
        BitmapSource normalized = new FormatConvertedBitmap(source, PixelFormats.Bgra32, null, 0);
        int width = PrinterWidthDots;
        double scale = width / (double)normalized.PixelWidth;
        int height = Math.Max(1, (int)Math.Round(normalized.PixelHeight * scale));
        height = Math.Min(height, options.MaxHeight);
        var visual = new DrawingVisual();
        using (DrawingContext dc = visual.RenderOpen())
        {
            dc.DrawRectangle(Brushes.White, null, new Rect(0, 0, width, height));
            dc.DrawImage(normalized, new Rect(0, 0, width, height));
        }
        var rendered = new RenderTargetBitmap(width, height, 96, 96, PixelFormats.Pbgra32);
        rendered.Render(visual);
        byte[] bgra = new byte[width * height * 4];
        rendered.CopyPixels(bgra, width * 4, 0);
        double[] gray = new double[width * height];
        for (int i = 0; i < gray.Length; i++)
        {
            int p = i * 4;
            double value = (0.114 * bgra[p]) + (0.587 * bgra[p + 1]) + (0.299 * bgra[p + 2]);
            value = Math.Clamp(((value / 255.0 - 0.5) * options.Contrast + 0.5 + options.Brightness) * 255.0, 0, 255);
            if (options.Invert) value = 255 - value;
            gray[i] = value;
        }
        bool[] black = options.DitherMode switch
        {
            ImageDitherMode.Ordered4x4 => Ordered(gray, width, height, options.Threshold),
            ImageDitherMode.FloydSteinberg => FloydSteinberg(gray, width, height, options.Threshold),
            _ => Threshold(gray, options.Threshold)
        };
        byte[] preview = new byte[width * height * 4];
        for (int i = 0; i < black.Length; i++)
        {
            byte shade = black[i] ? (byte)0 : (byte)255;
            int p = i * 4;
            preview[p] = shade; preview[p + 1] = shade; preview[p + 2] = shade; preview[p + 3] = 255;
        }
        return BitmapSource.Create(width, height, 96, 96, PixelFormats.Bgra32, null, preview, width * 4);
    }

    private static bool[] Threshold(double[] gray, byte threshold)
    {
        var result = new bool[gray.Length];
        for (int i = 0; i < gray.Length; i++)
            result[i] = gray[i] < threshold;
        return result;
    }

    private static bool[] Ordered(double[] gray, int width, int height, byte threshold)
    {
        int[,] matrix =
        {
            { 0, 8, 2, 10 }, { 12, 4, 14, 6 },
            { 3, 11, 1, 9 }, { 15, 7, 13, 5 }
        };
        var result = new bool[gray.Length];
        for (int y = 0; y < height; y++)
        for (int x = 0; x < width; x++)
        {
            double local = threshold + ((matrix[y & 3, x & 3] - 7.5) * 8.0);
            result[y * width + x] = gray[y * width + x] < local;
        }
        return result;
    }

    private static bool[] FloydSteinberg(double[] gray, int width, int height, byte threshold)
    {
        var work = (double[])gray.Clone();
        var result = new bool[work.Length];
        for (int y = 0; y < height; y++)
        for (int x = 0; x < width; x++)
        {
            int i = y * width + x;
            double oldValue = work[i];
            double newValue = oldValue < threshold ? 0 : 255;
            result[i] = newValue == 0;
            double error = oldValue - newValue;

            if (x + 1 < width) work[i + 1] += error * (7.0 / 16.0);
            if (y + 1 < height)
            {
                if (x > 0) work[i + width - 1] += error * (3.0 / 16.0);
                work[i + width] += error * (5.0 / 16.0);
                if (x + 1 < width) work[i + width + 1] += error * (1.0 / 16.0);
            }
        }
        return result;
    }

    private static byte[] BuildFrame(byte[] compressed, int widthBytes, int height)
    {
        byte[] frame = new byte[10 + compressed.Length];
        frame[0] = 0x1F;
        frame[1] = 0x10;
        frame[2] = (byte)(widthBytes >> 8);
        frame[3] = (byte)widthBytes;
        frame[4] = (byte)(height >> 8);
        frame[5] = (byte)height;
        uint length = (uint)compressed.Length;
        frame[6] = (byte)(length >> 24);
        frame[7] = (byte)(length >> 16);
        frame[8] = (byte)(length >> 8);
        frame[9] = (byte)length;
        Buffer.BlockCopy(compressed, 0, frame, 10, compressed.Length);
        return frame;
    }
}
