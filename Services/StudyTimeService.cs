using Microsoft.EntityFrameworkCore;
using SafeLearnKids.Web.Data;
using SafeLearnKids.Web.Models;
using SafeLearnKids.Web.Models.Entities;

namespace SafeLearnKids.Web.Services;

// The server's clock for child mode (US-30 to US-32). Days and study windows use the server's local time.
public static class StudyTimeService
{
    public const int DefaultDailyMinutes = 60;
    public const int MaxReportSeconds = 60;
    private static readonly TimeSpan SessionGap = TimeSpan.FromMinutes(5);
    // Slack for network delay between two reports.
    private const int ElapsedSlackSeconds = 2;

    public static DateOnly Today => DateOnly.FromDateTime(FamilyClock.Now);

    // dbo.TimeLimitOverrides.Weekday: 1 = Monday ... 7 = Sunday.
    public static int Weekday(DateOnly day) => ((int)day.DayOfWeek + 6) % 7 + 1;

    public static async Task<TimeStatus> StatusAsync(SafeLearnDbContext db, int childId, CancellationToken cancellationToken)
    {
        var today = Today;
        var weekday = Weekday(today);
        var policy = await db.TimeLimitPolicies.AsNoTracking().Where(item => item.ChildProfileId == childId).Select(item => new
        {
            item.DailyMinutes, item.StudyStart, item.StudyEnd, item.BreakEveryMinutes,
            Override = item.TimeLimitOverrides.Where(day => day.Weekday == weekday).Select(day => (int?)day.Minutes).FirstOrDefault()
        }).FirstOrDefaultAsync(cancellationToken);
        var limit = policy?.Override ?? policy?.DailyMinutes ?? DefaultDailyMinutes;
        var extra = await db.TimeExtensionRequests.Where(item => item.ChildProfileId == childId && item.ForDate == today && item.Status == RequestStatus.Approved)
            .SumAsync(item => item.GrantedMinutes ?? 0, cancellationToken);
        var used = await db.DailyUsages.Where(item => item.ChildProfileId == childId && item.UsageDate == today)
            .Select(item => item.Seconds).FirstOrDefaultAsync(cancellationToken);
        var now = TimeOnly.FromDateTime(FamilyClock.Now);
        string? blocked = null;
        var outside = policy?.StudyStart is { } start && policy.StudyEnd is { } end && !InWindow(now, start, end);
        if (outside)
            blocked = $"Bây giờ ngoài giờ học. Con được học từ {policy!.StudyStart:HH\\:mm} đến {policy.StudyEnd:HH\\:mm}.";
        else if (used >= (limit + extra) * 60)
            blocked = limit + extra == 0 ? "Hôm nay là ngày nghỉ học." : "Con đã học hết giờ của hôm nay.";
        return new TimeStatus(limit, extra, used, policy?.StudyStart, policy?.StudyEnd, policy?.BreakEveryMinutes, blocked) { OutsideWindow = outside };
    }

    // Adds reported study time to today's usage and the open session. The page's number is only an upper bound: a report
    // never counts more than the real time since the child's previous report (plus a little slack), so fast or parallel
    // requests and two open tabs cannot inflate study time. Returns whether a break reminder is due and the seconds counted.
    public static async Task<(bool BreakDue, int Counted)> AddAsync(SafeLearnDbContext db, int childId, int seconds, CancellationToken cancellationToken)
    {
        // One report at a time per child, so parallel requests (or two open tabs) cannot all count the same minute.
        using var gate = await KeyedGate.EnterAsync($"time:{childId}", cancellationToken);
        // Once the day's minutes are used up (or outside the study window) nothing more is counted, and the last report
        // never goes past the limit: a late report would otherwise eat into extra minutes a parent grants later (FIX-04).
        var status = await StatusAsync(db, childId, cancellationToken);
        seconds = status.Allowed ? Math.Min(seconds, status.RemainingSeconds) : 0;
        if (seconds <= 0) return (false, 0);
        return await AddLockedAsync(db, childId, seconds, cancellationToken);
    }

    private static async Task<(bool BreakDue, int Counted)> AddLockedAsync(SafeLearnDbContext db, int childId, int seconds, CancellationToken cancellationToken)
    {
        seconds = Math.Clamp(seconds, 0, MaxReportSeconds);
        var today = Today;
        var now = DateTime.UtcNow;
        // The previous report counts even when its session has ended, so a new session does not start with free seconds.
        var last = await db.LearningSessions.Where(item => item.ChildProfileId == childId)
            .OrderByDescending(item => item.LastHeartbeatAt).ThenByDescending(item => item.Id).FirstOrDefaultAsync(cancellationToken);
        var heartbeat = now;
        if (last is not null)
        {
            // Seconds counted ahead of the clock (the slack) move LastHeartbeatAt ahead too, so the next report pays them
            // back: the slack is given once, not once per report (FIX-04). A server clock set back starts again from now.
            var since = last.LastHeartbeatAt > now.AddSeconds(ElapsedSlackSeconds + 1) ? now : last.LastHeartbeatAt;
            seconds = (int)Math.Min(seconds, Math.Floor((now - since).TotalSeconds) + ElapsedSlackSeconds);
            if (seconds <= 0) return (false, 0);
            if (since.AddSeconds(seconds) > now) heartbeat = since.AddSeconds(seconds);
        }
        var session = last is { EndedAt: null } ? last : null;
        if (session is not null && now - session.LastHeartbeatAt > SessionGap)
        {
            // A long silence means the child left; that session ends where it last reported.
            session.EndedAt = session.LastHeartbeatAt;
            session.EndReason = "Timeout";
            session = null;
        }
        if (session is null)
        {
            session = new LearningSession { ChildProfileId = childId, StartedAt = now, LastHeartbeatAt = heartbeat };
            db.LearningSessions.Add(session);
        }
        var usage = await db.DailyUsages.FirstOrDefaultAsync(item => item.ChildProfileId == childId && item.UsageDate == today, cancellationToken);
        if (usage is null) db.DailyUsages.Add(new DailyUsage { ChildProfileId = childId, UsageDate = today, Seconds = seconds });
        else usage.Seconds += seconds;

        var before = session.ActiveSeconds;
        session.ActiveSeconds += seconds;
        session.LastHeartbeatAt = heartbeat;
        var breakEvery = await db.TimeLimitPolicies.Where(item => item.ChildProfileId == childId).Select(item => item.BreakEveryMinutes).FirstOrDefaultAsync(cancellationToken);
        try
        {
            await db.SaveChangesAsync(cancellationToken);
        }
        catch (DbUpdateException) when (db.ChangeTracker.Entries<DailyUsage>().Any(entry => entry.State == EntityState.Added))
        {
            // Another server instance created today's usage row first: keep the session, count this report on that row.
            foreach (var entry in db.ChangeTracker.Entries<DailyUsage>().Where(entry => entry.State == EntityState.Added).ToList()) entry.State = EntityState.Detached;
            await db.SaveChangesAsync(cancellationToken);
            await db.DailyUsages.Where(item => item.ChildProfileId == childId && item.UsageDate == today)
                .ExecuteUpdateAsync(setters => setters.SetProperty(item => item.Seconds, item => item.Seconds + seconds), cancellationToken);
        }
        var due = breakEvery is > 0 && before / (breakEvery.Value * 60) < session.ActiveSeconds / (breakEvery.Value * 60);
        return (due, seconds);
    }

    public static async Task EndSessionAsync(SafeLearnDbContext db, int childId, string reason, CancellationToken cancellationToken) =>
        await db.LearningSessions.Where(item => item.ChildProfileId == childId && item.EndedAt == null)
            .ExecuteUpdateAsync(setters => setters.SetProperty(item => item.EndedAt, item => item.LastHeartbeatAt).SetProperty(item => item.EndReason, reason), cancellationToken);

    // Requests left pending from earlier days can no longer be granted.
    public static async Task ExpireAsync(SafeLearnDbContext db, CancellationToken cancellationToken)
    {
        var today = Today;
        await db.TimeExtensionRequests.Where(item => item.Status == RequestStatus.Pending && item.ForDate < today)
            .ExecuteUpdateAsync(setters => setters.SetProperty(item => item.Status, RequestStatus.Expired), cancellationToken);
    }

    private static bool InWindow(TimeOnly now, TimeOnly start, TimeOnly end) =>
        start <= end ? now >= start && now < end : now >= start || now < end;
}
