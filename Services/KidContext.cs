using System.Globalization;
using System.Security.Claims;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;
using SafeLearnKids.Web.Data;
using SafeLearnKids.Web.Models;
using SafeLearnKids.Web.Models.Entities;

namespace SafeLearnKids.Web.Services;

// Child mode runs on the parent's sign-in; the chosen child lives in a cookie that is re-checked against the parent on every request.
// The cookie is signed and bound to the parent ("parentId|childId"), so it cannot be edited into another child (skipping
// that child's PIN). It is persistent, so closing the browser does not end child mode; only the PIN screen does.
public sealed class KidContext(IHttpContextAccessor accessor, IServiceProvider services, IDataProtectionProvider protection)
{
    public const string CookieName = ".SafeLearnKids.Kid";
    private static readonly TimeSpan Lifetime = TimeSpan.FromDays(30);

    private HttpContext Http => accessor.HttpContext!;
    private SafeLearnDbContext? Db => services.GetService<SafeLearnDbContext>();
    private string? ParentId => Http.User.FindFirstValue(ClaimTypes.NameIdentifier);
    private IDataProtector Protector => protection.CreateProtector("SafeLearnKids.KidCookie.v1");

    // What the cookie says for this parent. Present without an id: the cookie is there but was edited or cannot be read,
    // which keeps the parent pages locked (fail closed). A cookie of another account counts as absent.
    private (bool Present, int? Id) Read()
    {
        var raw = Http.Request.Cookies[CookieName];
        if (string.IsNullOrEmpty(raw) || ParentId is not { } parentId) return (false, null);
        string text;
        try
        {
            text = Protector.Unprotect(raw);
        }
        catch (System.Security.Cryptography.CryptographicException)
        {
            return (true, null);
        }
        var parts = text.Split('|');
        if (parts.Length != 2) return (true, null);
        if (parts[0] != parentId) return (false, null);
        return int.TryParse(parts[1], NumberStyles.None, CultureInfo.InvariantCulture, out var id) ? (true, id) : (true, null);
    }

    public async Task<KidInfo?> CurrentAsync(CancellationToken cancellationToken)
    {
        if (Db is not { } db || ParentId is not { } parentId) return null;
        if (Read().Id is not { } id) return null;
        return await FindAsync(db, parentId, id, cancellationToken);
    }

    // True while the browser is in child mode for one of this parent's children, even when that child's consent was
    // withdrawn meanwhile: the parent pages must stay locked until the parent PIN is typed (ChildModeFilter).
    public async Task<bool> InChildModeAsync(CancellationToken cancellationToken)
    {
        if (Db is not { } db || ParentId is not { } parentId) return false;
        var (present, id) = Read();
        if (!present) return false;
        if (id is null) return true;
        return await db.ChildProfiles.AnyAsync(child => child.Id == id && child.ParentId == parentId && child.IsActive, cancellationToken);
    }

    public async Task<KidInfo?> ChooseAsync(int id, CancellationToken cancellationToken)
    {
        if (Db is not { } db || ParentId is not { } parentId) return null;
        var kid = await FindAsync(db, parentId, id, cancellationToken);
        if (kid is not null)
            Http.Response.Cookies.Append(CookieName, Protector.Protect(parentId + "|" + id.ToString(CultureInfo.InvariantCulture)), new CookieOptions
            {
                HttpOnly = true,
                SameSite = SameSiteMode.Lax,
                Secure = Http.Request.IsHttps,
                IsEssential = true,
                MaxAge = Lifetime
            });
        return kid;
    }

    public void Clear() => Http.Response.Cookies.Delete(CookieName);

    public async Task<IReadOnlyList<KidChoice>> ChoicesAsync(CancellationToken cancellationToken)
    {
        if (Db is not { } db || ParentId is not { } parentId) return [];
        var rows = await db.ChildProfiles.AsNoTracking().Where(child => child.ParentId == parentId && child.IsActive)
            .OrderBy(child => child.CreatedAt).ThenBy(child => child.Id)
            .Select(child => new { child.Id, child.DisplayName, child.GradeLevel.Level }).ToListAsync(cancellationToken);
        return rows.Select(row => new KidChoice(row.Id, row.DisplayName, row.Level, new StringInfo(row.DisplayName).SubstringByTextElements(0, 1).ToUpperInvariant())).ToList();
    }

    // Lessons a child may open: visible to the family (standard, community or their own), published, subject in use,
    // and either assigned to them or in their grade and chosen subjects.
    public static IQueryable<Lesson> Openable(SafeLearnDbContext db, KidInfo kid) =>
        LessonAccess.ForFamily(db.Lessons.AsNoTracking(), kid.ParentId).Where(lesson => lesson.Status == LessonStatus.Published && lesson.Subject.IsActive
            && ((lesson.GradeLevelId == kid.GradeLevelId && kid.SubjectIds.Contains(lesson.SubjectId))
                || lesson.Assignments.Any(item => item.ChildProfileId == kid.Id && item.Status != AssignmentStatus.Cancelled)));

    private static async Task<KidInfo?> FindAsync(SafeLearnDbContext db, string parentId, int id, CancellationToken cancellationToken)
    {
        // US-10: a child whose data-processing consent is missing or withdrawn cannot be in child mode.
        var row = await db.ChildProfiles.AsNoTracking().Where(child => child.Id == id && child.ParentId == parentId && child.IsActive
                && ChildConsent.Active(db, parentId).Any(item => item.ChildProfileId == child.Id))
            .Select(child => new
            {
                child.Id, child.DisplayName, child.GradeLevel.Level, child.GradeLevelId,
                Subjects = child.ChildSubjects.Select(item => item.SubjectId).ToList()
            }).FirstOrDefaultAsync(cancellationToken);
        return row is null ? null : new KidInfo(row.Id, row.DisplayName, row.Level, row.GradeLevelId, row.Subjects, parentId);
    }
}
