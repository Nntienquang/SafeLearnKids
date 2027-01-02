using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using SafeLearnKids.Web.Data;
using SafeLearnKids.Web.Models;
using SafeLearnKids.Web.Models.Entities;
using SafeLearnKids.Web.Services;

namespace SafeLearnKids.Web.Areas.Admin.Controllers;

// Content sources and their videos (US-17 to US-20, US-22). Admins decide; the rule engine only suggests.
[Area("Admin")]
[Authorize(Roles = "Admin")]
public class CurationController(
    UserManager<ApplicationUser> users,
    AccountActivityLog activity,
    SourceSyncService sync,
    SourceSyncQueue syncQueue,
    SourceAssessor assessor,
    IServiceProvider services) : Controller
{
    private const int PageSize = Paging.PageSize;
    private const string SaveFailed = "Chưa thể lưu thay đổi. Vui lòng thử lại.";
    private const string Stale = "Một quản trị viên khác vừa thay đổi mục này. Xem lại trạng thái mới rồi thử lại.";

    private SafeLearnDbContext? Db => services.GetService<SafeLearnDbContext>();
    private string ActorId => users.GetUserId(User)!;

    [HttpGet("admin-curate")]
    public async Task<IActionResult> Index(string? status, string? q, int page = 1, CancellationToken cancellationToken = default)
    {
        if (Db is not { } db) return View("SqlOnly");
        var query = db.ContentSources.AsNoTracking();
        if (!string.IsNullOrEmpty(status)) query = query.Where(source => source.Status == status);
        if (!string.IsNullOrWhiteSpace(q))
        {
            var term = q.Trim();
            query = query.Where(source => source.Name.Contains(term) || source.Url.Contains(term));
        }
        var counts = await db.ContentSources.GroupBy(source => source.Status).Select(group => new { group.Key, Count = group.Count() })
            .ToDictionaryAsync(item => item.Key, item => item.Count, cancellationToken);
        var pages = Paging.Of(await query.CountAsync(cancellationToken), page);
        return View(new SourcesViewModel
        {
            Status = status,
            Q = q,
            Counts = counts,
            // Suggestions waiting for a decision come first.
            Pages = pages,
            Rows = await Rows(query.OrderBy(source => source.Status == SourceStatus.Suggested ? 0 : 1).ThenBy(source => source.Name).ThenBy(source => source.Id).Page(pages)).ToListAsync(cancellationToken)
        });
    }

    [HttpGet("admin-sources/new")]
    public IActionResult Create() => Db is null ? View("SqlOnly") : View("SourceForm", new SourceFormViewModel());

    [HttpPost("admin-sources/new")]
    public async Task<IActionResult> Create(SourceFormViewModel model, CancellationToken cancellationToken)
    {
        if (Db is not { } db) return View("SqlOnly");
        model.Id = null;
        var parsed = SourceUrl.Parse(model.Url, out var problem);
        if (parsed is null) ModelState.AddModelError(nameof(model.Url), problem!);
        if (parsed is { } found && await db.ContentSources.AnyAsync(source => source.Platform == found.Platform && source.ExternalId == found.ExternalId, cancellationToken))
            ModelState.AddModelError(nameof(model.Url), "Nguồn này đã có trong danh sách.");
        if (!ModelState.IsValid) return View("SourceForm", model);

        var (platform, externalId, url) = parsed!.Value;
        var source = new ContentSource
        {
            Platform = platform,
            ExternalId = externalId,
            Url = url,
            Name = model.Name.Trim(),
            Description = string.IsNullOrWhiteSpace(model.Description) ? null : model.Description.Trim(),
            Status = SourceStatus.Suggested,
            SuggestedById = ActorId,
            CreatedAt = DateTime.UtcNow
        };
        db.ContentSources.Add(source);
        if (!await SaveAsync(db, cancellationToken))
        {
            ModelState.AddModelError(nameof(model.Url), "Nguồn này đã có trong danh sách.");
            return View("SourceForm", model);
        }
        await activity.ContentActionAsync(ActorId, "ContentSource", source.Id, "CreateSource", source.Name);
        TempData["Info"] = "Đã thêm nguồn ở trạng thái chờ duyệt. Hãy đồng bộ và xem video trước khi duyệt.";
        return RedirectToAction(nameof(Details), new { id = source.Id });
    }

    [HttpGet("admin-sources/{id:int}")]
    public async Task<IActionResult> Details(int id, CancellationToken cancellationToken)
    {
        if (Db is not { } db) return View("SqlOnly");
        var row = await Rows(db.ContentSources.AsNoTracking().Where(source => source.Id == id)).FirstOrDefaultAsync(cancellationToken);
        if (row is null) return NotFound();
        var source = await db.ContentSources.AsNoTracking().Where(item => item.Id == id).Select(item => new
        {
            item.Description, item.ExternalId, item.ReviewNote, item.ReviewedAt, item.CreatedAt,
            ReviewedBy = item.ReviewedBy == null ? null : item.ReviewedBy.Email,
            Blocking = item.ParentSources.Count(link => link.Status == "Blocked")
        }).FirstAsync(cancellationToken);
        return View("Source", new SourceDetailViewModel
        {
            Source = row,
            Description = source.Description,
            ExternalId = source.ExternalId,
            ReviewNote = source.ReviewNote,
            ReviewedBy = source.ReviewedBy,
            ReviewedAt = source.ReviewedAt,
            CreatedAt = source.CreatedAt,
            FamiliesBlocking = source.Blocking,
            Assessments = await db.CurationSuggestions.AsNoTracking().Where(item => item.SourceId == id).OrderByDescending(item => item.CreatedAt).Take(5)
                .Select(item => new AssessmentRow(item.Id, item.Score, item.SafetyFlags, item.Summary, item.ModelName, item.Status, item.CreatedAt,
                    item.DecidedBy == null ? null : item.DecidedBy.Email)).ToListAsync(cancellationToken),
            Videos = await VideoRows(db.SourceVideos.AsNoTracking().Where(video => video.SourceVideoSources.Any(link => link.SourceId == id))
                .OrderByDescending(video => video.PublishedAt).Take(Paging.PageSize)).ToListAsync(cancellationToken)
        });
    }

    [HttpPost("admin-sources/{id:int}/edit")]
    public async Task<IActionResult> Edit(int id, [FromForm] string? name, [FromForm] string? description, [FromForm] string? seenName,
        [FromForm] string? seenDescription, CancellationToken cancellationToken)
    {
        if (Db is not { } db) return View("SqlOnly");
        var source = await db.ContentSources.FirstOrDefaultAsync(item => item.Id == id, cancellationToken);
        if (source is null) return NotFound();
        // Saving over a newer name or description would undo another admin's edit (BUG-010). The values the admin saw are
        // compared, not the RowVersion, which every background sync changes; SaveChanges still guards the last instant.
        if (seenName != source.Name || (seenDescription ?? "") != (source.Description ?? "")) return Refuse(id, Stale);
        name = name?.Trim();
        if (name is null || name.Length is < 2 or > 150) return Refuse(id, "Tên nguồn cần từ 2 đến 150 ký tự.");
        if (description?.Trim() is { Length: > 500 }) return Refuse(id, "Mô tả tối đa 500 ký tự.");
        source.Name = name;
        source.Description = string.IsNullOrWhiteSpace(description) ? null : description.Trim();
        if (!await SaveAsync(db, cancellationToken)) return Refuse(id, Stale);
        await activity.ContentActionAsync(ActorId, "ContentSource", id, "UpdateSource", name);
        TempData["Info"] = "Đã lưu thông tin nguồn.";
        return RedirectToAction(nameof(Details), new { id });
    }

    [HttpPost("admin-sources/{id:int}/status")]
    public async Task<IActionResult> SetStatus(int id, [FromForm] string? to, [FromForm] string? note, [FromForm] string? from, CancellationToken cancellationToken)
    {
        if (Db is not { } db) return View("SqlOnly");
        var source = await db.ContentSources.FirstOrDefaultAsync(item => item.Id == id, cancellationToken);
        if (source is null) return NotFound();
        // A decision is about the status the admin saw. A sync changes the row too, so the status (not the RowVersion) is
        // compared here; SaveChanges still fails if the row changes between this read and the write (BUG-010).
        if (from != source.Status) return Refuse(id, Stale);
        var allowed = source.Status switch
        {
            SourceStatus.Suggested => new[] { SourceStatus.Approved, SourceStatus.Rejected },
            SourceStatus.Approved => [SourceStatus.Suspended],
            SourceStatus.Suspended => [SourceStatus.Approved, SourceStatus.Rejected],
            _ => [SourceStatus.Approved]
        };
        if (to is null || !allowed.Contains(to)) return Refuse(id, "Không thể chuyển nguồn sang trạng thái này.");
        note = string.IsNullOrWhiteSpace(note) ? null : note.Trim();
        if (to is SourceStatus.Rejected or SourceStatus.Suspended && note is null) return Refuse(id, "Hãy ghi lý do để phụ huynh và quản trị viên khác hiểu quyết định.");
        if (note is { Length: > 500 }) return Refuse(id, "Lý do tối đa 500 ký tự.");

        source.Status = to;
        source.ReviewNote = note;
        source.ReviewedById = ActorId;
        source.ReviewedAt = DateTime.UtcNow;
        // The admin's decision closes pending rule-engine suggestions for this source.
        foreach (var suggestion in await db.CurationSuggestions.Where(item => item.SourceId == id && item.Status == "Pending").ToListAsync(cancellationToken))
        {
            suggestion.Status = SourceAssessor.Agrees(suggestion.Score, to) ? "Accepted" : "Dismissed";
            suggestion.DecidedById = ActorId;
            suggestion.DecidedAt = source.ReviewedAt;
        }
        if (!await SaveAsync(db, cancellationToken)) return Refuse(id, SaveFailed);
        await activity.ContentActionAsync(ActorId, "ContentSource", id, "SetSourceStatus", to + (note is null ? "" : ": " + note));
        TempData["Info"] = to switch
        {
            SourceStatus.Approved => "Đã duyệt nguồn. Video đã duyệt của nguồn sẽ dùng được trong bài học.",
            SourceStatus.Suspended => "Đã tạm ngưng nguồn. Video chỉ thuộc nguồn này sẽ không còn phát cho bé.",
            _ => "Đã từ chối nguồn."
        };
        return RedirectToAction(nameof(Details), new { id });
    }

    [HttpPost("admin-sources/{id:int}/sync")]
    [Microsoft.AspNetCore.RateLimiting.EnableRateLimiting("account")]
    public async Task<IActionResult> Sync(int id, CancellationToken cancellationToken)
    {
        if (Db is not { } db) return View("SqlOnly");
        var source = await db.ContentSources.FirstOrDefaultAsync(item => item.Id == id, cancellationToken);
        if (source is null) return NotFound();
        // Suggested sources may be synced so admins can look at the videos before deciding.
        if (source.Status is SourceStatus.Rejected or SourceStatus.Suspended) return Refuse(id, "Chỉ đồng bộ nguồn đang chờ duyệt hoặc đã duyệt.");
        // A second click while the worker is busy does not queue the source twice.
        if (source.SyncRequestedAt is { } asked && DateTime.UtcNow - asked < SourceSyncQueue.Stale)
        {
            TempData["Info"] = "Nguồn này đang được đồng bộ. Trang sẽ tự cập nhật khi xong.";
            return RedirectToAction(nameof(Details), new { id });
        }
        source.SyncRequestedAt = DateTime.UtcNow;
        if (!await SaveAsync(db, cancellationToken)) return Refuse(id, SaveFailed);
        syncQueue.Enqueue(id);
        await activity.ContentActionAsync(ActorId, "ContentSource", id, "SyncSource", "Đã xếp lịch đồng bộ");
        TempData["Info"] = "Đã bắt đầu đồng bộ. Việc lấy danh sách video chạy nền, trang sẽ tự cập nhật khi xong.";
        return RedirectToAction(nameof(Details), new { id });
    }

    [HttpPost("admin-sources/sync-approved")]
    [Microsoft.AspNetCore.RateLimiting.EnableRateLimiting("account")]
    public async Task<IActionResult> SyncApproved(CancellationToken cancellationToken)
    {
        if (Db is not { } db) return View("SqlOnly");
        var now = DateTime.UtcNow;
        var cutoff = now - SourceSyncQueue.Stale;
        var sources = await db.ContentSources.Where(source => source.Status == SourceStatus.Approved && source.Platform != "Website"
            && (source.SyncRequestedAt == null || source.SyncRequestedAt < cutoff)).ToListAsync(cancellationToken);
        foreach (var source in sources) source.SyncRequestedAt = now;
        if (sources.Count > 0 && !await SaveAsync(db, cancellationToken))
        {
            TempData["Error"] = SaveFailed;
            return RedirectToAction(nameof(Index));
        }
        foreach (var source in sources) syncQueue.Enqueue(source.Id);
        await activity.ContentActionAsync(ActorId, "ContentSource", 0, "SyncApprovedSources", $"Đã xếp lịch {sources.Count} nguồn");
        TempData["Info"] = sources.Count == 0
            ? "Không có nguồn đã duyệt nào cần đồng bộ (hoặc mọi nguồn đang được đồng bộ)."
            : $"Đã xếp lịch đồng bộ {sources.Count} nguồn đã duyệt. Việc này chạy nền, lần lượt từng nguồn; cột Đồng bộ sẽ cập nhật khi xong.";
        return RedirectToAction(nameof(Index));
    }

    [HttpPost("admin-sources/{id:int}/assess")]
    [Microsoft.AspNetCore.RateLimiting.EnableRateLimiting("account")]
    public async Task<IActionResult> Assess(int id, CancellationToken cancellationToken)
    {
        if (Db is not { } db) return View("SqlOnly");
        var source = await db.ContentSources.FirstOrDefaultAsync(item => item.Id == id, cancellationToken);
        if (source is null) return NotFound();
        var suggestion = await assessor.AssessAsync(db, source, cancellationToken);
        db.CurationSuggestions.Add(suggestion);
        if (!await SaveAsync(db, cancellationToken)) return Refuse(id, SaveFailed);
        await activity.ContentActionAsync(ActorId, "ContentSource", id, "AssessSource", $"{suggestion.Score:0}/100 · {suggestion.ModelName}");
        TempData["Info"] = (suggestion.ModelName == SourceAssessor.ModelName ? "Đánh giá bằng bộ quy tắc: " : "Đánh giá bằng AI: ")
            + $"{suggestion.Score:0}/100. Quyết định vẫn thuộc về bạn.";
        return RedirectToAction(nameof(Details), new { id });
    }

    [HttpPost("admin-sources/{id:int}/delete")]
    public async Task<IActionResult> Delete(int id, [FromForm] bool videos, CancellationToken cancellationToken)
    {
        if (Db is not { } db) return View("SqlOnly");
        var source = await db.ContentSources.FirstOrDefaultAsync(item => item.Id == id, cancellationToken);
        if (source is null) return NotFound();
        if (source.Status == SourceStatus.Approved) return Refuse(id, "Không xóa nguồn đang được duyệt. Hãy tạm ngưng nguồn.");
        // Chosen before the links go: once the source is gone, nothing tells which videos came from it.
        var removable = videos ? await OnlyFrom(db, id, VideoStatus.Pending).ToListAsync(cancellationToken) : [];
        await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken);
        // Family choices go with the source. Videos stay unless the admin asked to remove the unused pending ones.
        await db.ParentSources.Where(link => link.SourceId == id).ExecuteDeleteAsync(cancellationToken);
        var deleted = await DeleteVideosAsync(db, removable, cancellationToken);
        // A video left with no source at all counts as a standalone video and plays again. The videos that came only from
        // this (suspended or rejected) source are blocked first, so deleting the source never reopens them for children.
        var now = DateTime.UtcNow;
        var blocked = await db.SourceVideos.Where(video => video.Status != VideoStatus.Blocked
                && video.SourceVideoSources.Any(link => link.SourceId == id) && video.SourceVideoSources.All(link => link.SourceId == id))
            .ExecuteUpdateAsync(set => set.SetProperty(video => video.Status, VideoStatus.Blocked)
                .SetProperty(video => video.ReviewedById, ActorId).SetProperty(video => video.ReviewedAt, now)
                .SetProperty(video => video.ReviewNote, "Nguồn của video đã bị xóa: " + source.Name), cancellationToken);
        db.ContentSources.Remove(source);
        if (!await SaveAsync(db, cancellationToken)) return Refuse(id, SaveFailed);
        await transaction.CommitAsync(cancellationToken);
        await activity.ContentActionAsync(ActorId, "ContentSource", id, "DeleteSource", source.Name + (deleted > 0 ? $" · xóa {deleted} video" : ""));
        TempData["Info"] = (deleted > 0 ? $"Đã xóa nguồn và {deleted} video chờ duyệt của nguồn." : "Đã xóa nguồn.")
            + (blocked > 0 ? $" {blocked} video chỉ thuộc nguồn này đã được chặn." : "");
        return RedirectToAction(nameof(Index));
    }

    // Clears a source's review queue: pending videos that came only from this source and are not used anywhere.
    // A later sync finds them again as pending; blocking is what keeps a video out for good.
    [HttpPost("admin-sources/{id:int}/delete-videos")]
    public async Task<IActionResult> DeleteSourceVideos(int id, CancellationToken cancellationToken)
    {
        if (Db is not { } db) return View("SqlOnly");
        var source = await db.ContentSources.AsNoTracking().FirstOrDefaultAsync(item => item.Id == id, cancellationToken);
        if (source is null) return NotFound();
        var removable = await OnlyFrom(db, id, VideoStatus.Pending).ToListAsync(cancellationToken);
        if (removable.Count == 0) return Refuse(id, "Không có video chờ duyệt nào xóa được (video thuộc nguồn khác hoặc đã dùng trong bài học được giữ lại).");
        int deleted;
        try
        {
            deleted = await DeleteVideosAsync(db, removable, cancellationToken);
        }
        catch (DbUpdateException)
        {
            return Refuse(id, SaveFailed);
        }
        await activity.ContentActionAsync(ActorId, "ContentSource", id, "DeleteSourceVideos", $"{deleted} video chờ duyệt");
        TempData["Info"] = $"Đã xóa {deleted} video chờ duyệt. Lần đồng bộ sau sẽ thêm lại video còn trên kênh; muốn loại hẳn thì hãy chặn.";
        return RedirectToAction(nameof(Details), new { id });
    }

    [HttpPost("admin-videos/{id:int}/delete")]
    public async Task<IActionResult> DeleteVideo(int id, [FromForm] string? back, CancellationToken cancellationToken)
    {
        if (Db is not { } db) return View("SqlOnly");
        var target = Url.IsLocalUrl(back) ? back! : Url.Action(nameof(Videos))!;
        var video = await db.SourceVideos.AsNoTracking().Where(item => item.Id == id)
            .Select(item => new { item.Title, Used = item.LessonContents.Any() || item.Questions.Any() || item.ContentReports.Any() })
            .FirstOrDefaultAsync(cancellationToken);
        if (video is null) return NotFound();
        if (video.Used) return RefuseVideo(target, "Video đang dùng trong bài học, câu hỏi hoặc báo cáo nên không xóa được. Hãy chặn video.");
        int deleted;
        try
        {
            deleted = await DeleteVideosAsync(db, [id], cancellationToken);
        }
        catch (DbUpdateException)
        {
            return RefuseVideo(target, SaveFailed);
        }
        // Nothing deleted (used meanwhile, or already gone): no success message and no audit entry (BUG-046).
        if (deleted == 0) return RefuseVideo(target, "Video vừa được dùng trong bài học hoặc đã bị xóa, nên chưa xóa được. Hãy tải lại trang.");
        await activity.ContentActionAsync(ActorId, "SourceVideo", id, "DeleteVideo", video.Title);
        TempData["Info"] = "Đã xóa video.";
        return Redirect(target);
    }

    [HttpGet("admin-videos")]
    public async Task<IActionResult> Videos(string? status, int? source, string? q, int page = 1, CancellationToken cancellationToken = default)
    {
        if (Db is not { } db) return View("SqlOnly");
        status ??= VideoStatus.Pending;
        var query = db.SourceVideos.AsNoTracking();
        if (status != "all") query = query.Where(video => video.Status == status);
        if (source is not null) query = query.Where(video => video.SourceVideoSources.Any(link => link.SourceId == source));
        if (!string.IsNullOrWhiteSpace(q))
        {
            var term = q.Trim();
            query = query.Where(video => video.Title.Contains(term) || video.VideoId == term);
        }
        var matching = await query.CountAsync(cancellationToken);
        var totalPages = Math.Max(1, (int)Math.Ceiling(matching / (double)PageSize));
        page = Math.Clamp(page, 1, totalPages);
        return View(new VideosViewModel
        {
            Status = status,
            Source = source,
            Q = q,
            Page = page,
            TotalPages = totalPages,
            Matching = matching,
            Counts = await db.SourceVideos.GroupBy(video => video.Status).Select(group => new { group.Key, Count = group.Count() })
                .ToDictionaryAsync(item => item.Key, item => item.Count, cancellationToken),
            SourceOptions = (await db.ContentSources.AsNoTracking().OrderBy(item => item.Name).Select(item => new { item.Id, item.Name }).ToListAsync(cancellationToken))
                .Select(item => (item.Id, item.Name)).ToList(),
            Rows = await VideoRows(query.OrderByDescending(video => video.PublishedAt).ThenByDescending(video => video.Id).Skip((page - 1) * PageSize).Take(PageSize))
                .ToListAsync(cancellationToken)
        });
    }

    [HttpPost("admin-videos/{id:int}/status")]
    public async Task<IActionResult> SetVideoStatus(int id, [FromForm] string? to, [FromForm] string? note, [FromForm] string? back, [FromForm] string? from, CancellationToken cancellationToken)
    {
        if (Db is not { } db) return View("SqlOnly");
        var video = await db.SourceVideos.FirstOrDefaultAsync(item => item.Id == id, cancellationToken);
        if (video is null) return NotFound();
        var target = Url.IsLocalUrl(back) ? back! : Url.Action(nameof(Videos))!;
        if (from != video.Status) return RefuseVideo(target, Stale);
        note = string.IsNullOrWhiteSpace(note) ? null : note.Trim();
        if (to is not (VideoStatus.Approved or VideoStatus.Blocked or VideoStatus.Pending)) return RefuseVideo(target, "Trạng thái không hợp lệ.");
        if (to == VideoStatus.Blocked && note is null) return RefuseVideo(target, "Hãy ghi lý do chặn video.");
        if (note is { Length: > 500 }) return RefuseVideo(target, "Lý do tối đa 500 ký tự.");
        video.Status = to;
        video.ReviewNote = note;
        video.ReviewedById = ActorId;
        video.ReviewedAt = DateTime.UtcNow;
        if (!await SaveAsync(db, cancellationToken)) return RefuseVideo(target, SaveFailed);
        var inLessons = await db.LessonContents.CountAsync(content => content.SourceVideoId == id && content.Lesson.Status == LessonStatus.Published, cancellationToken);
        await activity.ContentActionAsync(ActorId, "SourceVideo", id, "SetVideoStatus", to + (note is null ? "" : ": " + note));
        TempData["Info"] = to switch
        {
            VideoStatus.Approved => "Đã duyệt video.",
            VideoStatus.Blocked when inLessons > 0 => $"Đã chặn video. Video được gỡ khỏi {inLessons} bài đã xuất bản cho tới khi duyệt lại.",
            VideoStatus.Blocked => "Đã chặn video.",
            _ => "Đã đưa video về chờ duyệt."
        };
        return Redirect(target);
    }

    // US-19 in bulk: approve or block the ticked videos of one page at once (a long queue after a sync). Same rules as one video:
    // blocking needs a reason. One audit entry lists how many changed.
    public const int MaxBulk = 200;

    [HttpPost("admin-videos/bulk")]
    public async Task<IActionResult> BulkVideoStatus([FromForm] int[]? ids, [FromForm] string? to, [FromForm] string? note, [FromForm] string? back, CancellationToken cancellationToken)
    {
        if (Db is not { } db) return View("SqlOnly");
        var target = Url.IsLocalUrl(back) ? back! : Url.Action(nameof(Videos))!;
        note = string.IsNullOrWhiteSpace(note) ? null : note.Trim();
        var chosen = (ids ?? []).Distinct().ToList();
        if (to is not (VideoStatus.Approved or VideoStatus.Blocked)) return RefuseVideo(target, "Trạng thái không hợp lệ.");
        if (chosen.Count == 0) return RefuseVideo(target, "Hãy tick chọn ít nhất một video.");
        if (chosen.Count > MaxBulk) return RefuseVideo(target, $"Mỗi lần xử lý tối đa {MaxBulk} video.");
        if (to == VideoStatus.Blocked && note is null) return RefuseVideo(target, "Hãy ghi lý do chặn các video đã chọn.");
        if (note is { Length: > 500 }) return RefuseVideo(target, "Lý do tối đa 500 ký tự.");
        var videos = await db.SourceVideos.Where(item => chosen.Contains(item.Id) && item.Status != to).ToListAsync(cancellationToken);
        var now = DateTime.UtcNow;
        foreach (var video in videos)
        {
            video.Status = to;
            video.ReviewNote = to == VideoStatus.Blocked ? note : null;
            video.ReviewedById = ActorId;
            video.ReviewedAt = now;
        }
        if (videos.Count > 0 && !await SaveAsync(db, cancellationToken)) return RefuseVideo(target, SaveFailed);
        var changed = videos.Select(item => item.Id).ToList();
        var inLessons = to == VideoStatus.Blocked
            ? await db.LessonContents.Where(content => content.SourceVideoId != null && changed.Contains(content.SourceVideoId.Value) && content.Lesson.Status == LessonStatus.Published)
                .Select(content => content.LessonId).Distinct().CountAsync(cancellationToken)
            : 0;
        await activity.ContentActionAsync(ActorId, "SourceVideo", 0, "BulkVideoStatus", $"{to}: {videos.Count} video" + (note is null ? "" : ": " + note));
        TempData["Info"] = (to == VideoStatus.Approved ? $"Đã duyệt {videos.Count} video." : $"Đã chặn {videos.Count} video.")
            + (videos.Count < chosen.Count ? $" {chosen.Count - videos.Count} video đã ở trạng thái này sẵn." : "")
            + (inLessons > 0 ? $" Video bị chặn được gỡ khỏi {inLessons} bài đã xuất bản cho tới khi duyệt lại." : "");
        return Redirect(target);
    }

    // A single video added by link, without adding its whole channel. It waits for review like synced videos,
    // unless the admin ticks "approve now"; titles with a blocked keyword and videos YouTube will not embed never pass.
    [HttpPost("admin-videos/add")]
    [Microsoft.AspNetCore.RateLimiting.EnableRateLimiting("account")]
    public async Task<IActionResult> AddVideo([FromForm] string? url, [FromForm] bool approve, CancellationToken cancellationToken)
    {
        if (Db is not { } db) return View("SqlOnly");
        var back = Url.Action(nameof(Videos))!;
        if (SourceUrl.ParseVideo(url) is not { } videoId) return RefuseVideo(back, SourceUrl.NotVideo);
        var existing = await db.SourceVideos.AsNoTracking().Where(video => video.Platform == "YouTube" && video.VideoId == videoId)
            .Select(video => new { video.Id, video.Status }).FirstOrDefaultAsync(cancellationToken);
        if (existing is not null)
        {
            TempData["Info"] = $"Video này đã có trong hệ thống ({VideoStatus.Label(existing.Status)}).";
            return RedirectToAction(nameof(Videos), new { status = "all", q = videoId });
        }
        var found = await sync.LookupVideoAsync(videoId, cancellationToken);
        if (found.Error is not null) return RefuseVideo(back, found.Error);
        if (!found.Embeddable) return RefuseVideo(back, "Video này để riêng tư hoặc chủ kênh không cho phát trong trang khác, nên không dùng được trong bài học.");
        var title = string.IsNullOrWhiteSpace(found.Title) ? $"Video {videoId}" : found.Title;
        if (title.Length > 250) title = title[..250];
        var keywords = await db.BlockedKeywords.Where(keyword => keyword.ParentId == null).Select(keyword => keyword.Keyword).ToListAsync(cancellationToken);
        var hit = keywords.FirstOrDefault(keyword => title.Contains(keyword, StringComparison.OrdinalIgnoreCase));
        var now = DateTime.UtcNow;
        var status = hit is not null ? VideoStatus.Blocked : approve ? VideoStatus.Approved : VideoStatus.Pending;
        var note = hit is not null ? $"Tự chặn khi thêm: tiêu đề chứa từ khóa bị chặn \"{hit}\"."
            : "Thêm lẻ bởi quản trị viên" + (found.Channel is { Length: > 0 } channel ? $" · kênh {channel}" : "") + ".";
        var video = new SourceVideo
        {
            Platform = "YouTube",
            VideoId = videoId,
            Title = title,
            // Thumbnails come from YouTube's own image host, never from a URL in the response.
            ThumbnailUrl = $"https://i.ytimg.com/vi/{videoId}/hqdefault.jpg",
            DurationSec = found.DurationSec,
            PublishedAt = found.PublishedAt,
            CheckedAt = now,
            Status = status,
            ReviewNote = note.Length > 500 ? note[..500] : note,
            ReviewedById = status == VideoStatus.Approved ? ActorId : null,
            ReviewedAt = status == VideoStatus.Approved ? now : null
        };
        db.SourceVideos.Add(video);
        if (!await SaveAsync(db, cancellationToken))
        {
            // Another admin added the same video a moment earlier.
            TempData["Info"] = "Video này vừa được thêm.";
            return RedirectToAction(nameof(Videos), new { status = "all", q = videoId });
        }
        await activity.ContentActionAsync(ActorId, "SourceVideo", video.Id, "AddVideo", $"{status} · {videoId} · {title}");
        TempData[status == VideoStatus.Blocked ? "Error" : "Info"] = status switch
        {
            VideoStatus.Blocked => $"Đã thêm nhưng tự chặn video: tiêu đề chứa từ khóa bị chặn \"{hit}\".",
            VideoStatus.Approved => "Đã thêm và duyệt video. Có thể gắn vào bài học ngay.",
            _ => "Đã thêm video, đang chờ duyệt."
        };
        return RedirectToAction(nameof(Videos), new { status, q = videoId });
    }

    private static IQueryable<SourceRow> Rows(IQueryable<ContentSource> query) =>
        query.Select(source => new SourceRow(source.Id, source.Name, source.Platform, source.Url, source.Status,
            source.SourceVideoSources.Count, source.SourceVideoSources.Count(link => link.SourceVideo.Status == VideoStatus.Pending),
            source.CurationSuggestions.OrderByDescending(item => item.CreatedAt).Select(item => (decimal?)item.Score).FirstOrDefault(),
            source.LastSyncedAt, source.LastSyncError, source.SuggestedBy == null ? null : source.SuggestedBy.Email, source.SyncRequestedAt, source.LastSyncResult));

    private static IQueryable<VideoRow> VideoRows(IQueryable<SourceVideo> query) =>
        query.Select(video => new VideoRow(video.Id, video.VideoId, video.Title, video.Status, video.ThumbnailUrl, video.PublishedAt, video.ReviewNote,
            video.SourceVideoSources.Select(link => link.Source.Name).ToList(),
            video.LessonContents.Count(content => content.Lesson.Status == LessonStatus.Published)));

    // Videos of one status that came only from this source and that no lesson, question or report points at.
    private static IQueryable<int> OnlyFrom(SafeLearnDbContext db, int sourceId, string status) =>
        db.SourceVideos.Where(video => video.Status == status
                && video.SourceVideoSources.Any(link => link.SourceId == sourceId)
                && video.SourceVideoSources.All(link => link.SourceId == sourceId)
                && !video.LessonContents.Any() && !video.Questions.Any() && !video.ContentReports.Any())
            .Select(video => video.Id);

    // Links first, then the videos, in batches so a big channel stays under SQL Server's parameter limit.
    private static async Task<int> DeleteVideosAsync(SafeLearnDbContext db, List<int> ids, CancellationToken cancellationToken)
    {
        // In one transaction, and the source links go only for the videos really deleted: a video that came into use
        // meanwhile keeps its links (BUG-046).
        var deleted = 0;
        var own = db.Database.CurrentTransaction is null
            ? await db.Database.BeginTransactionAsync(System.Data.IsolationLevel.Serializable, cancellationToken) : null;
        await using var _ = own;
        foreach (var chunk in ids.Chunk(1000))
        {
            var free = await db.SourceVideos.Where(video => chunk.Contains(video.Id)
                && !video.LessonContents.Any() && !video.Questions.Any() && !video.ContentReports.Any()).Select(video => video.Id).ToListAsync(cancellationToken);
            if (free.Count == 0) continue;
            await db.SourceVideoSources.Where(link => free.Contains(link.SourceVideoId)).ExecuteDeleteAsync(cancellationToken);
            deleted += await db.SourceVideos.Where(video => free.Contains(video.Id)).ExecuteDeleteAsync(cancellationToken);
        }
        if (own is not null) await own.CommitAsync(cancellationToken);
        return deleted;
    }

    private static async Task<bool> SaveAsync(SafeLearnDbContext db, CancellationToken cancellationToken)
    {
        try
        {
            await db.SaveChangesAsync(cancellationToken);
            return true;
        }
        catch (DbUpdateException)
        {
            db.ChangeTracker.Clear();
            return false;
        }
    }

    private RedirectToActionResult Refuse(int id, string message)
    {
        TempData["Error"] = message;
        return RedirectToAction(nameof(Details), new { id });
    }

    private RedirectResult RefuseVideo(string target, string message)
    {
        TempData["Error"] = message;
        return Redirect(target);
    }
}
