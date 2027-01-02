using Microsoft.EntityFrameworkCore;
using SafeLearnKids.Web.Data;
using SafeLearnKids.Web.Models;
using SafeLearnKids.Web.Models.Entities;

namespace SafeLearnKids.Web.Services;

// US-38/39: which quizzes a child may take, how an attempt is scored and how a result is shown.
public static class QuizService
{
    // Open to the child: the quiz is published, its lesson is published in an active subject, it has at least one
    // approved question, and either the lesson suits the child's grade and subjects or a parent assigned the quiz or the lesson.
    public static IQueryable<Quiz> Playable(SafeLearnDbContext db, KidInfo kid) =>
        db.Quizzes.AsNoTracking().Where(quiz => quiz.Status == QuestionStatus.Published
            && quiz.Lesson.Status == LessonStatus.Published && quiz.Lesson.Subject.IsActive
            && (quiz.Lesson.OwnerParentId == null || quiz.Lesson.ShareStatus == LessonAccess.Approved || quiz.Lesson.OwnerParentId == kid.ParentId)
            && quiz.QuizQuestions.Any(link => link.Question.Status == QuestionStatus.Published)
            && ((quiz.Lesson.GradeLevelId == kid.GradeLevelId && kid.SubjectIds.Contains(quiz.Lesson.SubjectId))
                || quiz.Assignments.Any(item => item.ChildProfileId == kid.Id && item.Status != AssignmentStatus.Cancelled)
                || quiz.Lesson.Assignments.Any(item => item.ChildProfileId == kid.Id && item.Status != AssignmentStatus.Cancelled)));

    public static IQueryable<KidQuizCard> Cards(IQueryable<Quiz> quizzes, int kidId) =>
        quizzes.OrderBy(quiz => quiz.Lesson.Subject.SortOrder).ThenBy(quiz => quiz.Lesson.SortOrder).ThenBy(quiz => quiz.Id).Select(quiz => new KidQuizCard(
            quiz.Id, quiz.Title, quiz.LessonId, quiz.Lesson.Title, quiz.Lesson.Subject.Code, quiz.Lesson.Subject.Name, quiz.Lesson.Subject.ColorKey,
            quiz.QuizQuestions.Count(link => link.Question.Status == QuestionStatus.Published), quiz.TimeLimitSec,
            quiz.Assignments.Where(item => item.ChildProfileId == kidId && (item.Status == AssignmentStatus.Assigned || item.Status == AssignmentStatus.InProgress))
                .Select(item => item.DueDate).FirstOrDefault(),
            quiz.QuizAttempts.Where(item => item.ChildProfileId == kidId && item.SubmittedAt != null).Max(item => item.ScorePercent),
            quiz.Assignments.Any(item => item.ChildProfileId == kidId && (item.Status == AssignmentStatus.Assigned || item.Status == AssignmentStatus.InProgress)),
            // The latest result: a quiz already done opens it rather than a new attempt (retrying stays a choice on the result page).
            quiz.QuizAttempts.Where(item => item.ChildProfileId == kidId && item.SubmittedAt != null)
                .OrderByDescending(item => item.SubmittedAt).Select(item => (long?)item.Id).FirstOrDefault()));

    // The questions of an attempt in the order the child saw them. The order is fixed per attempt (seeded by its id),
    // so a reload or the result page shows the same order.
    public static async Task<List<QuizQuestionView>> QuestionsAsync(SafeLearnDbContext db, int quizId, long attemptId, bool shuffle, CancellationToken cancellationToken)
    {
        // An attempt with its own list keeps exactly those questions in that order, also one withdrawn since (NEW-02);
        // questions added later are not shown.
        var shown = Shown(await db.QuizAttempts.AsNoTracking().Where(item => item.Id == attemptId).Select(item => item.QuestionIds).FirstOrDefaultAsync(cancellationToken));
        var links = db.QuizQuestions.AsNoTracking().Where(link => link.QuizId == quizId);
        var rows = await (shown is null ? links.Where(link => link.Question.Status == QuestionStatus.Published) : links.Where(link => shown.Contains(link.QuestionId)))
            .OrderBy(link => link.SortOrder).ThenBy(link => link.Id)
            .Select(link => new QuizQuestionView(link.QuestionId, link.Question.Text, link.Question.QuestionType,
                link.Question.QuestionOptions.OrderBy(option => option.SortOrder).ThenBy(option => option.Id).Select(option => new QuizOptionView(option.Id, option.Text)).ToList()))
            .ToListAsync(cancellationToken);
        if (shown is not null) return rows.OrderBy(row => shown.IndexOf(row.Id)).ToList();
        if (!shuffle) return rows;
        var random = new Random((int)(attemptId % int.MaxValue));
        return rows.OrderBy(_ => random.Next()).ToList();
    }

    public static List<int>? Shown(string? questionIds) =>
        string.IsNullOrEmpty(questionIds) ? null
        : questionIds.Split(',', StringSplitOptions.RemoveEmptyEntries).Select(text => int.TryParse(text, out var id) ? id : 0).Where(id => id > 0).ToList();

    // Fixes the questions of a new attempt (after it has its id, which seeds the shuffle).
    public static async Task FixQuestionsAsync(SafeLearnDbContext db, QuizAttempt attempt, bool shuffle, CancellationToken cancellationToken)
    {
        var ids = (await QuestionsAsync(db, attempt.QuizId, attempt.Id, shuffle, cancellationToken)).Select(item => item.Id).ToList();
        attempt.QuestionIds = string.Join(',', ids);
        if (attempt.QuestionIds.Length > 2000) attempt.QuestionIds = null; // far beyond any quiz; the old rules apply
        else
        {
            var points = await db.QuizQuestions.AsNoTracking().Where(link => link.QuizId == attempt.QuizId && ids.Contains(link.QuestionId))
                .ToDictionaryAsync(link => link.QuestionId, link => link.Points, cancellationToken);
            attempt.QuestionPoints = string.Join(',', ids.Select(id => points[id]));
        }
        await db.SaveChangesAsync(cancellationToken);
    }

    // The limit that applies to an attempt: the one fixed when it started, else (older attempts) the quiz's current one.
    public static int? LimitFor(QuizAttempt attempt, int? quizLimit) =>
        attempt.TimeLimitAtStart is { } fixedLimit ? (fixedLimit > 0 ? fixedLimit : null) : quizLimit;

    public static int? SecondsLeft(int? limit, DateTime startedAt) =>
        limit is { } seconds ? Math.Max(0, seconds - (int)(DateTime.UtcNow - startedAt).TotalSeconds) : null;

    // Scores an attempt on the server. Only options that belong to the question count; anything else is unanswered.
    // A question in use keeps its answers: a child answered it, or has it on screen in an attempt not handed in yet.
    // Changing or deleting it then would grade that child on something they never saw (QA-10).
    public static async Task<bool> InUseAsync(SafeLearnDbContext db, int questionId, CancellationToken cancellationToken)
    {
        var mark = "," + questionId + ",";
        return await db.QuizAttemptAnswers.AnyAsync(item => item.QuestionId == questionId, cancellationToken)
            || await db.CheckpointAnswers.AnyAsync(item => item.QuestionId == questionId, cancellationToken)
            || await db.QuizAttempts.AnyAsync(item => item.SubmittedAt == null && item.Quiz.QuizQuestions.Any(link => link.QuestionId == questionId)
                && (item.QuestionIds == null || ("," + item.QuestionIds + ",").Contains(mark)), cancellationToken);
    }

    // Points come from dbo.QuizQuestions so an admin can weight harder questions.
    public static async Task GradeAsync(SafeLearnDbContext db, QuizAttempt attempt, int passPercent, IReadOnlyDictionary<int, int> chosen, bool discard, CancellationToken cancellationToken)
    {
        // The questions the child was shown, all of them and only them (BUG-037): one withdrawn during the attempt still
        // counts, with the points and pass mark it started with, so the result cannot flip (NEW-02).
        var shown = Shown(attempt.QuestionIds);
        var fixedPoints = shown is not null && Shown(attempt.QuestionPoints) is { } values && values.Count == shown.Count
            ? shown.Zip(values).ToDictionary(pair => pair.First, pair => pair.Second) : null;
        var links = db.QuizQuestions.AsNoTracking().Where(link => link.QuizId == attempt.QuizId);
        var questions = await (shown is null ? links.Where(link => link.Question.Status == QuestionStatus.Published) : links.Where(link => shown.Contains(link.QuestionId)))
            .Select(link => new
            {
                link.QuestionId, link.Points,
                Options = link.Question.QuestionOptions.Select(option => new { option.Id, option.IsCorrect }).ToList()
            }).ToListAsync(cancellationToken);
        var now = DateTime.UtcNow;
        int earned = 0, total = 0, correct = 0;
        foreach (var question in questions)
        {
            var points = fixedPoints?.GetValueOrDefault(question.QuestionId, question.Points) ?? question.Points;
            total += points;
            int? selected = !discard && chosen.TryGetValue(question.QuestionId, out var pick) && question.Options.Any(option => option.Id == pick) ? pick : null;
            var right = selected is { } id && question.Options.First(option => option.Id == id).IsCorrect;
            if (right)
            {
                earned += points;
                correct++;
            }
            db.QuizAttemptAnswers.Add(new QuizAttemptAnswer
            {
                AttemptId = attempt.Id, QuizId = attempt.QuizId, QuestionId = question.QuestionId, SelectedOptionId = selected, IsCorrect = right, AnsweredAt = now
            });
        }
        attempt.SubmittedAt = now < attempt.StartedAt ? attempt.StartedAt : now;
        attempt.CorrectCount = correct;
        attempt.TotalCount = questions.Count;
        attempt.ScorePercent = total == 0 ? 0 : Math.Round(earned * 100m / total, 2);
        attempt.Passed = attempt.ScorePercent >= (attempt.PassPercentAtStart ?? passPercent);
    }

    // The full breakdown of a submitted attempt. The caller has already checked who may see it.
    public static async Task<QuizResultViewModel?> ResultAsync(SafeLearnDbContext db, long attemptId, CancellationToken cancellationToken)
    {
        var attempt = await db.QuizAttempts.AsNoTracking().Where(item => item.Id == attemptId && item.SubmittedAt != null).Select(item => new
        {
            item.Id, item.QuizId, item.Quiz.Title, item.Quiz.LessonId, Lesson = item.Quiz.Lesson.Title, PassPercent = item.PassPercentAtStart ?? item.Quiz.PassPercent, TimeLimitSec = item.TimeLimitAtStart != null ? (item.TimeLimitAtStart > 0 ? item.TimeLimitAtStart : null) : item.Quiz.TimeLimitSec, item.Quiz.ShuffleQuestions,
            item.ChildProfileId, Child = item.ChildProfile.DisplayName, item.StartedAt, SubmittedAt = item.SubmittedAt!.Value, item.ScorePercent, item.CorrectCount, item.TotalCount, item.Passed,
            DueDate = item.Assignment != null ? item.Assignment.DueDate : null
        }).FirstOrDefaultAsync(cancellationToken);
        if (attempt is null) return null;
        var answers = await db.QuizAttemptAnswers.AsNoTracking().Where(item => item.AttemptId == attemptId).Select(item => new
        {
            item.QuestionId, item.SelectedOptionId, item.IsCorrect, item.Question.Text, item.Question.Explanation, item.Question.KidExplanation,
            Options = item.Question.QuestionOptions.OrderBy(option => option.SortOrder).ThenBy(option => option.Id).Select(option => new { option.Id, option.Text, option.IsCorrect }).ToList()
        }).ToListAsync(cancellationToken);
        // Same order as the child saw.
        var order = (await QuestionsAsync(db, attempt.QuizId, attempt.Id, attempt.ShuffleQuestions, cancellationToken)).Select(item => item.Id).ToList();
        var sorted = answers.OrderBy(item => order.IndexOf(item.QuestionId) is var index && index >= 0 ? index : int.MaxValue).ToList();
        var submittedDay = DateOnly.FromDateTime(attempt.SubmittedAt.ToFamilyTime());
        return new QuizResultViewModel
        {
            AttemptId = attempt.Id,
            QuizId = attempt.QuizId,
            Title = attempt.Title,
            LessonId = attempt.LessonId,
            LessonTitle = attempt.Lesson,
            ChildName = attempt.Child,
            ChildId = attempt.ChildProfileId,
            Score = attempt.ScorePercent ?? 0,
            Correct = attempt.CorrectCount,
            Total = attempt.TotalCount,
            Passed = attempt.Passed == true,
            PassPercent = attempt.PassPercent,
            SubmittedAt = attempt.SubmittedAt,
            DueDate = attempt.DueDate,
            Late = attempt.DueDate is { } due && submittedDay > due,
            TimedOut = attempt.TimeLimitSec is { } limit && (attempt.SubmittedAt - attempt.StartedAt).TotalSeconds > limit + QuizRules.GraceSeconds,
            Questions = sorted.Select((item, index) => new ResultQuestion(index + 1, item.Text, item.Explanation,
                item.Options.Select(option => new ResultOption(option.Text, option.IsCorrect, option.Id == item.SelectedOptionId)).ToList(),
                item.IsCorrect, item.SelectedOptionId is not null, item.KidExplanation)).ToList()
        };
    }

    public static bool Late(DateOnly? due, DateTime? submittedAt) =>
        due is { } day && submittedAt is { } at && DateOnly.FromDateTime(at.ToFamilyTime()) > day;
}
