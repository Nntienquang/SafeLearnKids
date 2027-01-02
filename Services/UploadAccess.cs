using System.Security.Claims;
using Microsoft.EntityFrameworkCore;
using SafeLearnKids.Web.Data;
using SafeLearnKids.Web.Models;

namespace SafeLearnKids.Web.Services;

// Who may download a file under /uploads. Admins see every file; anything not allowed answers 404.
public static class UploadAccess
{
    public static async Task<bool> AllowedAsync(HttpContext context)
    {
        if (context.User.Identity?.IsAuthenticated != true) return false;
        if (context.User.IsInRole("Admin")) return true;
        var (path, url) = (context.Request.Path, context.Request.Path.Value!);
        var userId = context.User.FindFirstValue(ClaimTypes.NameIdentifier);
        // A profile photo belongs to one account and is only shown to that account and the admins (FIX-09).
        if (path.StartsWithSegments("/uploads/avatars"))
            return await context.RequestServices.GetRequiredService<ApplicationDbContext>().Users.AsNoTracking()
                .AnyAsync(user => user.Id == userId && user.AvatarUrl == url, context.RequestAborted);
        if (!path.StartsWithSegments("/uploads/lessons") || context.RequestServices.GetService<SafeLearnDbContext>() is not { } db) return true;
        // In child mode a file opens exactly when its lesson does, so a family's own draft stays closed to the child (FIX-03).
        var kids = context.RequestServices.GetRequiredService<KidContext>();
        if (await kids.InChildModeAsync(context.RequestAborted))
            // ... and only while the lesson pages are open to the child: not once today's time is used up (QA-05).
            return await kids.CurrentAsync(context.RequestAborted) is { } kid
                && (await StudyTimeService.StatusAsync(db, kid.Id, context.RequestAborted)).Allowed
                && await KidContext.Openable(db, kid).AnyAsync(lesson => lesson.LessonContents.Any(content => content.FileUrl == url), context.RequestAborted);
        // A family sees its own lessons' files (any status) and the files of published lessons open to everyone.
        return await db.LessonContents.AsNoTracking().AnyAsync(content => content.FileUrl == url
            && (content.Lesson.OwnerParentId == userId
                || content.Lesson.Status == LessonStatus.Published
                   && (content.Lesson.OwnerParentId == null || content.Lesson.ShareStatus == LessonAccess.Approved)), context.RequestAborted);
    }
}
