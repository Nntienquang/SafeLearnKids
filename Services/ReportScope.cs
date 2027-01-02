using System.Linq.Expressions;
using SafeLearnKids.Web.Models;
using SafeLearnKids.Web.Models.Entities;

namespace SafeLearnKids.Web.Services;

/// <summary>Which content reports the admins handle: everything except a family's reports about its own private lesson
/// (BUG-063). A report by another family stays with the admins after the lesson is edited or no longer shared, so it can
/// still be answered (QA-14).</summary>
public static class ReportScope
{
    public static readonly Expression<Func<ContentReport, bool>> ForAdmins = item => item.Lesson == null || item.Lesson.OwnerParentId == null
        || item.Lesson.ShareStatus == LessonAccess.Approved
        || item.ReportedById != null && item.ReportedById != item.Lesson.OwnerParentId
        || item.ChildProfile != null && item.ChildProfile.ParentId != item.Lesson.OwnerParentId;
}
