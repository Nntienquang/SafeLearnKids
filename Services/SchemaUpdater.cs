using Microsoft.EntityFrameworkCore;
using SafeLearnKids.Web.Data;

namespace SafeLearnKids.Web.Services;

// Additive, re-runnable schema changes made after the database was first created. Runs at startup in SQL mode,
// so a teammate who pulls the code gets the new columns and tables without running scripts by hand.
// Each step only adds what is missing; nothing is dropped or rewritten.
public static class SchemaUpdater
{
    private static readonly string[] Steps =
    [
        // Family lessons and the community library.
        "IF COL_LENGTH(N'dbo.Lessons', N'OwnerParentId') IS NULL ALTER TABLE dbo.Lessons ADD OwnerParentId nvarchar(450) NULL;",
        "IF COL_LENGTH(N'dbo.Lessons', N'ShareStatus') IS NULL ALTER TABLE dbo.Lessons ADD ShareStatus nvarchar(30) NULL;",
        "IF COL_LENGTH(N'dbo.Lessons', N'ShareNote') IS NULL ALTER TABLE dbo.Lessons ADD ShareNote nvarchar(500) NULL;",
        "IF COL_LENGTH(N'dbo.Lessons', N'SharedAt') IS NULL ALTER TABLE dbo.Lessons ADD SharedAt datetime2 NULL;",
        "IF COL_LENGTH(N'dbo.Lessons', N'ShareReviewedAt') IS NULL ALTER TABLE dbo.Lessons ADD ShareReviewedAt datetime2 NULL;",
        """
        IF OBJECT_ID(N'dbo.FK_Lessons_Users_OwnerParentId', N'F') IS NULL
            ALTER TABLE dbo.Lessons ADD CONSTRAINT FK_Lessons_Users_OwnerParentId FOREIGN KEY (OwnerParentId) REFERENCES dbo.Users(Id);
        """,
        """
        IF OBJECT_ID(N'dbo.CK_Lessons_ShareStatus', N'C') IS NULL
            ALTER TABLE dbo.Lessons ADD CONSTRAINT CK_Lessons_ShareStatus CHECK (ShareStatus IS NULL OR (OwnerParentId IS NOT NULL AND ShareStatus IN (N'Pending', N'Approved', N'Rejected')));
        """,
        "IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = N'IX_Lessons_OwnerParentId' AND object_id = OBJECT_ID(N'dbo.Lessons')) CREATE INDEX IX_Lessons_OwnerParentId ON dbo.Lessons(OwnerParentId);",
        // Lesson requests from parents, and "we need this too" votes.
        """
        IF OBJECT_ID(N'dbo.LessonRequests', N'U') IS NULL
        BEGIN
            CREATE TABLE dbo.LessonRequests (
                Id int IDENTITY(1,1) NOT NULL CONSTRAINT PK_LessonRequests PRIMARY KEY,
                ParentId nvarchar(450) NOT NULL CONSTRAINT FK_LessonRequests_Users_ParentId REFERENCES dbo.Users(Id) ON DELETE CASCADE,
                SubjectId int NOT NULL CONSTRAINT FK_LessonRequests_Subjects REFERENCES dbo.Subjects(Id),
                GradeLevelId int NOT NULL CONSTRAINT FK_LessonRequests_GradeLevels REFERENCES dbo.GradeLevels(Id),
                Topic nvarchar(200) NOT NULL,
                Note nvarchar(500) NULL,
                Status nvarchar(30) NOT NULL CONSTRAINT DF_LessonRequests_Status DEFAULT (N'Open')
                    CONSTRAINT CK_LessonRequests_Status CHECK (Status IN (N'Open', N'Planned', N'Done', N'Declined')),
                Reply nvarchar(500) NULL,
                LessonId int NULL CONSTRAINT FK_LessonRequests_Lessons REFERENCES dbo.Lessons(Id) ON DELETE SET NULL,
                HandledById nvarchar(450) NULL CONSTRAINT FK_LessonRequests_Users_HandledById REFERENCES dbo.Users(Id),
                CreatedAt datetime2 NOT NULL CONSTRAINT DF_LessonRequests_CreatedAt DEFAULT (sysutcdatetime()),
                HandledAt datetime2 NULL
            );
            CREATE INDEX IX_LessonRequests_Status_SubjectId_GradeLevelId ON dbo.LessonRequests(Status, SubjectId, GradeLevelId);
        END
        """,
        """
        IF OBJECT_ID(N'dbo.LessonRequestVotes', N'U') IS NULL
            CREATE TABLE dbo.LessonRequestVotes (
                RequestId int NOT NULL CONSTRAINT FK_LessonRequestVotes_LessonRequests REFERENCES dbo.LessonRequests(Id) ON DELETE CASCADE,
                ParentId nvarchar(450) NOT NULL CONSTRAINT FK_LessonRequestVotes_Users REFERENCES dbo.Users(Id),
                CreatedAt datetime2 NOT NULL CONSTRAINT DF_LessonRequestVotes_CreatedAt DEFAULT (sysutcdatetime()),
                CONSTRAINT PK_LessonRequestVotes PRIMARY KEY (RequestId, ParentId)
            );
        """,
        // The parent's "allow search" switch for each child (was kept in the browser only).
        "IF COL_LENGTH(N'dbo.ChildProfiles', N'AllowSearch') IS NULL ALTER TABLE dbo.ChildProfiles ADD AllowSearch bit NOT NULL CONSTRAINT DF_ChildProfiles_AllowSearch DEFAULT (1);",
        // Wrong parent PINs/passwords at the child-mode exit, counted in SQL so a restart does not reset the lock.
        "IF COL_LENGTH(N'dbo.UserSettings', N'PinFailedAttempts') IS NULL ALTER TABLE dbo.UserSettings ADD PinFailedAttempts int NOT NULL CONSTRAINT DF_UserSettings_PinFailedAttempts DEFAULT (0);",
        "IF COL_LENGTH(N'dbo.UserSettings', N'PinLockedUntil') IS NULL ALTER TABLE dbo.UserSettings ADD PinLockedUntil datetime2 NULL;",
        // Background sync of a source: set when an admin asks, cleared when the worker is done; the last outcome in words.
        "IF COL_LENGTH(N'dbo.ContentSources', N'SyncRequestedAt') IS NULL ALTER TABLE dbo.ContentSources ADD SyncRequestedAt datetime2 NULL;",
        "IF COL_LENGTH(N'dbo.ContentSources', N'LastSyncResult') IS NULL ALTER TABLE dbo.ContentSources ADD LastSyncResult nvarchar(300) NULL;",
        // A second, child-friendly explanation of a question ("explain it another way"), written or AI-drafted and saved by an admin.
        // The questions an attempt showed, fixed at its start (BUG-037).
        "IF COL_LENGTH(N'dbo.QuizAttempts', N'QuestionIds') IS NULL ALTER TABLE dbo.QuizAttempts ADD QuestionIds nvarchar(2000) NULL;",
        "IF COL_LENGTH(N'dbo.QuizAttempts', N'TimeLimitAtStart') IS NULL ALTER TABLE dbo.QuizAttempts ADD TimeLimitAtStart int NULL;",
        "IF COL_LENGTH(N'dbo.QuizAttempts', N'QuestionPoints') IS NULL ALTER TABLE dbo.QuizAttempts ADD QuestionPoints nvarchar(2000) NULL;",
        "IF COL_LENGTH(N'dbo.QuizAttempts', N'PassPercentAtStart') IS NULL ALTER TABLE dbo.QuizAttempts ADD PassPercentAtStart int NULL;",
        // Delivery of the weekly email (QA-29).
        "IF COL_LENGTH(N'dbo.WeeklyReports', N'EmailAttempts') IS NULL ALTER TABLE dbo.WeeklyReports ADD EmailAttempts int NULL;",
        "IF COL_LENGTH(N'dbo.WeeklyReports', N'EmailTriedAt') IS NULL ALTER TABLE dbo.WeeklyReports ADD EmailTriedAt datetime2 NULL;",
        // Lesson progress counted in parts (BUG-042).
        "IF COL_LENGTH(N'dbo.LessonActivities', N'PartsCompleted') IS NULL ALTER TABLE dbo.LessonActivities ADD PartsCompleted int NULL;",
        "IF COL_LENGTH(N'dbo.Questions', N'KidExplanation') IS NULL ALTER TABLE dbo.Questions ADD KidExplanation nvarchar(1000) NULL;",
        "IF COL_LENGTH(N'dbo.Questions', N'KidExplanationBy') IS NULL ALTER TABLE dbo.Questions ADD KidExplanationBy nvarchar(100) NULL;",
        // Multiple-choice questions placed at chosen moments of a lesson video; the child answers before the rest of the video opens.
        """
        IF OBJECT_ID(N'dbo.VideoCheckpoints', N'U') IS NULL
        BEGIN
            CREATE TABLE dbo.VideoCheckpoints (
                Id int IDENTITY(1,1) NOT NULL CONSTRAINT PK_VideoCheckpoints PRIMARY KEY,
                LessonContentId int NOT NULL CONSTRAINT FK_VideoCheckpoints_LessonContents REFERENCES dbo.LessonContents(Id) ON DELETE CASCADE,
                AtSec int NOT NULL CONSTRAINT CK_VideoCheckpoints_AtSec CHECK (AtSec > 0),
                QuestionId int NOT NULL CONSTRAINT FK_VideoCheckpoints_Questions REFERENCES dbo.Questions(Id) ON DELETE CASCADE,
                CreatedAt datetime2 NOT NULL CONSTRAINT DF_VideoCheckpoints_CreatedAt DEFAULT (sysutcdatetime())
            );
            CREATE UNIQUE INDEX UX_VideoCheckpoints_LessonContentId_AtSec ON dbo.VideoCheckpoints(LessonContentId, AtSec);
            CREATE INDEX IX_VideoCheckpoints_QuestionId ON dbo.VideoCheckpoints(QuestionId);
        END
        """,
        // What each child answered to each video question, so a question answered once is never asked again.
        """
        IF OBJECT_ID(N'dbo.CheckpointAnswers', N'U') IS NULL
        BEGIN
            CREATE TABLE dbo.CheckpointAnswers (
                Id bigint IDENTITY(1,1) NOT NULL CONSTRAINT PK_CheckpointAnswers PRIMARY KEY,
                ChildProfileId int NOT NULL CONSTRAINT FK_CheckpointAnswers_ChildProfiles REFERENCES dbo.ChildProfiles(Id) ON DELETE CASCADE,
                VideoCheckpointId int NOT NULL CONSTRAINT FK_CheckpointAnswers_VideoCheckpoints REFERENCES dbo.VideoCheckpoints(Id) ON DELETE CASCADE,
                QuestionId int NOT NULL,
                SelectedOptionId int NULL,
                IsCorrect bit NOT NULL CONSTRAINT DF_CheckpointAnswers_IsCorrect DEFAULT (0),
                Skipped bit NOT NULL CONSTRAINT DF_CheckpointAnswers_Skipped DEFAULT (0),
                Tries int NOT NULL CONSTRAINT DF_CheckpointAnswers_Tries DEFAULT (0) CONSTRAINT CK_CheckpointAnswers_Tries CHECK (Tries >= 0),
                AnsweredAt datetime2 NOT NULL CONSTRAINT DF_CheckpointAnswers_AnsweredAt DEFAULT (sysutcdatetime())
            );
            CREATE UNIQUE INDEX UX_CheckpointAnswers_Child_Checkpoint ON dbo.CheckpointAnswers(ChildProfileId, VideoCheckpointId);
            CREATE INDEX IX_CheckpointAnswers_VideoCheckpointId ON dbo.CheckpointAnswers(VideoCheckpointId);
        END
        """,
        // AI for parents: their own encrypted key or credits on the system key, credit packs bought, and every AI use.
        """
        IF OBJECT_ID(N'dbo.ParentAiAccounts', N'U') IS NULL
            CREATE TABLE dbo.ParentAiAccounts (
                ParentId nvarchar(450) NOT NULL CONSTRAINT PK_ParentAiAccounts PRIMARY KEY
                    CONSTRAINT FK_ParentAiAccounts_Users REFERENCES dbo.Users(Id) ON DELETE CASCADE,
                EncryptedKey nvarchar(max) NULL,
                KeyHint nvarchar(8) NULL,
                KeyProvider nvarchar(20) NULL CONSTRAINT CK_ParentAiAccounts_KeyProvider CHECK (KeyProvider IS NULL OR KeyProvider IN (N'Gemini', N'Anthropic')),
                KeySavedAt datetime2 NULL,
                Credits int NOT NULL CONSTRAINT DF_ParentAiAccounts_Credits DEFAULT (0) CONSTRAINT CK_ParentAiAccounts_Credits CHECK (Credits >= 0),
                CreatedAt datetime2 NOT NULL CONSTRAINT DF_ParentAiAccounts_CreatedAt DEFAULT (sysutcdatetime()),
                UpdatedAt datetime2 NOT NULL CONSTRAINT DF_ParentAiAccounts_UpdatedAt DEFAULT (sysutcdatetime())
            );
        """,
        """
        IF OBJECT_ID(N'dbo.AiCreditOrders', N'U') IS NULL
        BEGIN
            CREATE TABLE dbo.AiCreditOrders (
                Id int IDENTITY(1,1) NOT NULL CONSTRAINT PK_AiCreditOrders PRIMARY KEY,
                ParentId nvarchar(450) NOT NULL CONSTRAINT FK_AiCreditOrders_Users REFERENCES dbo.Users(Id) ON DELETE CASCADE,
                PlanCode nvarchar(20) NOT NULL,
                Credits int NOT NULL CONSTRAINT CK_AiCreditOrders_Credits CHECK (Credits > 0),
                AmountVnd int NOT NULL CONSTRAINT CK_AiCreditOrders_AmountVnd CHECK (AmountVnd >= 0),
                Status nvarchar(20) NOT NULL CONSTRAINT CK_AiCreditOrders_Status CHECK (Status IN (N'Pending', N'Paid', N'Cancelled')),
                CreatedAt datetime2 NOT NULL CONSTRAINT DF_AiCreditOrders_CreatedAt DEFAULT (sysutcdatetime()),
                PaidAt datetime2 NULL
            );
            CREATE INDEX IX_AiCreditOrders_ParentId_CreatedAt ON dbo.AiCreditOrders(ParentId, CreatedAt);
        END
        """,
        """
        IF OBJECT_ID(N'dbo.AiUsageLogs', N'U') IS NULL
        BEGIN
            CREATE TABLE dbo.AiUsageLogs (
                Id bigint IDENTITY(1,1) NOT NULL CONSTRAINT PK_AiUsageLogs PRIMARY KEY,
                ParentId nvarchar(450) NOT NULL CONSTRAINT FK_AiUsageLogs_Users REFERENCES dbo.Users(Id) ON DELETE CASCADE,
                Feature nvarchar(40) NOT NULL,
                Source nvarchar(20) NOT NULL CONSTRAINT CK_AiUsageLogs_Source CHECK (Source IN (N'OwnKey', N'Credit', N'Offline')),
                Model nvarchar(100) NULL,
                Succeeded bit NOT NULL,
                CreatedAt datetime2 NOT NULL CONSTRAINT DF_AiUsageLogs_CreatedAt DEFAULT (sysutcdatetime())
            );
            CREATE INDEX IX_AiUsageLogs_ParentId_CreatedAt ON dbo.AiUsageLogs(ParentId, CreatedAt);
        END
        """,
        // Columns and indexes the app relies on that older databases may miss (BUG-048): the avatar column, and indexes
        // that start with the date for the audit and sign-in pages, which filter and sort by it.
        "IF COL_LENGTH(N'dbo.Users', N'AvatarUrl') IS NULL ALTER TABLE dbo.Users ADD AvatarUrl nvarchar(300) NULL;",
        "IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = N'IX_AuditLogs_CreatedAt' AND object_id = OBJECT_ID(N'dbo.AuditLogs')) CREATE INDEX IX_AuditLogs_CreatedAt ON dbo.AuditLogs(CreatedAt DESC) INCLUDE (Action);",
        "IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = N'IX_LoginHistories_CreatedAt' AND object_id = OBJECT_ID(N'dbo.LoginHistories')) CREATE INDEX IX_LoginHistories_CreatedAt ON dbo.LoginHistories(CreatedAt DESC);",
        // A child's answers to video questions are kept when the question is taken out of the video or the video is
        // removed (BUG-017): the link to the checkpoint is cleared instead of the row being deleted.
        """
        IF EXISTS (SELECT 1 FROM sys.columns WHERE object_id = OBJECT_ID(N'dbo.CheckpointAnswers') AND name = N'VideoCheckpointId' AND is_nullable = 0)
        BEGIN
            SET XACT_ABORT ON;
            BEGIN TRANSACTION;
            ALTER TABLE dbo.CheckpointAnswers DROP CONSTRAINT FK_CheckpointAnswers_VideoCheckpoints;
            DROP INDEX UX_CheckpointAnswers_Child_Checkpoint ON dbo.CheckpointAnswers;
            DROP INDEX IX_CheckpointAnswers_VideoCheckpointId ON dbo.CheckpointAnswers;
            ALTER TABLE dbo.CheckpointAnswers ALTER COLUMN VideoCheckpointId int NULL;
            ALTER TABLE dbo.CheckpointAnswers WITH CHECK ADD CONSTRAINT FK_CheckpointAnswers_VideoCheckpoints
                FOREIGN KEY (VideoCheckpointId) REFERENCES dbo.VideoCheckpoints(Id) ON DELETE SET NULL;
            EXEC (N'CREATE UNIQUE INDEX UX_CheckpointAnswers_Child_Checkpoint ON dbo.CheckpointAnswers(ChildProfileId, VideoCheckpointId) WHERE VideoCheckpointId IS NOT NULL;');
            CREATE INDEX IX_CheckpointAnswers_VideoCheckpointId ON dbo.CheckpointAnswers(VideoCheckpointId);
            COMMIT TRANSACTION;
        END
        """,
        // Missing foreign keys (BUG-048). No cascade: the app removes these rows itself, in the right order, and SQL
        // Server refuses a second cascade path to the same table.
        """
        IF OBJECT_ID(N'dbo.FK_UserConsents_ChildProfiles', N'F') IS NULL
        BEGIN
            DELETE c FROM dbo.UserConsents c WHERE c.ChildProfileId IS NOT NULL AND NOT EXISTS (SELECT 1 FROM dbo.ChildProfiles p WHERE p.Id = c.ChildProfileId);
            ALTER TABLE dbo.UserConsents WITH CHECK ADD CONSTRAINT FK_UserConsents_ChildProfiles FOREIGN KEY (ChildProfileId) REFERENCES dbo.ChildProfiles(Id);
        END
        """,
        """
        IF OBJECT_ID(N'dbo.FK_CheckpointAnswers_Questions', N'F') IS NULL
        BEGIN
            DELETE a FROM dbo.CheckpointAnswers a WHERE NOT EXISTS (SELECT 1 FROM dbo.Questions q WHERE q.Id = a.QuestionId);
            ALTER TABLE dbo.CheckpointAnswers WITH CHECK ADD CONSTRAINT FK_CheckpointAnswers_Questions FOREIGN KEY (QuestionId) REFERENCES dbo.Questions(Id);
        END
        """,
        "IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = N'IX_CheckpointAnswers_QuestionId' AND object_id = OBJECT_ID(N'dbo.CheckpointAnswers')) CREATE INDEX IX_CheckpointAnswers_QuestionId ON dbo.CheckpointAnswers(QuestionId);",
        "IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = N'IX_UserConsents_ChildProfileId' AND object_id = OBJECT_ID(N'dbo.UserConsents')) CREATE INDEX IX_UserConsents_ChildProfileId ON dbo.UserConsents(ChildProfileId);",
        "IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = N'IX_AuditLogs_Action_CreatedAt' AND object_id = OBJECT_ID(N'dbo.AuditLogs')) CREATE INDEX IX_AuditLogs_Action_CreatedAt ON dbo.AuditLogs(Action, CreatedAt DESC);"
    ];

    public static async Task RunAsync(SafeLearnDbContext db, ILogger logger, CancellationToken cancellationToken = default)
    {
        // Steps are compile-time constants in this file, never user input, so concatenating them is safe.
        // Two instances starting together take turns, so neither runs a step while the other is half-way (BUG-048).
        await db.Database.OpenConnectionAsync(cancellationToken);
        try
        {
            await db.Database.ExecuteSqlRawAsync(
                "DECLARE @result int; EXEC @result = sp_getapplock @Resource = N'SafeLearnKids.SchemaUpdater', @LockMode = N'Exclusive', @LockOwner = N'Session', @LockTimeout = 120000; "
                + "IF @result < 0 THROW 50001, N'Schema update lock not granted.', 1;", cancellationToken);
#pragma warning disable EF1003
            foreach (var step in Steps)
                await db.Database.ExecuteSqlRawAsync("SET QUOTED_IDENTIFIER ON; SET ANSI_NULLS ON; " + step, cancellationToken);
#pragma warning restore EF1003
        }
        finally
        {
            try
            {
                await db.Database.ExecuteSqlRawAsync("IF APPLOCK_MODE(N'public', N'SafeLearnKids.SchemaUpdater', N'Session') <> N'NoLock' EXEC sp_releaseapplock @Resource = N'SafeLearnKids.SchemaUpdater', @LockOwner = N'Session';", CancellationToken.None);
            }
            finally
            {
                await db.Database.CloseConnectionAsync();
            }
        }
        logger.LogInformation("Database schema is up to date (family lessons, community library, lesson requests, search switch, PIN lock, background sync, kid explanations, video checkpoints, parent AI).");
    }
}
