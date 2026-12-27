namespace SafeLearnKids.Web.Models;

public record AiPlan(string Code, string Name, int Credits, int AmountVnd)
{
    public string Price => AmountVnd.ToString("#,0", System.Globalization.CultureInfo.GetCultureInfo("vi-VN")) + " đ";
}

public static class AiPlans
{
    // Every parent gets a few uses of the system key to try the AI before choosing a key or a pack.
    public const int FreeCredits = 5;

    public static readonly AiPlan[] All =
    [
        new("P20", "Gói nhỏ", 20, 19_000),
        new("P100", "Gói gia đình", 100, 79_000),
        new("P300", "Gói nhiều con", 300, 199_000)
    ];

    public static AiPlan? Find(string? code) => All.FirstOrDefault(plan => plan.Code == code);
}

public static class AiOrderStatus
{
    public const string Pending = "Pending";
    public const string Paid = "Paid";
    public const string Cancelled = "Cancelled";

    public static string Label(string status) => status switch
    {
        Pending => "Chờ thanh toán",
        Paid => "Đã thanh toán",
        Cancelled => "Đã hủy",
        _ => status
    };
}

public static class AiSource
{
    public const string OwnKey = "OwnKey";
    public const string Credit = "Credit";
    public const string Offline = "Offline";
    // The parent saved a key that can no longer be decrypted (server keys changed): no credit is spent in its place.
    public const string KeyUnreadable = "KeyUnreadable";

    public static string Label(string source) => source switch
    {
        OwnKey => "Key riêng",
        Credit => "Lượt của gói",
        Offline => "Bộ gợi ý cục bộ (không dùng AI)",
        KeyUnreadable => "Key riêng không đọc được",
        _ => source
    };
}

public record AiOrderRow(int Id, string PlanCode, int Credits, int AmountVnd, string Status, DateTime CreatedAt, DateTime? PaidAt)
{
    public string Plan => AiPlans.Find(PlanCode)?.Name ?? PlanCode;
}

public record AiUsageRow(string Feature, string Source, string? Model, bool Succeeded, DateTime CreatedAt);

public class ParentAiViewModel
{
    public string? KeyHint { get; init; }
    public string? KeyProvider { get; init; }
    public DateTime? KeySavedAt { get; init; }
    // A saved key that can no longer be decrypted (the server's data-protection keys changed); the parent enters it again.
    public bool KeyUnreadable { get; init; }
    public int Credits { get; init; }
    // Packs are sold only when the system has its own AI key to spend them on and the checkout is switched on.
    public bool SellingOpen { get; init; }
    public IReadOnlyList<AiOrderRow> Orders { get; init; } = [];
    public IReadOnlyList<AiUsageRow> Usage { get; init; } = [];
    public PageInfo OrderPages { get; init; } = Paging.Of(0, 1);
    public PageInfo UsagePages { get; init; } = Paging.Of(0, 1);
    public bool HasKey => KeyHint is not null;
}

// The AI a parent's request will use: their own key, one reserved credit on the system key, or nothing (offline).
public record AiUse(Services.AiOptions? Settings, string Source)
{
    public bool UsesAi => Settings is not null;
}
