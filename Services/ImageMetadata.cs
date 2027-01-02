using System.Buffers.Binary;

namespace SafeLearnKids.Web.Services;

/// <summary>Removes metadata (EXIF with GPS position and device, XMP, comments, text chunks) from JPEG, PNG and WebP
/// files before they are stored (BUG-030). The pixels are not touched. A file this cannot read is refused (null).</summary>
public static class ImageMetadata
{
    public static byte[]? Strip(byte[] bytes)
    {
        try
        {
            if (bytes.AsSpan().StartsWith<byte>([0xFF, 0xD8, 0xFF])) return Jpeg(bytes);
            if (bytes.AsSpan().StartsWith<byte>([0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A])) return Png(bytes);
            if (bytes.Length > 12 && bytes.AsSpan().StartsWith("RIFF"u8) && bytes.AsSpan(8, 4).SequenceEqual("WEBP"u8)) return WebP(bytes);
            return null;
        }
        catch (Exception error) when (error is ArgumentOutOfRangeException or IndexOutOfRangeException or ArgumentException)
        {
            return null;
        }
    }

    private const int MaxSide = 12000;
    private const long MaxPixels = 60_000_000;

    /// <summary>False for an image that is cut short or broken, which would replace a good one with nothing (FIX-13).
    /// PNG pixel data is unpacked in full; JPEG and WebP are checked by structure (size, image data, proper end).</summary>
    public static bool Complete(byte[] bytes)
    {
        try
        {
            if (bytes.AsSpan().StartsWith<byte>([0xFF, 0xD8, 0xFF])) return JpegComplete(bytes);
            if (bytes.AsSpan().StartsWith<byte>([0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A])) return PngComplete(bytes);
            return bytes.Length > 12 && bytes.AsSpan().StartsWith("RIFF"u8) && bytes.AsSpan(8, 4).SequenceEqual("WEBP"u8) && WebPComplete(bytes);
        }
        catch (Exception error) when (error is ArgumentException or IndexOutOfRangeException or InvalidDataException or OverflowException)
        {
            return false;
        }
    }

    private static bool Fits(long width, long height) => width is > 0 and <= MaxSide && height is > 0 and <= MaxSide && width * height <= MaxPixels;

    private static bool JpegComplete(byte[] bytes)
    {
        var (at, sized) = (2, false);
        while (at + 4 <= bytes.Length)
        {
            if (bytes[at] != 0xFF) return false;
            var marker = bytes[at + 1];
            if (marker == 0xFF) { at++; continue; }
            if (marker is 0x01 or >= 0xD0 and <= 0xD7) { at += 2; continue; }
            var length = BinaryPrimitives.ReadUInt16BigEndian(bytes.AsSpan(at + 2, 2));
            if (length < 2) return false;
            // SOF0..SOF15 without DHT, JPG and DAC: height, then width.
            if (marker is >= 0xC0 and <= 0xCF and not (0xC4 or 0xC8 or 0xCC))
                sized = Fits(BinaryPrimitives.ReadUInt16BigEndian(bytes.AsSpan(at + 7, 2)), BinaryPrimitives.ReadUInt16BigEndian(bytes.AsSpan(at + 5, 2)));
            // The image data must be there and reach the end marker; phones may add data after it.
            if (marker == 0xDA) return sized && JpegEnd(bytes, at) > at + 2 + length + 2;
            at += 2 + length;
        }
        return false;
    }

    // Where the image that starts with the scan at "at" ends (just after its end marker), or -1. Inside a scan FF is
    // followed by 00 or a restart marker; anything else is the next segment (more tables or scans) or the end.
    private static int JpegEnd(byte[] bytes, int at)
    {
        while (at + 4 <= bytes.Length)
        {
            var scan = bytes[at + 1] == 0xDA;
            at += 2 + BinaryPrimitives.ReadUInt16BigEndian(bytes.AsSpan(at + 2, 2));
            if (scan) while (at + 1 < bytes.Length && !(bytes[at] == 0xFF && bytes[at + 1] is not (0x00 or >= 0xD0 and <= 0xD7 or 0xFF))) at++;
            if (at + 1 >= bytes.Length || bytes[at] != 0xFF) return -1;
            if (bytes[at + 1] == 0xD9) return at + 2;
        }
        return -1;
    }

    private static bool PngComplete(byte[] bytes)
    {
        if (!bytes.AsSpan(12, 4).SequenceEqual("IHDR"u8)) return false;
        long width = BinaryPrimitives.ReadUInt32BigEndian(bytes.AsSpan(16, 4)), height = BinaryPrimitives.ReadUInt32BigEndian(bytes.AsSpan(20, 4));
        var (depth, channels, interlaced) = (bytes[24], bytes[25] switch { 0 or 3 => 1, 2 => 3, 4 => 2, 6 => 4, _ => 0 }, bytes[28] != 0);
        if (!Fits(width, height) || channels == 0 || depth is not (1 or 2 or 4 or 8 or 16)) return false;
        long Size(long w, long h) => w == 0 || h == 0 ? 0 : h * (1 + (w * channels * depth + 7) / 8);
        // Adam7: seven smaller images, each with its own start and step.
        (int X, int Y, int StepX, int StepY)[] passes = [(0, 0, 8, 8), (4, 0, 8, 8), (0, 4, 4, 8), (2, 0, 4, 4), (0, 2, 2, 4), (1, 0, 2, 2), (0, 1, 1, 2)];
        var expected = interlaced
            ? passes.Sum(pass => Size((width - pass.X + pass.StepX - 1) / pass.StepX, (height - pass.Y + pass.StepY - 1) / pass.StepY))
            : Size(width, height);
        using var packed = new MemoryStream();
        var ended = false;
        for (var at = 8; !ended && at + 12 <= bytes.Length;)
        {
            var length = checked((int)BinaryPrimitives.ReadUInt32BigEndian(bytes.AsSpan(at, 4)));
            if (at + 12 + (long)length > bytes.Length) return false;
            var type = bytes.AsSpan(at + 4, 4);
            if (type.SequenceEqual("IDAT"u8)) packed.Write(bytes, at + 8, length);
            ended = type.SequenceEqual("IEND"u8);
            at += 12 + length;
        }
        if (!ended || packed.Length == 0) return false;
        packed.Position = 0;
        using var pixels = new System.IO.Compression.ZLibStream(packed, System.IO.Compression.CompressionMode.Decompress);
        var buffer = new byte[81920];
        long total = 0;
        for (int read; total < expected && (read = pixels.Read(buffer, 0, buffer.Length)) > 0;) total += read;
        return total >= expected;
    }

    private static bool WebPComplete(byte[] bytes)
    {
        if (BinaryPrimitives.ReadUInt32LittleEndian(bytes.AsSpan(4, 4)) + 8L > bytes.Length) return false;
        for (var at = 12; at + 8 <= bytes.Length;)
        {
            var size = checked((int)BinaryPrimitives.ReadUInt32LittleEndian(bytes.AsSpan(at + 4, 4)));
            if (at + 8 + (long)size > bytes.Length) return false;
            var type = System.Text.Encoding.ASCII.GetString(bytes, at, 4);
            // The size is read from the image data itself (QA-18): a frame tag and start code (VP8), a signature (VP8L), or a
            // canvas (VP8X) followed by the frames.
            var data = bytes.AsSpan(at + 8, size);
            if (type == "VP8 ")
                return size > 10 && (data[0] & 1) == 0 && data[3..6].SequenceEqual<byte>([0x9D, 0x01, 0x2A])
                    && ((data[0] | data[1] << 8 | data[2] << 16) >> 5) is > 0 and var part && part + 10 <= size
                    && Fits(BinaryPrimitives.ReadUInt16LittleEndian(data[6..]) & 0x3FFF, BinaryPrimitives.ReadUInt16LittleEndian(data[8..]) & 0x3FFF);
            if (type == "VP8L")
                return size > 5 && data[0] == 0x2F && BinaryPrimitives.ReadUInt32LittleEndian(data[1..]) is var bits && Fits((bits & 0x3FFF) + 1, (bits >> 14 & 0x3FFF) + 1);
            if (type == "VP8X" && (size < 10 || !Fits((data[4] | data[5] << 8 | data[6] << 16) + 1L, (data[7] | data[8] << 8 | data[9] << 16) + 1L))) return false;
            if (type == "ANMF") return size > 24 && data[16..19].SequenceEqual("VP8"u8) | data[16..20].SequenceEqual("ALPH"u8);
            at += 8 + size + (size & 1);
        }
        return false;
    }

    // Keeps JFIF (APP0), the colour profile (APP2) and Adobe (APP14, needed for CMYK); drops EXIF/XMP (APP1), the
    // other APP segments and comments.
    private static byte[]? Jpeg(byte[] bytes)
    {
        using var output = new MemoryStream(bytes.Length);
        output.Write(bytes, 0, 2);
        var at = 2;
        while (at + 4 <= bytes.Length)
        {
            if (bytes[at] != 0xFF) return null;
            var marker = bytes[at + 1];
            if (marker == 0xFF) { at++; continue; } // fill byte
            if (marker == 0xDA)
            {
                // Start of scan: the compressed image is kept as is, up to its end. What a phone or anyone else added
                // after it (a second picture, a video, other data) is not part of the picture (QA-18).
                var end = JpegEnd(bytes, at);
                if (end < 0) return null;
                output.Write(bytes, at, end - at);
                return output.ToArray();
            }
            if (marker is 0x01 or >= 0xD0 and <= 0xD7)
            {
                output.Write(bytes, at, 2);
                at += 2;
                continue;
            }
            var length = BinaryPrimitives.ReadUInt16BigEndian(bytes.AsSpan(at + 2, 2));
            if (length < 2 || at + 2 + length > bytes.Length) return null;
            var drop = marker == 0xE1 || marker is >= 0xE3 and <= 0xED || marker is 0xEF or 0xFE;
            if (!drop) output.Write(bytes, at, 2 + length);
            at += 2 + length;
        }
        return null;
    }

    private static readonly HashSet<string> PngDropped = ["eXIf", "tEXt", "iTXt", "zTXt", "tIME"];

    private static byte[]? Png(byte[] bytes)
    {
        using var output = new MemoryStream(bytes.Length);
        output.Write(bytes, 0, 8);
        var at = 8;
        var removed = false;
        while (at + 12 <= bytes.Length)
        {
            var length = (int)BinaryPrimitives.ReadUInt32BigEndian(bytes.AsSpan(at, 4));
            if (length < 0 || at + 12 + (long)length > bytes.Length) return null;
            var type = System.Text.Encoding.ASCII.GetString(bytes, at + 4, 4);
            if (PngDropped.Contains(type)) removed = true;
            else output.Write(bytes, at, 12 + length);
            at += 12 + length;
            if (type == "IEND") break;
        }
        if (!removed) return bytes;
        return output.ToArray();
    }

    private static byte[]? WebP(byte[] bytes)
    {
        using var output = new MemoryStream(bytes.Length);
        output.Write(bytes, 0, 12);
        var at = 12;
        var removed = false;
        while (at + 8 <= bytes.Length)
        {
            var size = (int)BinaryPrimitives.ReadUInt32LittleEndian(bytes.AsSpan(at + 4, 4));
            var padded = size + (size & 1);
            if (size < 0 || at + 8 + (long)padded > bytes.Length)
            {
                // The last chunk may omit its padding byte.
                if (at + 8 + (long)size == bytes.Length) padded = size;
                else return null;
            }
            var type = System.Text.Encoding.ASCII.GetString(bytes, at, 4);
            if (type is "EXIF" or "XMP ") removed = true;
            else
            {
                var start = (int)output.Position;
                output.Write(bytes, at, 8 + padded);
                // VP8X flags say which optional chunks exist: clear the EXIF (0x08) and XMP (0x04) bits.
                if (type == "VP8X" && size > 0)
                {
                    var buffer = output.GetBuffer();
                    buffer[start + 8] = (byte)(buffer[start + 8] & ~0x0C);
                }
            }
            at += 8 + padded;
        }
        if (!removed) return bytes;
        var result = output.ToArray();
        BinaryPrimitives.WriteUInt32LittleEndian(result.AsSpan(4, 4), (uint)(result.Length - 8));
        return result;
    }
}
