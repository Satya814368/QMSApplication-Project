
using Microsoft.EntityFrameworkCore;

namespace QMSApplication.Models
{
    public class QMSPortalDbContext : DbContext
    {
        public QMSPortalDbContext(
            DbContextOptions<QMSPortalDbContext> options)
            : base(options)
        {
        }

        public DbSet<MDEntity> MDRecords { get; set; } = null!;
        public DbSet<MDAuditLog> MDAuditLogs { get; set; } = null!;
        public DbSet<GuidelineReadStatus> GuidelineReadStatuses { get; set; } = null!;
        public DbSet<Guideline> Guidelines { get; set; } = null!;
        public DbSet<Notification> Notifications { get; set; } = null!;
        public DbSet<NotificationUserStatus> NotificationUserStatuses { get; set; } = null!;
        public DbSet<PortalUser> PortalUsers { get; set; } = null!;
        public DbSet<ImportBatch> ImportBatches { get; set; } = null!;
        public DbSet<ImportException> ImportExceptions { get; set; } = null!;
        public DbSet<DeliverableTask> DeliverableTasks { get; set; } = null!;
        public DbSet<DeliverableTarget> DeliverableTargets { get; set; } = null!;
        public DbSet<TargetProgressStep> TargetProgressSteps { get; set; } = null!;
        public DbSet<ApplicationAuditEvent> ApplicationAuditEvents { get; set; } = null!;
        public DbSet<Department> Departments { get; set; } = null!;
        public DbSet<UserPreference> UserPreferences { get; set; } = null!;
        public DbSet<WorkspaceSetting> WorkspaceSettings { get; set; } = null!;
        public DbSet<SettingsAuditEvent> SettingsAuditEvents { get; set; } = null!;
        public DbSet<TimeEntry> TimeEntries { get; set; } = null!;
        public DbSet<TimeEntryAudit> TimeEntryAudits { get; set; } = null!;

        // Password reset and email OTP
        public DbSet<PasswordResetRequest> PasswordResetRequests { get; set; } = null!;
        public DbSet<RegistrationChallenge> RegistrationChallenges { get; set; } = null!;
        public DbSet<PasswordRecoveryChallenge> PasswordRecoveryChallenges { get; set; } = null!;

        protected override void OnModelCreating(ModelBuilder modelBuilder)
        {
            base.OnModelCreating(modelBuilder);

            modelBuilder.Entity<UserPreference>(b => {
                b.HasIndex(x => x.UserId).IsUnique();
                b.HasOne(x => x.User).WithMany().HasForeignKey(x => x.UserId).OnDelete(DeleteBehavior.Cascade);
            });
            modelBuilder.Entity<SettingsAuditEvent>().HasIndex(x => x.AtUtc);

            // Timesheets: task timers and manager-entered meetings.
            modelBuilder.Entity<TimeEntry>(b =>
            {
                b.HasIndex(x => new { x.UserId, x.StartUtc });
                b.HasIndex(x => x.TargetId);
                b.HasOne(x => x.User).WithMany().HasForeignKey(x => x.UserId)
                    .OnDelete(DeleteBehavior.Restrict);
                b.HasOne(x => x.Target).WithMany().HasForeignKey(x => x.TargetId)
                    .OnDelete(DeleteBehavior.Restrict);
            });
            modelBuilder.Entity<TimeEntryAudit>(b =>
            {
                b.HasIndex(x => x.EntryId);
            });

            // Forgot Password OTP
            modelBuilder.Entity<PasswordRecoveryChallenge>(b =>
            {
                b.Property(x => x.Version).IsConcurrencyToken();
                b.Property(x => x.Id).ValueGeneratedNever();
                b.HasIndex(x => new { x.UserId, x.CreatedAtUtc });
                b.HasIndex(x => x.LastSentAtUtc);

                b.HasOne<PortalUser>()
                    .WithMany()
                    .HasForeignKey(x => x.UserId)
                    .OnDelete(DeleteBehavior.Restrict);
            });

            // Guidelines
            modelBuilder.Entity<Guideline>(b =>
            {
                b.Property(x => x.Version).IsConcurrencyToken();
                b.Property(x => x.TargetRoles).HasDefaultValue(31);
                b.Property(x => x.ContentIsPlainText).HasDefaultValue(false);
                b.Property(x => x.UpdatedBy).HasDefaultValue("");
            });

            // Guideline read status
            modelBuilder.Entity<GuidelineReadStatus>(b =>
            {
                b.HasKey(x => new { x.UserId, x.GuidelineId });

                b.HasOne(x => x.User)
                    .WithMany()
                    .HasForeignKey(x => x.UserId)
                    .OnDelete(DeleteBehavior.Cascade);

                b.HasOne(x => x.Guideline)
                    .WithMany()
                    .HasForeignKey(x => x.GuidelineId)
                    .OnDelete(DeleteBehavior.Cascade);
            });

            // Registration OTP
            modelBuilder.Entity<RegistrationChallenge>(b =>
            {
                b.Property(x => x.Id).ValueGeneratedNever();
                b.Property(x => x.Version).IsConcurrencyToken();

                b.HasIndex(x => new { x.Email, x.CreatedAtUtc });
                b.HasIndex(x => new { x.OwnerHash, x.LastSentAtUtc });
                b.HasIndex(x => x.CreatedAtUtc);
            });

            // Departments
            modelBuilder.Entity<Department>()
                .HasIndex(x => x.NormalizedName)
                .IsUnique();

            modelBuilder.Entity<PortalUser>().HasOne<PortalUser>().WithMany()
            .HasForeignKey(u => u.TeamLeadId).OnDelete(DeleteBehavior.Restrict);
        modelBuilder.Entity<MDEntity>().HasIndex(r => r.OwningDepartmentId);
            modelBuilder.Entity<MDEntity>().HasOne<Department>().WithMany()
                .HasForeignKey(r => r.OwningDepartmentId).OnDelete(DeleteBehavior.Restrict);

        // Portal users
            modelBuilder.Entity<PortalUser>(b =>
            {
                b.Property(x => x.Version).IsConcurrencyToken();

                b.HasOne(x => x.Department)
                    .WithMany()
                    .HasForeignKey(x => x.DepartmentId)
                    .OnDelete(DeleteBehavior.Restrict);
            });

            // Password reset requests
            modelBuilder.Entity<PasswordResetRequest>(b =>
            {
                b.HasIndex(x => x.TokenHash).IsUnique();
                b.HasIndex(x => new { x.UserId, x.RequestedAtUtc });
                b.Property(x => x.Version).IsConcurrencyToken();

                b.HasOne(x => x.User)
                    .WithMany()
                    .HasForeignKey(x => x.UserId)
                    .OnDelete(DeleteBehavior.Restrict);
            });

            // Deliverable tasks
            modelBuilder.Entity<DeliverableTask>(b =>
            {
                b.HasIndex(x => new { x.DeliverableId, x.Language })
                    .IsUnique();

                b.HasOne(x => x.Deliverable)
                    .WithMany()
                    .HasForeignKey(x => x.DeliverableId)
                    .OnDelete(DeleteBehavior.Cascade);

                b.HasOne(x => x.AssignedUser)
                    .WithMany()
                    .HasForeignKey(x => x.AssignedUserId)
                    .OnDelete(DeleteBehavior.Restrict);
            });

            // Deliverable targets
            modelBuilder.Entity<DeliverableTarget>(b =>
            {
                b.HasIndex(x => new { x.TaskId, x.TargetNumber })
                    .IsUnique();

                b.HasOne(x => x.Task)
                    .WithMany(x => x.Targets)
                    .HasForeignKey(x => x.TaskId)
                    .OnDelete(DeleteBehavior.Cascade);

                b.HasOne(x => x.AssignedUser)
                    .WithMany()
                    .HasForeignKey(x => x.AssignedUserId)
                    .OnDelete(DeleteBehavior.Restrict);

                b.Property(x => x.ConcurrencyToken)
                    .IsConcurrencyToken();
            });

            // Target workflow steps
            modelBuilder.Entity<TargetProgressStep>(b =>
            {
                b.HasIndex(x => new { x.TargetId, x.StepNumber })
                    .IsUnique();

                b.HasOne(x => x.Target)
                    .WithMany(x => x.Steps)
                    .HasForeignKey(x => x.TargetId)
                    .OnDelete(DeleteBehavior.Cascade);
            });

            // Deliverable concurrency control
            modelBuilder.Entity<MDEntity>()
                .Property(x => x.ConcurrencyToken)
                .IsConcurrencyToken();
        }
    }
}
