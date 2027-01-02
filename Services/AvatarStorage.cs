using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using SafeLearnKids.Web.Data;

namespace SafeLearnKids.Web.Services;

public sealed class AvatarStorage(IWebHostEnvironment environment, UserManager<ApplicationUser> users, ILogger<AvatarStorage> logger)
{
    public const int MaxBytes = 2 * 1024 * 1024;
    public const int MaxRequestBytes = MaxBytes * 2;
    public const string Rejected = "Chọn ảnh JPG, PNG hoặc WebP, tối đa 2 MB.";
    private const string PublicPath = "/uploads/avatars/";

    private string Directory => Path.Combine(environment.WebRootPath, "uploads", "avatars");

    public async Task<bool> AcceptsAsync(IFormFile? file, CancellationToken cancellationToken) =>
        await ReadImageAsync(file, cancellationToken) is not null;

    public async Task<bool> ReplaceAsync(ApplicationUser user, IFormFile? file, CancellationToken cancellationToken)
    {
        if (await ReadImageAsync(file, cancellationToken) is not { } image) return false;

        System.IO.Directory.CreateDirectory(Directory);
        var name = Guid.NewGuid().ToString("N") + image.Extension;
        var (previous, next) = (user.AvatarUrl, PublicPath + name);
        var saved = false;
        try
        {
            await File.WriteAllBytesAsync(Path.Combine(Directory, name), image.Bytes, cancellationToken);
            user.AvatarUrl = next;
            saved = (await users.UpdateAsync(user)).Succeeded;
        }
        catch (Exception error)
        {
            // The database refused the change or the connection broke, perhaps after the commit: what it holds now decides
            // which file goes (NEW-06). If it cannot be asked, both files stay, so a saved photo is never lost.
            logger.LogWarning(error, "Avatar change failed.");
            if (await StoredAsync(user.Id) is not { } stored)
            {
                logger.LogWarning("Avatar file {File} may be unused: the database could not be checked.", name);
                user.AvatarUrl = previous;
                return false;
            }
            saved = stored.Url == next;
        }
        Delete(saved ? previous : next);
        if (!saved) user.AvatarUrl = previous;
        return saved;
    }

    private async Task<StoredAvatar?> StoredAsync(string userId)
    {
        try
        {
            return await users.Users.AsNoTracking().Where(item => item.Id == userId).Select(item => new StoredAvatar(item.AvatarUrl)).FirstOrDefaultAsync(CancellationToken.None);
        }
        catch (Exception error)
        {
            logger.LogWarning(error, "Could not read the stored avatar.");
            return null;
        }
    }

    private sealed record StoredAvatar(string? Url);

    public async Task<bool> RemoveAsync(ApplicationUser user)
    {
        var previous = user.AvatarUrl;
        user.AvatarUrl = null;
        if (!(await users.UpdateAsync(user)).Succeeded) return false;
        Delete(previous);
        return true;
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

    private static async Task<(byte[] Bytes, string Extension)?> ReadImageAsync(IFormFile? file, CancellationToken cancellationToken)
    {
        if (file is null || file.Length is 0 or > MaxBytes) return null;
        using var buffer = new MemoryStream();
        await file.CopyToAsync(buffer, cancellationToken);
        var bytes = buffer.ToArray();
        // Trust the bytes only: the browser's file name and type are attacker-controlled.
        // Photos from phones carry EXIF (GPS position, device): removed before the file is stored (BUG-030).
        return ImageExtension(bytes) is { } extension && ImageMetadata.Complete(bytes) && ImageMetadata.Strip(bytes) is { } clean ? (clean, extension) : null;
    }

    private static string? ImageExtension(ReadOnlySpan<byte> bytes)
    {
        if (bytes.StartsWith<byte>([0xFF, 0xD8, 0xFF])) return ".jpg";
        if (bytes.StartsWith<byte>([0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A])) return ".png";
        if (bytes.Length > 12 && bytes.StartsWith("RIFF"u8) && bytes[8..12].SequenceEqual("WEBP"u8)) return ".webp";
        return null;
    }
}
