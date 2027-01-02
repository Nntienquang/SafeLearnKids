using System.Text;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using SafeLearnKids.Web.Data;
using SafeLearnKids.Web.Models;
using SafeLearnKids.Web.Models.Entities;

namespace SafeLearnKids.Web.Services;

// Section "Jobs" in configuration.
public class JobOptions
{
    public bool Enabled { get; set; } = true;
    public int IntervalMinutes { get; set; } = 60;
    public int StartDelaySeconds { get; set; } = 20;
    public int MetricDays { get; set; } = 30;
}

// US-47/48: once an hour, records the daily numbers admins see and writes last week's report for every child.
// Each step only fills what is missing, so restarting the app or running two instances does no harm.
public sealed class DailyJobs(IServiceScopeFactory scopes, IOptions<JobOptions> options, AccountEmailQueue mail,
    IOptions<AccountEmailOptions> mailOptions, ILogger<DailyJobs> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (!options.Value.Enabled) return;
        try
        {
            await Task.Delay(TimeSpan.FromSeconds(Math.Max(0, options.Value.StartDelaySeconds)), stoppingToken);
            using var timer = new PeriodicTimer(TimeSpan.FromMinutes(Math.Max(1, options.Value.IntervalMinutes)));
            do
            {
                await RunOnceAsync(stoppingToken);
            }
            while (await timer.WaitForNextTickAsync(stoppingToken));
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { }
    }

    public const int MaxEmailTries = 3;
    private static readonly TimeSpan RetryAfter = TimeSpan.FromMinutes(50);

    public async Task RunOnceAsync(CancellationToken cancellationToken)
    {
        using var scope = scopes.CreateScope();
        if (scope.ServiceProvider.GetService<SafeLearnDbContext>() is not { } db) return;
        try
        {
            await MetricsAsync(db, cancellationToken);
            await WeeklyReportsAsync(db, cancellationToken);
        }
        catch (Exception error) when (error is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
        {
            // Any failure ends this round only; the worker itself keeps running (BUG-024).
            logger.LogWarning(error, "Daily jobs stopped early; they run again at the next interval.");
        }
    }

    // US-48: one row per finished day in dbo.SystemMetricsDaily.
    private async Task MetricsAsync(SafeLearnDbContext db, CancellationToken cancellationToken)
    {
        var today = StudyTimeService.Today;
        var first = today.AddDays(-Math.Max(1, options.Value.MetricDays));
        var done = await db.SystemMetricsDailies.Where(item => item.MetricDate >= first).Select(item => item.MetricDate).ToListAsync(cancellationToken);
        for (var day = first; day < today; day = day.AddDays(1))
        {
            if (done.Contains(day)) continue;
            db.SystemMetricsDailies.Add(await MetricsForAsync(db, day, cancellationToken));
            try
            {
                await db.SaveChangesAsync(cancellationToken);
            }
            catch (DbUpdateException)
            {
                // Another instance recorded the same day.
                db.ChangeTracker.Clear();
            }
        }
    }

    public static async Task<SystemMetricsDaily> MetricsForAsync(SafeLearnDbContext db, DateOnly day, CancellationToken cancellationToken)
    {
        var from = FamilyClock.StartUtc(day);
        var to = FamilyClock.StartUtc(day.AddDays(1));
        return new SystemMetricsDaily
        {
            MetricDate = day,
            ActiveParents = await db.LoginHistories.Where(item => item.Succeeded && item.UserId != null && item.CreatedAt >= from && item.CreatedAt < to)
                .Select(item => item.UserId).Distinct().CountAsync(cancellationToken),
            ActiveChildren = await db.DailyUsages.CountAsync(item => item.UsageDate == day && item.Seconds > 0, cancellationToken),
            TotalMinutes = (await db.DailyUsages.Where(item => item.UsageDate == day).SumAsync(item => (long?)item.Seconds, cancellationToken) ?? 0) / 60,
            LessonsCompleted = await db.LessonActivities.CountAsync(item => item.Status == "Completed" && item.CompletedAt >= from && item.CompletedAt < to, cancellationToken),
            // Reports that were open at the end of that day.
            // Same reports the dashboard counts: private family lessons are the family's own business (BUG-063).
            OpenReports = await db.ContentReports.Where(ReportScope.ForAdmins)
                .CountAsync(item => item.CreatedAt < to && (item.ResolvedAt == null || item.ResolvedAt >= to), cancellationToken),
            NewSources = await db.ContentSources.CountAsync(item => item.CreatedAt >= from && item.CreatedAt < to, cancellationToken)
        };
    }

    // US-47: last week's report for each active child that existed then; the parent is told and, if they want it, emailed.
    private async Task WeeklyReportsAsync(SafeLearnDbContext db, CancellationToken cancellationToken)
    {
        var weekStart = ProgressService.WeekStart(StudyTimeService.Today).AddDays(-7);
        var weekEnd = FamilyClock.StartUtc(weekStart.AddDays(7));
        var pending = await db.ChildProfiles.AsNoTracking()
            .Where(child => child.IsActive && child.CreatedAt < weekEnd && !child.WeeklyReports.Any(report => report.WeekStart == weekStart))
            .OrderBy(child => child.Id)
            .Select(child => new
            {
                child.Id, child.DisplayName, child.ParentId, child.Parent.Email, child.Parent.EmailConfirmed,
                WantsEmail = child.Parent.UserSetting == null || child.Parent.UserSetting.WeeklyEmail
            }).Take(500).ToListAsync(cancellationToken);
        foreach (var child in pending)
        {
            try
            {
                var data = await WeeklyReportService.ComputeAsync(db, child.Id, child.DisplayName, weekStart, cancellationToken);
                // The report, its notification and its place in the email queue are one unit: a failure leaves none of them,
                // so the next round makes the report again with its notice (BUG-024).
                await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken);
                var (report, created) = await WeeklyReportService.SaveAsync(db, child.Id, weekStart, data, cancellationToken);
                if (!created) continue;
                NotificationWriter.Add(db, child.ParentId, "WeeklyReport", $"Báo cáo tuần của {child.DisplayName}", data.Summary, Link(child.Id, weekStart));
                if (child.WantsEmail && child.EmailConfirmed && !string.IsNullOrEmpty(child.Email)) report.EmailAttempts = 0;
                await db.SaveChangesAsync(cancellationToken);
                await transaction.CommitAsync(cancellationToken);
            }
            catch (Exception error) when (error is not OperationCanceledException)
            {
                // One child's failure does not stop the others.
                logger.LogWarning("Weekly report for child {ChildId} failed: {Type}", child.Id, error.GetType().Name);
                db.ChangeTracker.Clear();
            }
        }
        await WeeklyEmailsAsync(db, weekStart, cancellationToken);
    }

    // Sends last week's reports that wait for their email, also those a full queue, a mail error or a restart left behind
    // (QA-29): at most MaxEmailTries times each, never twice within RetryAfter. The notification is not repeated.
    private async Task WeeklyEmailsAsync(SafeLearnDbContext db, DateOnly weekStart, CancellationToken cancellationToken)
    {
        var before = DateTime.UtcNow - RetryAfter;
        var waiting = await db.WeeklyReports.AsNoTracking()
            .Where(item => item.WeekStart == weekStart && item.EmailedAt == null && item.EmailAttempts < MaxEmailTries
                && (item.EmailTriedAt == null || item.EmailTriedAt < before) && item.ChildProfile.IsActive && item.ChildProfile.Parent.EmailConfirmed
                && (item.ChildProfile.Parent.UserSetting == null || item.ChildProfile.Parent.UserSetting.WeeklyEmail))
            .OrderBy(item => item.EmailAttempts).ThenBy(item => item.Id)
            .Select(item => new { item.Id, item.EmailAttempts, item.EmailTriedAt, item.ChildProfileId, item.ChildProfile.DisplayName, item.ChildProfile.Parent.Email })
            .Take(500).ToListAsync(cancellationToken);
        foreach (var report in waiting)
        {
            if (string.IsNullOrEmpty(report.Email)) continue;
            try
            {
                var data = await WeeklyReportService.ComputeAsync(db, report.ChildProfileId, report.DisplayName, weekStart, cancellationToken);
                // Claimed first, so two instances of the app cannot both send it.
                var mine = await db.WeeklyReports.Where(item => item.Id == report.Id && item.EmailAttempts == report.EmailAttempts && item.EmailedAt == null)
                    .ExecuteUpdateAsync(set => set.SetProperty(item => item.EmailAttempts, report.EmailAttempts + 1).SetProperty(item => item.EmailTriedAt, DateTime.UtcNow), cancellationToken);
                if (mine == 0) continue;
                if (mail.TryEnqueueBulk(report.Email, $"SafeLearn Kids · Báo cáo tuần {weekStart:dd/MM} của {report.DisplayName}",
                        Email(report.DisplayName, weekStart, data, Link(report.ChildProfileId, weekStart)), () => MarkEmailedAsync(report.Id))) continue;
                // Not a try: nothing left the app. The rest waits for the next round as well.
                await db.WeeklyReports.Where(item => item.Id == report.Id)
                    .ExecuteUpdateAsync(set => set.SetProperty(item => item.EmailAttempts, report.EmailAttempts).SetProperty(item => item.EmailTriedAt, report.EmailTriedAt), CancellationToken.None);
                logger.LogWarning("The email queue is full; the remaining weekly reports are emailed in a later round.");
                return;
            }
            catch (Exception error) when (error is not OperationCanceledException)
            {
                logger.LogWarning("Weekly email for report {ReportId} failed: {Type}", report.Id, error.GetType().Name);
            }
        }
    }

    private async Task MarkEmailedAsync(int reportId)
    {
        using var scope = scopes.CreateScope();
        await scope.ServiceProvider.GetRequiredService<SafeLearnDbContext>().WeeklyReports.Where(item => item.Id == reportId)
            .ExecuteUpdateAsync(set => set.SetProperty(item => item.EmailedAt, DateTime.UtcNow));
    }

    private static string Link(int childId, DateOnly weekStart) => $"/weekly?child={childId}&week={weekStart:yyyy-MM-dd}";

    private string Email(string name, DateOnly weekStart, WeeklyReportService.WeekData data, string link)
    {
        var text = new StringBuilder();
        text.AppendLine($"Báo cáo tuần {weekStart:dd/MM} - {weekStart.AddDays(6):dd/MM/yyyy} của {name}");
        text.AppendLine();
        text.AppendLine(data.Summary);
        text.AppendLine();
        text.AppendLine($"Thời gian học: {data.Minutes} phút");
        text.AppendLine($"Bài hoàn thành: {data.Lessons}");
        text.AppendLine($"Lượt làm bài tập: {data.Attempts}" + (data.AvgQuiz is { } avg ? $" (trung bình {avg:0.#}%)" : ""));
        text.AppendLine();
        text.AppendLine("Xem chi tiết: " + mailOptions.Value.PublicBaseUrl.TrimEnd('/') + link);
        text.AppendLine("Tắt email này trong Cài đặt của tài khoản.");
        return text.ToString();
    }
}
