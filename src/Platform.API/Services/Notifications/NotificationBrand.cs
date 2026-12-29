using System.Buffers.Binary;
using System.IO.Compression;
using Platform.Core.Entities;

namespace Platform.API.Services.Notifications;

internal sealed record NotificationBrand(string Name, string Color, string Footer, byte[] Logo, int Width, int Height)
{
    public static NotificationBrand From(NotificationSettings settings)
    {
        var name = settings.BrandName == "" ? "STYRIMP" : settings.BrandName;
        var color = settings.BrandColor == "" ? "#0f2033" : settings.BrandColor;
        if (settings.BrandLogo is not { } png)
            return new(name, color, settings.BrandFooter, NotificationHtml.Logo, 142, 32);

        var width = BinaryPrimitives.ReadInt32BigEndian(png.AsSpan(16));
        var height = BinaryPrimitives.ReadInt32BigEndian(png.AsSpan(20));
        var scale = Math.Min(1, Math.Min(180d / width, 40d / height));
        return new(name, color, settings.BrandFooter, png,
            Math.Max(1, (int)Math.Round(width * scale)), Math.Max(1, (int)Math.Round(height * scale)));
    }

    public string Foreground
    {
        get
        {
            double Linear(int start)
            {
                var value = Convert.ToInt32(Color.Substring(start, 2), 16) / 255d;
                return value <= 0.04045 ? value / 12.92 : Math.Pow((value + 0.055) / 1.055, 2.4);
            }
            var luminance = 0.2126 * Linear(1) + 0.7152 * Linear(3) + 0.0722 * Linear(5);
            return 1.05 / (luminance + 0.05) >= 4.5 ? "#ffffff" : "#000000";
        }
    }
}

internal static class NotificationLogo
{
    // Check bounded scanlines without allocating a bitmap. Adam7 interlacing stores seven
    // passes, each starting at a different pixel and stepping through the source image.
    private static readonly (int X, int Y, int Dx, int Dy)[] Adam7 =
        [(0, 0, 8, 8), (4, 0, 8, 8), (0, 4, 4, 8), (2, 0, 4, 4), (0, 2, 2, 4), (1, 0, 2, 2), (0, 1, 1, 2)];
    private static readonly (int X, int Y, int Dx, int Dy)[] SinglePass = [(0, 0, 1, 1)];

    public static bool IsValid(ReadOnlySpan<byte> png)
    {
        if (png.Length is < 57 or > 256 * 1024 || !png.StartsWith<byte>([137, 80, 78, 71, 13, 10, 26, 10])) return false;
        var width = BinaryPrimitives.ReadInt32BigEndian(png[16..]);
        var height = BinaryPrimitives.ReadInt32BigEndian(png[20..]);
        if (width is < 1 or > 1200 || height is < 1 or > 400) return false;

        var depth = png[24];
        int channels = png[25] switch
        {
            0 when depth is 1 or 2 or 4 or 8 or 16 => 1,
            2 when depth is 8 or 16 => 3,
            3 when depth is 1 or 2 or 4 or 8 => 1,
            4 when depth is 8 or 16 => 2,
            6 when depth is 8 or 16 => 4,
            _ => 0
        };
        if (channels == 0 || png[26] != 0 || png[27] != 0 || png[28] > 1) return false;

        using var data = new MemoryStream();
        var palette = false;
        var endOfData = false;
        for (var offset = 8; offset <= png.Length - 12;)
        {
            var length = BinaryPrimitives.ReadInt32BigEndian(png[offset..]);
            if (length < 0 || length > png.Length - offset - 12) return false;
            var type = png.Slice(offset + 4, 4);
            foreach (var b in type)
                if (!char.IsAsciiLetter((char)b)) return false;
            if ((type[2] & 32) != 0 || Crc(png.Slice(offset + 4, length + 4)) !=
                BinaryPrimitives.ReadUInt32BigEndian(png[(offset + 8 + length)..])) return false;
            if (offset == 8)
            {
                if (!type.SequenceEqual("IHDR"u8) || length != 13) return false;
            }
            else if (type.SequenceEqual("IDAT"u8))
            {
                if (endOfData || png[25] == 3 && !palette) return false;
                data.Write(png.Slice(offset + 8, length));
            }
            else if (type.SequenceEqual("IEND"u8))
            {
                if (length != 0 || offset + 12 != png.Length || data.Length == 0) return false;
                data.Position = 0;
                try
                {
                    using var pixels = new ZLibStream(data, CompressionMode.Decompress);
                    var row = new byte[1 + (width * channels * depth + 7) / 8];
                    foreach (var (x, y, dx, dy) in png[28] == 0 ? SinglePass : Adam7)
                    {
                        if (x >= width) continue;
                        var columns = (width - x + dx - 1) / dx;
                        var bytes = 1 + (columns * channels * depth + 7) / 8;
                        for (var line = y; line < height; line += dy)
                            if (pixels.ReadAtLeast(row.AsSpan(0, bytes), bytes, false) != bytes || row[0] > 4) return false;
                    }
                    return pixels.ReadByte() == -1;
                }
                catch (InvalidDataException) { return false; }
            }
            else if (type.SequenceEqual("PLTE"u8))
            {
                if (palette || data.Length != 0 || png[25] is 0 or 4 || length is 0 or > 768 || length % 3 != 0) return false;
                palette = true;
            }
            else
            {
                if ((type[0] & 32) == 0 || type.SequenceEqual("acTL"u8)) return false;
                endOfData |= data.Length > 0;
            }
            offset += 12 + length;
        }
        return false;
    }

    private static uint Crc(ReadOnlySpan<byte> bytes)
    {
        uint crc = uint.MaxValue;
        foreach (var value in bytes)
        {
            crc ^= value;
            for (var i = 0; i < 8; i++) crc = (crc >> 1) ^ ((crc & 1) == 0 ? 0u : 0xedb88320u);
        }
        return ~crc;
    }
}
