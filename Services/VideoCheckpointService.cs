using System.Globalization;
using Microsoft.EntityFrameworkCore;
using SafeLearnKids.Web.Data;
using SafeLearnKids.Web.Models;
using SafeLearnKids.Web.Models.Entities;

namespace SafeLearnKids.Web.Services;

// Questions placed at chosen moments of a lesson video, written by hand by an admin (standard lessons) or a parent
// (family lessons). The controllers check who owns the lesson; this class checks the checkpoint itself and builds
// the parts the child sees: video up to the first moment, the question, the next stretch of video, and so on.
public static class VideoCheckpointService
{
    // "90", "1:30" or "1:02:03" → seconds; null when it is not a time.
    public static int? ParseTime(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return null;
        var parts = text.Trim().Split(':');
        if (parts.Length > 3) return null;
        var total = 0;
        for (var i = 0; i < parts.Length; i++)
        {
            if (!int.TryParse(parts[i], NumberStyles.None, CultureInfo.InvariantCulture, out var value)) return null;
            // Minutes and seconds after the first number stay below 60.
            if (i > 0 && value >= 60) return null;
            if (value > 100_000) return null;
            total = total * 60 + value;
        }
        return total;
    }

    public static string Format(int seconds) =>
        seconds >= 3600 ? $"{seconds / 3600}:{seconds / 60 % 60:00}:{seconds % 60:00}" : $"{seconds / 60}:{seconds % 60:00}";

    // A question a child can answer: published, of this lesson, two or more choices and exactly one right one.
    private static IQueryable<Question> Usable(SafeLearnDbContext db, int lessonId) =>
        db.Questions.Where(question => question.LessonId == lessonId && question.Status == QuestionStatus.Published
            && question.QuestionOptions.Count >= 2 && question.QuestionOptions.Count(option => option.IsCorrect) == 1);

    // The caller fills in the form and link URLs of its own area.
    public static async Task<VideoCheckpointEditorViewModel?> EditorAsync(SafeLearnDbContext db, int lessonId, int contentId, CancellationToken cancellationToken)
    {
        var content = await db.LessonContents.AsNoTracking()
            .Where(item => item.Id == contentId && item.LessonId == lessonId && item.ContentKind == "Video" && item.SourceVideo != null)
            .Select(item => new
            {
                item.Title, Lesson = item.Lesson.Title, Video = item.SourceVideo!.Title, item.SourceVideo.VideoId, item.SourceVideo.DurationSec,
                Playable = item.SourceVideo.Status == "Approved" && item.SourceVideo.Platform == "YouTube"
                    && (!item.SourceVideo.SourceVideoSources.Any() || item.SourceVideo.SourceVideoSources.Any(link => link.Source.Status == "Approved"))
            }).FirstOrDefaultAsync(cancellationToken);
        if (content is null) return null;
        var checkpoints = await db.VideoCheckpoints.AsNoTracking().Where(item => item.LessonContentId == contentId).OrderBy(item => item.AtSec)
            .Select(item => new CheckpointRow(item.Id, item.AtSec, item.QuestionId, item.Question.Text,
                item.Question.QuestionOptions.OrderBy(option => option.SortOrder).ThenBy(option => option.Id).Select(option => new AnswerView(option.Text, option.IsCorrect)).ToList(),
                item.Question.Explanation))
            .ToListAsync(cancellationToken);
        var placed = checkpoints.Select(item => item.QuestionId).ToHashSet();
        var questions = await Usable(db, lessonId).AsNoTracking().OrderBy(item => item.Id).Select(item => new { item.Id, item.Text }).ToListAsync(cancellationToken);
        return new VideoCheckpointEditorViewModel
        {
            LessonId = lessonId,
            LessonTitle = content.Lesson,
            ContentId = contentId,
            PartTitle = content.Title,
            VideoTitle = content.Video,
            VideoId = content.Playable && SourceUrl.EmbedId().IsMatch(content.VideoId) ? content.VideoId : null,
            DurationSec = content.DurationSec is > 0 ? content.DurationSec : null,
            Checkpoints = checkpoints,
            Questions = questions.Select(item => new CheckpointQuestionOption(item.Id, item.Text, placed.Contains(item.Id))).ToList()
        };
    }

    // Returns an error to show, or null when the checkpoint was added (the caller saves).
    public static async Task<string?> AddAsync(SafeLearnDbContext db, int lessonId, int contentId, string? time, int? questionId, CancellationToken cancellationToken)
    {
        // Two admins adding at once wait here, so the limit per video and the gap between questions hold (BUG-045).
        using var gate = await KeyedGate.EnterAsync($"video-content:{contentId}", cancellationToken);
        var content = await db.LessonContents.AsNoTracking()
            .Where(item => item.Id == contentId && item.LessonId == lessonId && item.ContentKind == "Video" && item.SourceVideo != null)
            .Select(item => new { item.SourceVideo!.DurationSec }).FirstOrDefaultAsync(cancellationToken);
        if (content is null) return "Không tìm thấy phần video này.";
        if (ParseTime(time) is not { } at || at <= 0) return "Nhập thời điểm dạng phút:giây, ví dụ 1:30.";
        if (content.DurationSec is > 0 and var duration && at >= duration)
            return $"Video chỉ dài {Format(duration)}. Hãy chọn thời điểm trước khi video kết thúc.";
        if (questionId is null) return "Chọn câu hỏi để đặt vào video.";
        if (!await Usable(db, lessonId).AnyAsync(item => item.Id == questionId, cancellationToken))
            return "Câu hỏi này chưa dùng được: cần là câu đã duyệt của bài, có ít nhất 2 lựa chọn và đúng 1 đáp án đúng.";
        var existing = await db.VideoCheckpoints.Where(item => item.LessonContentId == contentId).Select(item => new { item.AtSec, item.QuestionId }).ToListAsync(cancellationToken);
        if (existing.Count >= CheckpointRules.MaxPerVideo) return $"Mỗi video tối đa {CheckpointRules.MaxPerVideo} câu hỏi để bé không bị ngắt quá nhiều.";
        if (existing.Any(item => item.QuestionId == questionId)) return "Câu hỏi này đã được đặt trong video rồi.";
        var near = existing.Where(item => Math.Abs(item.AtSec - at) < CheckpointRules.MinGapSec).Select(item => (int?)item.AtSec).FirstOrDefault();
        if (near is { } nearAt)
            return $"Đã có câu hỏi tại {Format(nearAt)}. Hai câu hỏi cần cách nhau ít nhất {CheckpointRules.MinGapSec} giây.";
        db.VideoCheckpoints.Add(new VideoCheckpoint { LessonContentId = contentId, AtSec = at, QuestionId = questionId.Value, CreatedAt = DateTime.UtcNow });
        return null;
    }

    // Returns false when there is no such checkpoint in this lesson's video (the caller saves).
    public static async Task<bool> RemoveAsync(SafeLearnDbContext db, int lessonId, int contentId, int checkpointId, CancellationToken cancellationToken)
    {
        var checkpoint = await db.VideoCheckpoints.FirstOrDefaultAsync(item => item.Id == checkpointId && item.LessonContentId == contentId
            && item.LessonContent.LessonId == lessonId, cancellationToken);
        if (checkpoint is null) return false;
        db.VideoCheckpoints.Remove(checkpoint);
        return true;
    }

    // Child view: the usable checkpoints of the given video parts, in time order, by content id.
    public static async Task<Dictionary<int, List<(int AtSec, KidCheckpoint Question)>>> ForKidAsync(SafeLearnDbContext db, int lessonId,
        IReadOnlyCollection<int> contentIds, CancellationToken cancellationToken)
    {
        if (contentIds.Count == 0) return [];
        var usable = Usable(db, lessonId);
        var rows = await db.VideoCheckpoints.AsNoTracking()
            .Where(item => contentIds.Contains(item.LessonContentId) && usable.Any(question => question.Id == item.QuestionId))
            .OrderBy(item => item.AtSec)
            .Select(item => new
            {
                item.Id, item.LessonContentId, item.AtSec, item.QuestionId, item.Question.Text,
                item.Question.Explanation, item.Question.KidExplanation,
                Right = item.Question.QuestionOptions.Where(option => option.IsCorrect).Select(option => option.Text).FirstOrDefault(),
                Options = item.Question.QuestionOptions.OrderBy(option => option.SortOrder).ThenBy(option => option.Id)
                    .Select(option => new KidCheckpointOption(option.Id, option.Text)).ToList()
            }).ToListAsync(cancellationToken);
        return rows.GroupBy(row => row.LessonContentId).ToDictionary(group => group.Key,
            group => group.Select(row => (row.AtSec,
                new KidCheckpoint(row.Id, row.QuestionId, row.Text, row.Options, row.Explanation, row.KidExplanation, row.Right, row.AtSec))).ToList());
    }

    // The child's answers to the given checkpoints, by checkpoint id.
    public static async Task<Dictionary<int, KidCheckpointAnswer>> AnswersAsync(SafeLearnDbContext db, int childId, IReadOnlyCollection<int> checkpointIds,
        CancellationToken cancellationToken)
    {
        if (checkpointIds.Count == 0) return [];
        var ids = checkpointIds.Select(id => (int?)id).ToList();
        var rows = await db.CheckpointAnswers.AsNoTracking().Where(item => item.ChildProfileId == childId && ids.Contains(item.VideoCheckpointId))
            .Select(item => new
            {
                item.VideoCheckpointId, item.SelectedOptionId, item.IsCorrect, item.Skipped, item.Tries,
                Text = db.QuestionOptions.Where(option => option.Id == item.SelectedOptionId).Select(option => option.Text).FirstOrDefault()
            }).ToListAsync(cancellationToken);
        return rows.ToDictionary(row => row.VideoCheckpointId!.Value, row => new KidCheckpointAnswer(row.SelectedOptionId, row.Text, row.IsCorrect, row.Skipped, row.Tries));
    }

    // Records one answer of the child (the caller saves). A question already done stays as it was, so a second tab or a
    // replayed form cannot turn a right answer into a wrong one.
    public static async Task RecordAsync(SafeLearnDbContext db, int childId, KidCheckpoint question, int optionId, bool correct, bool skipped,
        CancellationToken cancellationToken)
    {
        var row = await db.CheckpointAnswers.FirstOrDefaultAsync(item => item.ChildProfileId == childId && item.VideoCheckpointId == question.CheckpointId, cancellationToken);
        if (row is null)
        {
            row = new CheckpointAnswer { ChildProfileId = childId, VideoCheckpointId = question.CheckpointId, QuestionId = question.QuestionId };
            db.CheckpointAnswers.Add(row);
        }
        else if (row.Done) return;
        // Skipping repeats the wrong answer already counted, so it is not another try.
        if (!skipped) row.Tries++;
        row.SelectedOptionId = optionId;
        row.IsCorrect = correct;
        row.Skipped = skipped;
        row.AnsweredAt = DateTime.UtcNow;
    }

    // A lesson the child has finished, opened again: each video plays whole, with no stops, and carries the questions
    // that were in it so the page can show what the child answered.
    public static LibraryContent Whole(LibraryContent video, IReadOnlyList<(int AtSec, KidCheckpoint Question)> checkpoints) =>
        checkpoints.Count == 0 ? video : video with { Recap = checkpoints.Select(item => item.Question).ToList() };

    // Video 0 → first moment, question, first moment → second moment, question, ..., last moment → end.
    // A last stretch shorter than a few seconds is dropped so the child does not get an almost empty part.
    public static IEnumerable<LibraryContent> Split(LibraryContent video, IReadOnlyList<(int AtSec, KidCheckpoint Question)> checkpoints, int? durationSec)
    {
        var moments = checkpoints.Where(item => durationSec is not > 0 || item.AtSec < durationSec).ToList();
        if (moments.Count == 0)
        {
            yield return video;
            yield break;
        }
        var tail = durationSec is > 0 && durationSec - moments[^1].AtSec < 3 ? 0 : 1;
        var stretches = moments.Count + tail;
        var name = video.Title ?? "Video";
        var start = 0;
        for (var i = 0; i < moments.Count; i++)
        {
            var end = moments[i].AtSec;
            yield return video with { Title = $"{name} · đoạn {i + 1}/{stretches} ({Format(start)}–{Format(end)})", StartSec = start, EndSec = end };
            yield return new LibraryContent("Checkpoint", "Câu hỏi nhanh", null, null, null, null, Checkpoint: moments[i].Question);
            start = end;
        }
        if (tail == 1)
            yield return video with { Title = $"{name} · đoạn {stretches}/{stretches} ({Format(start)}–hết)", StartSec = start, EndSec = null };
    }
}
