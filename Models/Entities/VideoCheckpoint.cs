namespace SafeLearnKids.Web.Models.Entities;

// A multiple-choice question placed at a moment of a lesson's video (table created by Services/SchemaUpdater.cs).
// The child watches the video up to AtSec, answers the question, and only then the rest of the video opens.
// The question itself is one of the lesson's own published questions, so it is written and checked like any other.
public class VideoCheckpoint
{
    public int Id { get; set; }

    public int LessonContentId { get; set; }

    // Seconds from the start of the video.
    public int AtSec { get; set; }

    public int QuestionId { get; set; }

    public DateTime CreatedAt { get; set; }

    public virtual LessonContent LessonContent { get; set; } = null!;

    public virtual Question Question { get; set; } = null!;
}

public partial class LessonContent
{
    public virtual ICollection<VideoCheckpoint> VideoCheckpoints { get; set; } = new List<VideoCheckpoint>();
}
