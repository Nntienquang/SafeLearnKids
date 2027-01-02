namespace SafeLearnKids.Web.Services;

public sealed class LessonFileStorage(IWebHostEnvironment environment)
{
    public const int MaxBytes = 5 * 1024 * 1024;
    public const int MaxRequestBytes = MaxBytes + 64 * 1024;
    public const string Rejected = "Chọn tệp PDF (tài liệu) hoặc ảnh JPG, PNG, WebP (hình ảnh), tối đa 5 MB.";
    private const string PublicPath = "/uploads/lessons/";

    private string Directory => Path.Combine(environment.WebRootPath, "uploads", "lessons");

    // Returns the public URL, or null when the bytes do not match the content kind.
    public async Task<string?> SaveAsync(IFormFile? file, string kind, CancellationToken cancellationToken)
    {
        if (file is null || file.Length is 0 or > MaxBytes) return null;
        using var buffer = new MemoryStream();
        await file.CopyToAsync(buffer, cancellationToken);
        var bytes = buffer.ToArray();
        // Trust the bytes only: the browser's file name and type are attacker-controlled.
        var extension = kind switch
        {
            "Document" => LooksLikePdf(bytes) ? ".pdf" : null,
            "Image" => ImageExtension(bytes),
            _ => null
        };
        if (extension is null) return null;
        // Lesson photos lose their EXIF (GPS position, device) like avatars do (BUG-030).
        if (kind == "Image")
        {
            if (!ImageMetadata.Complete(bytes) || ImageMetadata.Strip(bytes) is not { } clean) return null;
            bytes = clean;
        }
        System.IO.Directory.CreateDirectory(Directory);
        var name = Guid.NewGuid().ToString("N") + extension;
        try
        {
            await File.WriteAllBytesAsync(Path.Combine(Directory, name), bytes, cancellationToken);
        }
        catch
        {
            Delete(PublicPath + name); // half-written
            throw;
        }
        return PublicPath + name;
    }

    // Best effort: the database change is already saved, so a file that is open or already gone is left alone instead
    // of turning a finished action into an error page (BUG-029).
    public void Delete(string? url)
    {
        if (url?.StartsWith(PublicPath, StringComparison.Ordinal) != true || Path.GetFileName(url) is not { Length: > 0 } name) return;
        try
        {
            File.Delete(Path.Combine(Directory, name));
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
        }
    }

    // A PDF starts with %PDF- and ends with %%EOF. A file that also carries HTML or script markup near its start (a
    // polyglot that a browser could be tricked into reading as a page) is refused (BUG-031).
    private static bool LooksLikePdf(byte[] bytes)
    {
        if (!bytes.AsSpan().StartsWith("%PDF-"u8)) return false;
        var tail = System.Text.Encoding.Latin1.GetString(bytes, Math.Max(0, bytes.Length - 1024), Math.Min(1024, bytes.Length));
        if (!tail.Contains("%%EOF", StringComparison.Ordinal)) return false;
        // The parts no viewer can do without (FIX-13): objects, a document root, and where the object table starts.
        var start = tail.LastIndexOf("startxref", StringComparison.Ordinal);
        var digits = start < 0 ? "" : new string(tail[(start + 9)..].TrimStart().TakeWhile(char.IsAsciiDigit).ToArray());
        if (!long.TryParse(digits, out var table) || table <= 0 || table >= bytes.Length
            || bytes.AsSpan().IndexOf(" obj"u8) < 0 || bytes.AsSpan().IndexOf("/Root"u8) < 0) return false;
        // Actions that run code, start programs or send data have no place in a lesson. Names may be written with #xx codes.
        // Only what is readable in the file is seen: a name inside a compressed object stream is not (QA-04).
        var all = System.Text.Encoding.Latin1.GetString(bytes);
        var names = System.Text.RegularExpressions.Regex.Replace(all, "#([0-9A-Fa-f]{2})", match => ((char)Convert.ToByte(match.Groups[1].Value, 16)).ToString());
        if (new[] { "/JavaScript", "/Launch", "/SubmitForm", "/ImportData" }.Any(name => names.Contains(name, StringComparison.Ordinal))
            || all.Contains("<script", StringComparison.OrdinalIgnoreCase)) return false;
        var head = all[..Math.Min(4096, all.Length)];
        return !(head.Contains("<html", StringComparison.OrdinalIgnoreCase) || head.Contains("<script", StringComparison.OrdinalIgnoreCase)
                 || head.Contains("<svg", StringComparison.OrdinalIgnoreCase) || head.Contains("<!doctype", StringComparison.OrdinalIgnoreCase));
    }

    private static string? ImageExtension(ReadOnlySpan<byte> bytes)
    {
        if (bytes.StartsWith<byte>([0xFF, 0xD8, 0xFF])) return ".jpg";
        if (bytes.StartsWith<byte>([0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A])) return ".png";
        if (bytes.Length > 12 && bytes.StartsWith("RIFF"u8) && bytes[8..12].SequenceEqual("WEBP"u8)) return ".webp";
        return null;
    }
}
