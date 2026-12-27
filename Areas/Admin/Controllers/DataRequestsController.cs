using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.RateLimiting;
using Microsoft.EntityFrameworkCore;
using SafeLearnKids.Web.Data;
using SafeLearnKids.Web.Models;
using SafeLearnKids.Web.Services;

namespace SafeLearnKids.Web.Areas.Admin.Controllers;

// US-52: an admin carries out (or declines, with a reason) a parent's request to delete a child's data.
// Deleting the profile removes the learning data through the database's cascades.
[Area("Admin")]
[Authorize(Roles = "Admin")]
public class DataRequestsController(UserManager<ApplicationUser> users, AccountActivityLog activity, IServiceProvider services) : Controller
{
    [HttpGet("admin-data-requests")]
    public async Task<IActionResult> Index(string status = "open", int page = 1, CancellationToken cancellationToken = default)
    {
        if (services.GetService<SafeLearnDbContext>() is not { } db) return View("SqlOnly");
        var open = status != "done";
        var rows = db.DataRequests.AsNoTracking().Where(item => item.RequestType == "Delete");
        rows = open ? rows.Where(item => item.Status == DataRequestStatus.Pending || item.Status == DataRequestStatus.Processing)
            : rows.Where(item => item.Status == DataRequestStatus.Done || item.Status == DataRequestStatus.Rejected);
        var pages = Paging.Of(await rows.CountAsync(cancellationToken), page);
        return View(new AdminDataRequestsViewModel
        {
            Status = open ? "open" : "done",
            Open = await db.DataRequests.CountAsync(item => item.RequestType == "Delete" && (item.Status == DataRequestStatus.Pending || item.Status == DataRequestStatus.Processing), cancellationToken),
            Pages = pages,
            Rows = await rows.OrderBy(item => item.RequestedAt).ThenBy(item => item.Id).Page(pages)
                .Select(item => new DataRequestRow(item.Id, item.RequestType, item.Status, item.ChildName, item.ChildProfileId, item.DecisionNote, item.RequestedAt, item.CompletedAt,
                    item.Parent.Email, item.ProcessedBy != null ? item.ProcessedBy.Email : null))
                .ToListAsync(cancellationToken)
        });
    }

    [HttpPost("admin-data-requests/{id:int}")]
    [EnableRateLimiting("account")]
    public async Task<IActionResult> Decide(int id, [FromForm] string? decision, [FromForm] string? note, CancellationToken cancellationToken)
    {
        if (services.GetService<SafeLearnDbContext>() is not { } db) return View("SqlOnly");
        var request = await db.DataRequests.FirstOrDefaultAsync(item => item.Id == id && item.RequestType == "Delete", cancellationToken);
        if (request is null) return NotFound();
        if (request.Status is not (DataRequestStatus.Pending or DataRequestStatus.Processing))
        {
            TempData["Error"] = "Yêu cầu này đã được xử lý.";
            return RedirectToAction(nameof(Index));
        }
        note = string.IsNullOrWhiteSpace(note) ? null : note.Trim();
        if (note is { Length: > 500 } || (decision == "reject" && note is null) || decision is not ("approve" or "reject"))
        {
            TempData["Error"] = decision is not ("approve" or "reject") ? "Chọn xóa hoặc từ chối."
                : note is { Length: > 500 } ? "Ghi chú tối đa 500 ký tự."
                : "Ghi lý do từ chối (tối đa 500 ký tự) để gửi cho phụ huynh.";
            return RedirectToAction(nameof(Index));
        }
        var adminId = users.GetUserId(User)!;
        var now = DateTime.UtcNow;
        // Claim the request first, inside the transaction: of two admins deciding at once only one claims it, so the
        // request is not handled twice (or deleted by one admin and marked "rejected" by the other).
        await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken);
        var claimed = await db.DataRequests.Where(item => item.Id == id && item.ProcessedById == null
                && (item.Status == DataRequestStatus.Pending || item.Status == DataRequestStatus.Processing))
            .ExecuteUpdateAsync(set => set.SetProperty(item => item.Status, DataRequestStatus.Processing).SetProperty(item => item.ProcessedById, adminId), cancellationToken);
        if (claimed == 0)
        {
            TempData["Error"] = "Yêu cầu này đã được xử lý.";
            return RedirectToAction(nameof(Index));
        }
        await db.Entry(request).ReloadAsync(cancellationToken);
        if (decision == "approve")
        {
            var child = request.ChildProfileId is { } childId
                ? await db.ChildProfiles.FirstOrDefaultAsync(item => item.Id == childId && item.ParentId == request.ParentId, cancellationToken)
                : null;
            if (child is not null)
            {
                db.UserConsents.RemoveRange(db.UserConsents.Where(item => item.ChildProfileId == child.Id && item.UserId == request.ParentId));
                db.ChildProfiles.Remove(child);
            }
            request.Status = DataRequestStatus.Done;
            request.DecisionNote = note ?? "Đã xóa hồ sơ và toàn bộ dữ liệu học của bé.";
        }
        else
        {
            request.Status = DataRequestStatus.Rejected;
            request.DecisionNote = note;
        }
        request.ProcessedById = adminId;
        request.CompletedAt = now < request.RequestedAt ? request.RequestedAt : now;
        NotificationWriter.Add(db, request.ParentId, "System",
            decision == "approve" ? $"Đã xóa dữ liệu của {request.ChildName}" : $"Yêu cầu xóa dữ liệu của {request.ChildName} bị từ chối",
            request.DecisionNote, "/privacy");
        try
        {
            await db.SaveChangesAsync(cancellationToken);
        }
        catch (DbUpdateException)
        {
            // Data that still points at the child (BUG-049): nothing is half done, the request stays open.
            await transaction.RollbackAsync(CancellationToken.None);
            db.ChangeTracker.Clear();
            TempData["Error"] = "Chưa xử lý được yêu cầu vì dữ liệu của bé vừa thay đổi. Hãy thử lại.";
            return RedirectToAction(nameof(Index));
        }
        await transaction.CommitAsync(cancellationToken);
        await activity.ContentActionAsync(adminId, "DataRequest", id, decision == "approve" ? "ChildDataDeleted" : "ChildDataDeleteRejected",
            $"{request.ChildName} · {request.DecisionNote}");
        TempData["Info"] = decision == "approve" ? $"Đã xóa dữ liệu của {request.ChildName}." : "Đã từ chối yêu cầu và báo cho phụ huynh.";
        return RedirectToAction(nameof(Index));
    }
}
