namespace SafeLearnKids.Web.Models;

public static class CheckpointRules
{
    public const int MaxPerVideo = 8;
    // Two questions closer than this would stop the video again almost at once.
    public const int MinGapSec = 10;
}

// One question placed in a video, as the lesson editor lists it.
public record CheckpointRow(int Id, int AtSec, int QuestionId, string Question, IReadOnlyList<AnswerView> Answers, string? Explanation);

// A published question of the lesson that can be placed in the video.
public record CheckpointQuestionOption(int Id, string Text, bool Placed);

// The page where an admin or a parent places questions in one video part of a lesson.
public class VideoCheckpointEditorViewModel
{
    public int LessonId { get; init; }
    public string LessonTitle { get; init; } = "";
    public int ContentId { get; init; }
    public string? PartTitle { get; init; }
    public string VideoTitle { get; init; } = "";
    // Null when the video is no longer playable (blocked or its source suspended); the page then shows a notice.
    public string? VideoId { get; init; }
    public int? DurationSec { get; init; }
    public IReadOnlyList<CheckpointRow> Checkpoints { get; init; } = [];
    public IReadOnlyList<CheckpointQuestionOption> Questions { get; init; } = [];
    // Where "write a new question" goes: the admin question form or the family lesson's question section.
    public string NewQuestionUrl { get; set; } = "";
    public string BackUrl { get; set; } = "";
    // Form targets, so one shared partial serves both the admin and the parent area.
    public string AddUrl { get; set; } = "";
    public string DeleteUrlPrefix { get; set; } = "";
}

// The question a child answers between two parts of a video. The right answer and the explanations are shown
// only after a wrong answer, together with "try again" and "skip".
public record KidCheckpoint(int CheckpointId, int QuestionId, string Text, IReadOnlyList<KidCheckpointOption> Options, string? Explanation,
    string? KidExplanation = null, string? RightAnswer = null, int AtSec = 0);

// What the child already answered to a checkpoint. Done (right, or skipped after a wrong answer) means the question
// is never asked again, also when the video is watched again.
public record KidCheckpointAnswer(int? SelectedOptionId, string? SelectedText, bool IsCorrect, bool Skipped, int Tries)
{
    public bool Done => IsCorrect || Skipped;
}

public record KidCheckpointOption(int Id, string Text);
