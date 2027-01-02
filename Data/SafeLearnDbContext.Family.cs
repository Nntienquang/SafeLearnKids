using Microsoft.EntityFrameworkCore;
using SafeLearnKids.Web.Models.Entities;

namespace SafeLearnKids.Web.Data;

// Mapping for family lessons, the community library and lesson requests. Kept out of the scaffolded file
// so re-scaffolding does not drop it; the columns and tables come from Services/SchemaUpdater.cs.
public partial class SafeLearnDbContext
{
    public virtual DbSet<LessonRequest> LessonRequests { get; set; }

    public virtual DbSet<LessonRequestVote> LessonRequestVotes { get; set; }

    public virtual DbSet<VideoCheckpoint> VideoCheckpoints { get; set; }

    public virtual DbSet<CheckpointAnswer> CheckpointAnswers { get; set; }

    public virtual DbSet<ParentAiAccount> ParentAiAccounts { get; set; }

    public virtual DbSet<AiCreditOrder> AiCreditOrders { get; set; }

    public virtual DbSet<AiUsageLog> AiUsageLogs { get; set; }

    partial void OnModelCreatingPartial(ModelBuilder modelBuilder)
    {
        // AI for parents: own key or credits (see Services/ParentAiService.cs).
        modelBuilder.Entity<ParentAiAccount>(entity =>
        {
            entity.ToTable("ParentAiAccounts");
            entity.HasKey(e => e.ParentId);
            entity.Property(e => e.KeyHint).HasMaxLength(8);
            entity.Property(e => e.KeyProvider).HasMaxLength(20);
            entity.Property(e => e.CreatedAt).HasDefaultValueSql("(sysutcdatetime())");
            entity.Property(e => e.UpdatedAt).HasDefaultValueSql("(sysutcdatetime())");
            entity.HasOne(d => d.Parent).WithOne().HasForeignKey<ParentAiAccount>(d => d.ParentId).OnDelete(DeleteBehavior.Cascade);
        });
        modelBuilder.Entity<AiCreditOrder>(entity =>
        {
            entity.ToTable("AiCreditOrders");
            entity.Property(e => e.PlanCode).HasMaxLength(20);
            entity.Property(e => e.Status).HasMaxLength(20);
            entity.Property(e => e.CreatedAt).HasDefaultValueSql("(sysutcdatetime())");
            entity.HasIndex(e => new { e.ParentId, e.CreatedAt }, "IX_AiCreditOrders_ParentId_CreatedAt");
            entity.HasOne(d => d.Parent).WithMany().HasForeignKey(d => d.ParentId).OnDelete(DeleteBehavior.Cascade);
        });
        modelBuilder.Entity<AiUsageLog>(entity =>
        {
            entity.ToTable("AiUsageLogs");
            entity.Property(e => e.Feature).HasMaxLength(40);
            entity.Property(e => e.Source).HasMaxLength(20);
            entity.Property(e => e.Model).HasMaxLength(100);
            entity.Property(e => e.CreatedAt).HasDefaultValueSql("(sysutcdatetime())");
            entity.HasIndex(e => new { e.ParentId, e.CreatedAt }, "IX_AiUsageLogs_ParentId_CreatedAt");
            entity.HasOne(d => d.Parent).WithMany().HasForeignKey(d => d.ParentId).OnDelete(DeleteBehavior.Cascade);
        });

        // Removing the video part or the question removes its checkpoints too (ON DELETE CASCADE in SQL).
        modelBuilder.Entity<VideoCheckpoint>(entity =>
        {
            entity.ToTable("VideoCheckpoints");
            entity.HasIndex(e => new { e.LessonContentId, e.AtSec }, "UX_VideoCheckpoints_LessonContentId_AtSec").IsUnique();
            entity.HasIndex(e => e.QuestionId, "IX_VideoCheckpoints_QuestionId");
            entity.Property(e => e.CreatedAt).HasDefaultValueSql("(sysutcdatetime())");
            entity.HasOne(d => d.LessonContent).WithMany(p => p.VideoCheckpoints).HasForeignKey(d => d.LessonContentId).OnDelete(DeleteBehavior.Cascade);
            entity.HasOne(d => d.Question).WithMany().HasForeignKey(d => d.QuestionId).OnDelete(DeleteBehavior.Cascade);
        });

        modelBuilder.Entity<CheckpointAnswer>(entity =>
        {
            entity.ToTable("CheckpointAnswers");
            entity.HasIndex(e => new { e.ChildProfileId, e.VideoCheckpointId }, "UX_CheckpointAnswers_Child_Checkpoint").IsUnique().HasFilter("[VideoCheckpointId] IS NOT NULL");
            entity.HasIndex(e => e.VideoCheckpointId, "IX_CheckpointAnswers_VideoCheckpointId");
            entity.HasIndex(e => e.QuestionId, "IX_CheckpointAnswers_QuestionId");
            entity.Ignore(e => e.Done);
            entity.HasOne(d => d.ChildProfile).WithMany().HasForeignKey(d => d.ChildProfileId).OnDelete(DeleteBehavior.Cascade);
            entity.HasOne(d => d.VideoCheckpoint).WithMany().HasForeignKey(d => d.VideoCheckpointId).OnDelete(DeleteBehavior.SetNull);
            entity.HasOne<Question>().WithMany().HasForeignKey(d => d.QuestionId).OnDelete(DeleteBehavior.NoAction);
        });

        modelBuilder.Entity<Lesson>(entity =>
        {
            entity.Property(e => e.ShareStatus).HasMaxLength(30);
            entity.Property(e => e.ShareNote).HasMaxLength(500);
            entity.HasIndex(e => e.OwnerParentId, "IX_Lessons_OwnerParentId");
            entity.HasOne(d => d.OwnerParent).WithMany().HasForeignKey(d => d.OwnerParentId).OnDelete(DeleteBehavior.ClientSetNull);
        });

        modelBuilder.Entity<LessonRequest>(entity =>
        {
            entity.ToTable("LessonRequests");
            entity.Property(e => e.Topic).HasMaxLength(200);
            entity.Property(e => e.Note).HasMaxLength(500);
            entity.Property(e => e.Reply).HasMaxLength(500);
            entity.Property(e => e.Status).HasMaxLength(30);
            entity.Property(e => e.CreatedAt).HasDefaultValueSql("(sysutcdatetime())");
            entity.HasIndex(e => new { e.Status, e.SubjectId, e.GradeLevelId }, "IX_LessonRequests_Status_SubjectId_GradeLevelId");
            entity.HasOne(d => d.Parent).WithMany().HasForeignKey(d => d.ParentId);
            entity.HasOne(d => d.Subject).WithMany().HasForeignKey(d => d.SubjectId).OnDelete(DeleteBehavior.ClientSetNull);
            entity.HasOne(d => d.GradeLevel).WithMany().HasForeignKey(d => d.GradeLevelId).OnDelete(DeleteBehavior.ClientSetNull);
            entity.HasOne(d => d.Lesson).WithMany().HasForeignKey(d => d.LessonId).OnDelete(DeleteBehavior.SetNull);
            // The admin who answered the request (BUG-048).
            entity.HasOne<User>().WithMany().HasForeignKey(d => d.HandledById).OnDelete(DeleteBehavior.ClientSetNull);
        });

        modelBuilder.Entity<LessonRequestVote>(entity =>
        {
            entity.ToTable("LessonRequestVotes");
            entity.HasKey(e => new { e.RequestId, e.ParentId });
            entity.Property(e => e.CreatedAt).HasDefaultValueSql("(sysutcdatetime())");
            entity.HasOne(d => d.Request).WithMany(p => p.Votes).HasForeignKey(d => d.RequestId);
            entity.HasOne<User>().WithMany().HasForeignKey(d => d.ParentId).OnDelete(DeleteBehavior.NoAction);
        });

        // A consent given for one child: EF deletes the consent before the child (BUG-048).
        modelBuilder.Entity<UserConsent>(entity =>
        {
            entity.HasIndex(e => e.ChildProfileId, "IX_UserConsents_ChildProfileId");
            entity.HasOne<ChildProfile>().WithMany().HasForeignKey(d => d.ChildProfileId).OnDelete(DeleteBehavior.ClientCascade);
        });
    }
}
