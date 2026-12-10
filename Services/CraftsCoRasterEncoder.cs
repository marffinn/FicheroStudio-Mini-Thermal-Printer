
using System;
using System.Globalization;
using System.IO;
using System.IO.Compression;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace FicheroStudio.Services;

public static class CraftsCoRasterEncoder
{
    private const int PrintWidth = 384;
    private const int PrintHeight = 260;
    private const int WidthBytes = PrintWidth / 8;
    private const byte BlackThreshold = 160;

    public static byte[] CreateTestFrame(bool useStoredZlib = false)
    {
        var visual = new DrawingVisual();

        using (DrawingContext dc = visual.RenderOpen())
        {
            dc.DrawRectangle(
                Brushes.White,
                null,
                new Rect(0, 0, PrintWidth, PrintHeight));

            dc.DrawRectangle(
                Brushes.Black,
                null,
                new Rect(8, 8, PrintWidth - 16, PrintHeight - 16));

            dc.DrawRectangle(
                Brushes.White,
                null,
                new Rect(12, 12, PrintWidth - 24, PrintHeight - 24));

            DrawCenteredText(dc, "FICHERO", 48, 60);

            dc.DrawLine(
                new Pen(Brushes.Black, 3),
                new Point(35, 91),
                new Point(PrintWidth - 35, 91));

            DrawCenteredText(dc, "CRAFTS & CO", 25, 112);

            dc.DrawRectangle(
                Brushes.Black,
                null,
                new Rect(35, 151, PrintWidth - 70, 2));

            DrawCenteredText(dc, "BLE PRINTER TEST", 21, 164);
            DrawCenteredText(dc, "384 DOTS", 20, 197);

            dc.DrawRectangle(
                Brushes.Black,
                null,
                new Rect(35, 230, PrintWidth - 70, 3));
        }

        var bitmap = new RenderTargetBitmap(
            PrintWidth,
            PrintHeight,
            96,
            96,
            PixelFormats.Pbgra32);

        bitmap.Render(visual);

        return Encode(bitmap, useStoredZlib);
    }

    private static void DrawCenteredText(
        DrawingContext dc,
        string text,
        double fontSize,
        double top)
    {
        var formattedText = new FormattedText(
            text,
            CultureInfo.InvariantCulture,
            FlowDirection.LeftToRight,
            new Typeface(
                new FontFamily("Arial"),
                FontStyles.Normal,
                FontWeights.Bold,
                FontStretches.Normal),
            fontSize,
            Brushes.Black,
            1.0);

        double x = (PrintWidth - formattedText.Width) / 2.0;

        dc.DrawText(
            formattedText,
            new Point(x, top));
    }

    private static byte[] Encode(BitmapSource bitmap, bool useStoredZlib)
    {
        var source = new FormatConvertedBitmap(
            bitmap,
            PixelFormats.Pbgra32,
            null,
            0);

        int stride = PrintWidth * 4;
        byte[] pixels = new byte[stride * PrintHeight];

        source.CopyPixels(pixels, stride, 0);

        byte[] raster = new byte[WidthBytes * PrintHeight];

        for (int y = 0; y < PrintHeight; y++)
        {
            for (int x = 0; x < PrintWidth; x++)
            {
                int pixelIndex = (y * stride) + (x * 4);

                byte blue = pixels[pixelIndex];
                byte green = pixels[pixelIndex + 1];
                byte red = pixels[pixelIndex + 2];

                int luminance =
                    (red * 299 +
                     green * 587 +
                     blue * 114) / 1000;

                if (luminance < BlackThreshold)
                {
                    int rasterIndex =
                        (y * WidthBytes) + (x / 8);

                    int bit = 7 - (x % 8);

                    raster[rasterIndex] |=
                        (byte)(1 << bit);
                }
            }
        }

        byte[] compressed = useStoredZlib
            ? CompressZlibStored(raster)
            : DeflateFixedWindowCompressor.CompressZlib(raster);

        return BuildPrinterFrame(compressed);
    }

    internal static byte[] CompressStoredZlibForImage(byte[] raster)
    {
        ArgumentNullException.ThrowIfNull(raster);
        return CompressZlibStored(raster);
    }

    private static byte[] CompressZlibStored(byte[] data)
    {
        // Emit a standards-compliant ZLIB stream using DEFLATE stored blocks.
        // This deliberately avoids LZ77 back-references, so it is compatible
        // with the 1 KiB DEFLATE window advertised by the 0x28 0x15 header.
        // It is larger than a compressed stream, but removes ambiguity about
        // the encoder's window size while validating the printer protocol.
        using var output = new MemoryStream();

        output.WriteByte(0x28);
        output.WriteByte(0x15);

        const int MaxBlockLength = 65535;
        int offset = 0;

        do
        {
            int length = Math.Min(MaxBlockLength, data.Length - offset);
            bool isFinal = offset + length >= data.Length;

            // Stored DEFLATE block: BFINAL followed by BTYPE=00 and padding.
            output.WriteByte(isFinal ? (byte)0x01 : (byte)0x00);
            output.WriteByte((byte)length);
            output.WriteByte((byte)(length >> 8));

            ushort inverseLength = (ushort)~length;
            output.WriteByte((byte)inverseLength);
            output.WriteByte((byte)(inverseLength >> 8));

            if (length > 0)
                output.Write(data, offset, length);

            offset += length;
        }
        while (offset < data.Length);

        uint adler = CalculateAdler32(data);
        output.WriteByte((byte)(adler >> 24));
        output.WriteByte((byte)(adler >> 16));
        output.WriteByte((byte)(adler >> 8));
        output.WriteByte((byte)adler);

        return output.ToArray();
    }

    private static uint CalculateAdler32(byte[] data)
    {
        const uint ModAdler = 65521;

        uint a = 1;
        uint b = 0;

        foreach (byte value in data)
        {
            a = (a + value) % ModAdler;
            b = (b + a) % ModAdler;
        }

        return (b << 16) | a;
    }

    private static byte[] BuildPrinterFrame(byte[] compressed)
    {
        byte[] frame = new byte[10 + compressed.Length];

        // Command.
        frame[0] = 0x1F;
        frame[1] = 0x10;

        // Image width in bytes, big-endian.
        frame[2] = (byte)(WidthBytes >> 8);
        frame[3] = (byte)(WidthBytes & 0xFF);

        // Image height in rows, big-endian.
        frame[4] = (byte)(PrintHeight >> 8);
        frame[5] = (byte)(PrintHeight & 0xFF);

        // Compressed payload length, big-endian.
        frame[6] = (byte)(compressed.Length >> 24);
        frame[7] = (byte)(compressed.Length >> 16);
        frame[8] = (byte)(compressed.Length >> 8);
        frame[9] = (byte)(compressed.Length & 0xFF);

        Buffer.BlockCopy(
            compressed,
            0,
            frame,
            10,
            compressed.Length);

        return frame;
    }
}
