namespace SafeLearnKids.Web.Models.Entities;

// Columns added after the scaffold; created by Services/SchemaUpdater.cs. Kept here so re-scaffolding does not drop them.

public partial class ChildProfile
{
    // The parent's switch: when false the child's search page is closed (checked on the server).
    public bool AllowSearch { get; set; } = true;
}

public partial class UserSetting
{
    // Wrong PINs or passwords at the child-mode exit; five in a row lock the exit until PinLockedUntil.
    public int PinFailedAttempts { get; set; }

    public DateTime? PinLockedUntil { get; set; }
}

public partial class ContentSource
{
    // Set when an admin asks for a sync, cleared by the background worker when it is done.
    public DateTime? SyncRequestedAt { get; set; }

    // The last outcome in words, for example "12 video, 3 mới chờ duyệt".
    public string? LastSyncResult { get; set; }
}

public partial class LessonActivity
{
    // How many parts of the lesson the child has finished, counted in parts, not percent. A part added or removed
    // later then cannot make the child skip or repeat one, and a lesson of many parts never sticks (BUG-042).
    // Null on rows from before this column: the part count is then read back from ProgressPercent.
    public int? PartsCompleted { get; set; }
}

public partial class QuizAttempt
{
    // The questions the child was shown, in that order (comma-separated ids), fixed when the attempt starts. Grading and
    // the result page use this list, so a quiz edited during an attempt cannot score questions the child never saw (BUG-037).
    public string? QuestionIds { get; set; }

    // The time limit when the attempt started (0 = none), so a limit changed during the attempt does not cut the
    // child's time short or grade it as late (BUG-037). Null on attempts from before this column: the quiz's limit applies.
    public int? TimeLimitAtStart { get; set; }

    // The points of each question in QuestionIds (same order) and the pass mark when the attempt started, so a question
    // withdrawn or a mark changed during the attempt does not change its score (NEW-02). Null on older attempts.
    public string? QuestionPoints { get; set; }

    public int? PassPercentAtStart { get; set; }
}

public partial class WeeklyReport
{
    // Email of this report: null = not wanted, otherwise how often it was handed to the mail queue. EmailedAt is set only
    // after the mail service accepted it (QA-29).
    public int? EmailAttempts { get; set; }

    public DateTime? EmailTriedAt { get; set; }
}

public partial class Question
{
    // "Explain it another way": a second, child-friendly explanation saved by an admin (hand-written or drafted by AI).
    public string? KidExplanation { get; set; }

    // "admin" when written by hand, otherwise the AI model that drafted it.
    public string? KidExplanationBy { get; set; }
}
