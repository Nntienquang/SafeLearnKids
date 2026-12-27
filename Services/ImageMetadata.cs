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
                // Start of scan: the compressed image and everything after it is kept as is.
                output.Write(bytes, at, bytes.Length - at);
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
