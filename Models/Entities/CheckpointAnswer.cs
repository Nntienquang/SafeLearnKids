namespace SafeLearnKids.Web.Models.Entities;

// What one child answered to one question placed in a video (table created by Services/SchemaUpdater.cs).
// One row per child and checkpoint: a wrong answer updates it (Tries + 1); a right answer or "skip" closes it.
// A closed row means the question is done for good: watching the video again never asks it again.
public class CheckpointAnswer
{
    public long Id { get; set; }

    public int ChildProfileId { get; set; }

    // Null once the question was taken out of the video (or the video removed): the answer stays as the child's history (BUG-017).
    public int? VideoCheckpointId { get; set; }

    // The question has a foreign key (a question with answers cannot be deleted); the option stays a plain value
    // so the answer survives an edit of the question's options.
    public int QuestionId { get; set; }

    public int? SelectedOptionId { get; set; }

    public bool IsCorrect { get; set; }

    // The child went on after a wrong answer and its explanation.
    public bool Skipped { get; set; }

    public int Tries { get; set; }

    public DateTime AnsweredAt { get; set; }

    public bool Done => IsCorrect || Skipped;

    public virtual ChildProfile ChildProfile { get; set; } = null!;

    public virtual VideoCheckpoint? VideoCheckpoint { get; set; }
}
