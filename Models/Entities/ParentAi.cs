namespace SafeLearnKids.Web.Models.Entities;

// AI for parents (tables created by Services/SchemaUpdater.cs). A parent either brings their own API key
// (Gemini or Anthropic, kept encrypted) or uses the system key with credits: a few free ones, then bought packs.

public class ParentAiAccount
{
    public string ParentId { get; set; } = null!;

    // The parent's own key, encrypted with ASP.NET Core Data Protection; never shown again in full.
    public string? EncryptedKey { get; set; }

    // The last 4 characters, so the parent can tell which key is saved.
    public string? KeyHint { get; set; }

    // "Gemini" or "Anthropic", from the key's shape.
    public string? KeyProvider { get; set; }

    public DateTime? KeySavedAt { get; set; }

    // Uses of the system key left (free credits plus bought packs).
    public int Credits { get; set; }

    public DateTime CreatedAt { get; set; }

    public DateTime UpdatedAt { get; set; }

    public virtual User Parent { get; set; } = null!;
}

public class AiCreditOrder
{
    public int Id { get; set; }

    public string ParentId { get; set; } = null!;

    public string PlanCode { get; set; } = null!;

    public int Credits { get; set; }

    public int AmountVnd { get; set; }

    // Pending, Paid or Cancelled.
    public string Status { get; set; } = null!;

    public DateTime CreatedAt { get; set; }

    public DateTime? PaidAt { get; set; }

    public virtual User Parent { get; set; } = null!;
}

public class AiUsageLog
{
    public long Id { get; set; }

    public string ParentId { get; set; } = null!;

    // What the AI was used for, for example "QuestionSuggest".
    public string Feature { get; set; } = null!;

    // OwnKey, Credit or Offline.
    public string Source { get; set; } = null!;

    public string? Model { get; set; }

    public bool Succeeded { get; set; }

    public DateTime CreatedAt { get; set; }

    public virtual User Parent { get; set; } = null!;
}
