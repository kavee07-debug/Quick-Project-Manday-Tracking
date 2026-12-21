using Microsoft.EntityFrameworkCore;
using Qtm.Api.Data.Entities;
using Qtm.Api.Services;

namespace Qtm.Api.Data;

/// <summary>
/// DB-first context. Mappings mirror db/schema.sql exactly — EF does not own the schema and
/// no migrations are generated. schema.sql remains the single source of truth.
///
/// The connection string is resolved per-context from <see cref="DbSettingsProvider"/> in
/// OnConfiguring, so it can be changed at runtime via the Config page without a restart.
/// </summary>
public class QtmDbContext(DbContextOptions<QtmDbContext> options, DbSettingsProvider dbSettings)
    : DbContext(options)
{
    protected override void OnConfiguring(DbContextOptionsBuilder optionsBuilder)
    {
        if (!optionsBuilder.IsConfigured)
            // Retry on transient faults. Azure SQL drops connections routinely (failover,
            // reconfiguration, serverless resume) and without this every one of those surfaces
            // to the user as a 500; it also absorbs LAN hiccups on-prem. Safe here because no
            // code path opens its own transaction — the execution strategy would reject that.
            optionsBuilder.UseSqlServer(dbSettings.GetConnectionString(),
                o => o.EnableRetryOnFailure(
                    maxRetryCount: 6,
                    maxRetryDelay: TimeSpan.FromSeconds(15),
                    errorNumbersToAdd: null));
    }

    public DbSet<Project> Projects => Set<Project>();
    public DbSet<Customer> Customers => Set<Customer>();
    public DbSet<TaskItem> Tasks => Set<TaskItem>();
    public DbSet<MandayEntry> MandayEntries => Set<MandayEntry>();
    public DbSet<ResourceItem> Resources => Set<ResourceItem>();
    public DbSet<MasterItem> MasterItems => Set<MasterItem>();
    public DbSet<User> Users => Set<User>();
    public DbSet<Role> Roles => Set<Role>();
    public DbSet<TaskMandaySummary> TaskMandaySummaries => Set<TaskMandaySummary>();
    public DbSet<D365BcSetting> D365BcSettings => Set<D365BcSetting>();
    public DbSet<D365ProjectStaging> D365ProjectStagings => Set<D365ProjectStaging>();
    public DbSet<D365TaskStaging> D365TaskStagings => Set<D365TaskStaging>();
    public DbSet<D365TimesheetStaging> D365TimesheetStagings => Set<D365TimesheetStaging>();
    public DbSet<D365SyncLog> D365SyncLogs => Set<D365SyncLog>();
    public DbSet<MeetingRecord> Meetings => Set<MeetingRecord>();
    public DbSet<MeetingLine> MeetingLines => Set<MeetingLine>();
    public DbSet<MeetingSetting> MeetingSettings => Set<MeetingSetting>();
    public DbSet<RevenueMonth> RevenueMonths => Set<RevenueMonth>();
    public DbSet<RevenueMonthSnapshot> RevenueMonthSnapshots => Set<RevenueMonthSnapshot>();
    public DbSet<RevenueMonthManualLine> RevenueMonthManualLines => Set<RevenueMonthManualLine>();
    public DbSet<RevenueMonthSetting> RevenueMonthSettings => Set<RevenueMonthSetting>();
    public DbSet<RevenueMonthArchive> RevenueMonthArchives => Set<RevenueMonthArchive>();
    public DbSet<BillingInvoiceLine> BillingInvoiceLines => Set<BillingInvoiceLine>();
    public DbSet<BcJobInfo> BcJobInfos => Set<BcJobInfo>();
    public DbSet<BillingAllocation> BillingAllocations => Set<BillingAllocation>();
    public DbSet<BillingMandayRate> BillingMandayRates => Set<BillingMandayRate>();
    public DbSet<PositionLevel> PositionLevels => Set<PositionLevel>();
    public DbSet<PositionLevelTarget> PositionLevelTargets => Set<PositionLevelTarget>();
    public DbSet<PositionCostRate> PositionCostRates => Set<PositionCostRate>();
    public DbSet<RevenueAllocatePlan> RevenueAllocatePlans => Set<RevenueAllocatePlan>();

    protected override void OnModelCreating(ModelBuilder b)
    {
        b.Entity<Project>(e =>
        {
            e.ToTable("Project");
            e.HasKey(x => x.ProjectId);
            e.Property(x => x.Code).HasMaxLength(50);
            e.Property(x => x.Name).HasMaxLength(300);
            e.Property(x => x.Type).HasMaxLength(20);
            e.Property(x => x.Status).HasMaxLength(30);
            e.Property(x => x.Progress).HasColumnType("decimal(5,2)");
            e.Property(x => x.Revenue).HasColumnType("decimal(18,2)");
            e.Property(x => x.TimesheetMapping).HasMaxLength(200);
            e.Property(x => x.TrainingDate).HasMaxLength(200);
            e.HasIndex(x => x.Code).IsUnique();
            e.HasOne(x => x.Customer)
                .WithMany(c => c.Projects)
                .HasForeignKey(x => x.CustomerId);
        });

        b.Entity<Customer>(e =>
        {
            e.ToTable("Customer");
            e.HasKey(x => x.CustomerId);
            e.Property(x => x.Code).HasMaxLength(50);
            e.Property(x => x.Name).HasMaxLength(300);
            e.HasIndex(x => x.Code).IsUnique();
        });

        b.Entity<TaskItem>(e =>
        {
            e.ToTable("Task");
            e.HasKey(x => x.TaskId);
            e.Property(x => x.Name).HasMaxLength(300);
            e.Property(x => x.ItemCategoryCode).HasMaxLength(50);
            e.Property(x => x.Revenue).HasColumnType("decimal(18,2)");
            e.Property(x => x.Status).HasMaxLength(30);
            e.HasOne(x => x.Project)
                .WithMany(p => p.Tasks)
                .HasForeignKey(x => x.ProjectId);
            e.HasIndex(x => new { x.ProjectId, x.Name }).IsUnique();
        });

        b.Entity<MandayEntry>(e =>
        {
            e.ToTable("MandayEntry");
            e.HasKey(x => x.MandayEntryId);
            e.Property(x => x.EntryType).HasMaxLength(10);
            e.Property(x => x.Manday).HasColumnType("decimal(11,4)");
            e.Property(x => x.BillingManday).HasColumnType("decimal(9,3)");
            e.Property(x => x.Note).HasMaxLength(500);
            e.Property(x => x.SourceSystemId).HasMaxLength(100);
            e.HasIndex(x => x.SourceSystemId);
            e.Property(x => x.Source).HasMaxLength(20);
            e.Property(x => x.SourceRef).HasMaxLength(100);
            e.HasIndex(x => x.SourceRef);
            e.HasOne(x => x.Task)
                .WithMany(t => t.MandayEntries)
                .HasForeignKey(x => x.TaskId);
            e.HasOne(x => x.Resource)
                .WithMany()
                .HasForeignKey(x => x.ResourceId);
        });

        b.Entity<ResourceItem>(e =>
        {
            e.ToTable("Resource");
            e.HasKey(x => x.ResourceId);
            e.Property(x => x.Code).HasMaxLength(50);
            e.Property(x => x.Name).HasMaxLength(200);
            e.Property(x => x.Position).HasMaxLength(20);
            e.Property(x => x.PositionLevelCode).HasMaxLength(20);
            e.HasIndex(x => x.Code).IsUnique();
        });

        b.Entity<PositionLevel>(e =>
        {
            e.ToTable("PositionLevel");
            e.HasKey(x => new { x.Position, x.Code });
            e.Property(x => x.Position).HasMaxLength(20);
            e.Property(x => x.Code).HasMaxLength(20);
            e.Property(x => x.Name).HasMaxLength(100);
        });

        b.Entity<PositionLevelTarget>(e =>
        {
            e.ToTable("PositionLevelTarget");
            e.HasKey(x => new { x.Position, x.LevelCode, x.Year });
            e.Property(x => x.Position).HasMaxLength(20);
            e.Property(x => x.LevelCode).HasMaxLength(20);
            e.Property(x => x.TargetManday).HasColumnType("decimal(9,3)");
            e.Property(x => x.UpdatedBy).HasMaxLength(200);
        });

        b.Entity<MasterItem>(e =>
        {
            e.ToTable("MasterItem");
            e.HasKey(x => x.ItemId);
            e.Property(x => x.Number).HasMaxLength(50);
            e.Property(x => x.DisplayName).HasMaxLength(300);
            e.Property(x => x.ItemCategoryCode).HasMaxLength(50);
            e.HasIndex(x => x.Number).IsUnique();
        });

        b.Entity<User>(e =>
        {
            e.ToTable("User");
            e.HasKey(x => x.UserId);
            e.Property(x => x.Email).HasMaxLength(256);
            e.Property(x => x.DisplayName).HasMaxLength(200);
            e.Property(x => x.PasswordHash).HasMaxLength(512);
            e.HasIndex(x => x.Email).IsUnique();
            e.HasMany(x => x.Roles)
                .WithMany(r => r.Users)
                .UsingEntity(j =>
                {
                    j.ToTable("UserRole");
                    j.Property<int>("UsersUserId").HasColumnName("UserId");
                    j.Property<int>("RolesRoleId").HasColumnName("RoleId");
                });
        });

        b.Entity<Role>(e =>
        {
            e.ToTable("Role");
            e.HasKey(x => x.RoleId);
            e.Property(x => x.Name).HasMaxLength(100);
            e.Property(x => x.Description).HasMaxLength(400);
            e.HasIndex(x => x.Name).IsUnique();
        });

        b.Entity<TaskMandaySummary>(e =>
        {
            e.HasNoKey();
            e.ToView("vTaskMandaySummary");
            foreach (var prop in new[] { nameof(TaskMandaySummary.TotalBudget), nameof(TaskMandaySummary.TotalActual),
                nameof(TaskMandaySummary.TotalAdjust), nameof(TaskMandaySummary.Remaining) })
                e.Property(prop).HasColumnType("decimal(9,2)");
        });

        b.Entity<D365BcSetting>(e =>
        {
            e.ToTable("D365BcSetting");
            e.HasKey(x => x.Id);
            e.Property(x => x.Id).ValueGeneratedNever();
            e.Property(x => x.TenantId).HasMaxLength(100);
            e.Property(x => x.EnvironmentId).HasMaxLength(100);
            e.Property(x => x.CompanyId).HasMaxLength(100);
            e.Property(x => x.ClientId).HasMaxLength(200);
            e.Property(x => x.ClientSecret).HasMaxLength(400);
            e.Property(x => x.ApiPublisher).HasMaxLength(100);
            e.Property(x => x.ApiGroup).HasMaxLength(100);
            e.Property(x => x.ApiVersion).HasMaxLength(20);
            e.Property(x => x.ProjectManagerCodes).HasMaxLength(200);
        });

        b.Entity<D365ProjectStaging>(e =>
        {
            e.ToTable("D365ProjectStaging");
            e.HasKey(x => x.StagingId);
            e.Property(x => x.JobNo).HasMaxLength(50);
            e.Property(x => x.ProjectName).HasMaxLength(300);
            e.Property(x => x.BcJobId).HasMaxLength(100);
            e.Property(x => x.ProjectManagerCode).HasMaxLength(50);
            e.Property(x => x.CustomerNo).HasMaxLength(50);
            e.Property(x => x.CustomerName).HasMaxLength(300);
            e.Property(x => x.Type).HasMaxLength(20);
            e.Property(x => x.Revenue).HasColumnType("decimal(18,2)");
            e.HasIndex(x => x.JobNo).IsUnique();
            e.HasMany(x => x.Tasks)
                .WithOne(t => t.Staging)
                .HasForeignKey(t => t.StagingId)
                .OnDelete(DeleteBehavior.Cascade);
        });

        b.Entity<D365TaskStaging>(e =>
        {
            e.ToTable("D365TaskStaging");
            e.HasKey(x => x.TaskStagingId);
            e.Property(x => x.JobNo).HasMaxLength(50);
            e.Property(x => x.TaskNo).HasMaxLength(50);
            e.Property(x => x.TaskDescription).HasMaxLength(300);
            e.Property(x => x.ItemCategoryCode).HasMaxLength(50);
            e.Property(x => x.Revenue).HasColumnType("decimal(18,2)");
            e.HasIndex(x => new { x.StagingId, x.TaskNo }).IsUnique();
        });

        b.Entity<D365TimesheetStaging>(e =>
        {
            e.ToTable("D365TimesheetStaging");
            e.HasKey(x => x.TimesheetStagingId);
            e.Property(x => x.SystemId).HasMaxLength(100);
            e.Property(x => x.JobNo).HasMaxLength(50);
            e.Property(x => x.JobDescription).HasMaxLength(250);
            e.Property(x => x.JobTaskNo).HasMaxLength(50);
            e.Property(x => x.ResourceNo).HasMaxLength(50);
            e.Property(x => x.QuantityHour).HasColumnType("decimal(18,2)");
            e.Property(x => x.QuantityMD).HasColumnType("decimal(18,4)");
            e.Property(x => x.Comment).HasMaxLength(500);
            e.Property(x => x.ProjectManager).HasMaxLength(50);
            e.Property(x => x.TimesheetStatus).HasMaxLength(30);
            e.Property(x => x.NewJobNo).HasMaxLength(50);
            e.Property(x => x.NewTaskNo).HasMaxLength(50);
            e.HasIndex(x => x.SystemId).IsUnique();
        });

        b.Entity<D365SyncLog>(e =>
        {
            e.ToTable("D365SyncLog");
            e.HasKey(x => x.SyncId);
            e.Property(x => x.EntityName).HasMaxLength(100);
            e.Property(x => x.Direction).HasMaxLength(10);
            e.Property(x => x.Status).HasMaxLength(20);
        });

        b.Entity<MeetingRecord>(e =>
        {
            e.ToTable("MeetingRecord");
            e.HasKey(x => x.MeetingId);
            e.Property(x => x.Topic).HasMaxLength(300);
            e.Property(x => x.PreparedBy).HasMaxLength(200);
            e.Property(x => x.CertifiedBy).HasMaxLength(200);
            e.Property(x => x.NextMeetingPreparedBy).HasMaxLength(200);
            e.Property(x => x.ClosedBy).HasMaxLength(200);
        });

        b.Entity<MeetingLine>(e =>
        {
            e.ToTable("MeetingLine");
            e.HasKey(x => x.MeetingLineId);
            e.Property(x => x.StatusSnapshot).HasMaxLength(30);
            e.Property(x => x.ProgressSnapshot).HasColumnType("decimal(5,2)");
            e.HasIndex(x => new { x.MeetingId, x.ProjectId }).IsUnique();
            e.HasOne(x => x.Meeting)
                .WithMany(m => m.Lines)
                .HasForeignKey(x => x.MeetingId);
            e.HasOne(x => x.Project)
                .WithMany()
                .HasForeignKey(x => x.ProjectId)
                .OnDelete(DeleteBehavior.Restrict);   // lookup FK — must not cascade (schema has no cascade here)
        });

        b.Entity<MeetingSetting>(e =>
        {
            e.ToTable("MeetingSetting");
            e.HasKey(x => x.Id);
            e.Property(x => x.Id).ValueGeneratedNever();
            e.Property(x => x.DefaultPreparedBy).HasMaxLength(200);
        });

        b.Entity<RevenueMonth>(e =>
        {
            e.ToTable("RevenueMonth");
            e.HasKey(x => x.RevenueMonthId);
            e.Property(x => x.Note).HasMaxLength(300);
            e.Property(x => x.PrevFileName).HasMaxLength(260);
            e.Property(x => x.CurrFileName).HasMaxLength(260);
            e.Property(x => x.PrevReportInfo).HasMaxLength(500);
            e.Property(x => x.CurrReportInfo).HasMaxLength(500);
            e.Property(x => x.ConfirmedBy).HasMaxLength(200);
            e.Property(x => x.TargetAmount).HasColumnType("decimal(18,2)");
            e.HasIndex(x => new { x.PeriodYear, x.PeriodMonth }).IsUnique();
        });

        b.Entity<RevenueMonthSetting>(e =>
        {
            e.ToTable("RevenueMonthSetting");
            e.HasKey(x => x.Id);
            e.Property(x => x.Id).ValueGeneratedNever();
            e.Property(x => x.DefaultTargetAmount).HasColumnType("decimal(18,2)");
        });

        b.Entity<RevenueMonthArchive>(e =>
        {
            e.ToTable("RevenueMonthArchive");
            e.HasKey(x => x.RevenueMonthArchiveId);
            e.Property(x => x.ArchivedBy).HasMaxLength(200);
            e.Property(x => x.Reason).HasMaxLength(300);
            e.Property(x => x.TotalStd).HasColumnType("decimal(18,2)");
            e.Property(x => x.TotalAct).HasColumnType("decimal(18,2)");
            e.Property(x => x.TargetAmount).HasColumnType("decimal(18,2)");
            e.Property(x => x.PayloadJson).IsRequired();
            e.HasIndex(x => new { x.RevenueMonthId, x.VersionNo }).IsUnique();
            e.HasOne(x => x.Month)
                .WithMany()
                .HasForeignKey(x => x.RevenueMonthId);
        });

        b.Entity<BillingInvoiceLine>(e =>
        {
            e.ToTable("BillingInvoiceLine");
            e.HasKey(x => x.BillingInvoiceLineId);
            e.Property(x => x.DocumentNo).HasMaxLength(30);
            e.Property(x => x.CustomerNo).HasMaxLength(30);
            e.Property(x => x.CustomerName).HasMaxLength(300);
            e.Property(x => x.CustomerSearchName).HasMaxLength(150);
            e.Property(x => x.LineType).HasMaxLength(20);
            e.Property(x => x.ItemNo).HasMaxLength(50);
            e.Property(x => x.ItemCategoryCode).HasMaxLength(50);
            e.Property(x => x.Description).HasMaxLength(250);
            e.Property(x => x.Quantity).HasColumnType("decimal(18,4)");
            e.Property(x => x.UnitOfMeasure).HasMaxLength(20);
            e.Property(x => x.UnitPrice).HasColumnType("decimal(18,2)");
            e.Property(x => x.LineDiscountPct).HasColumnType("decimal(9,4)");
            e.Property(x => x.LineAmount).HasColumnType("decimal(18,2)");
            e.Property(x => x.AmountInclVat).HasColumnType("decimal(18,2)");
            e.Property(x => x.BoiCode).HasMaxLength(20);
            e.Property(x => x.ProjectNo).HasMaxLength(50);
            e.Property(x => x.ProjectTaskNo).HasMaxLength(50);
            e.Property(x => x.JobPlanningDescription).HasMaxLength(250);
            e.Property(x => x.ConfirmedBy).HasMaxLength(200);
            e.Property(x => x.DeletedBy).HasMaxLength(200);
            e.Property(x => x.AllocLockedBy).HasMaxLength(200);
            e.Property(x => x.OtherQuantity).HasColumnType("decimal(18,4)");
            e.Property(x => x.OtherNote).HasMaxLength(200);
            e.Property(x => x.SourceFileName).HasMaxLength(260);
            e.Property(x => x.ImportedBy).HasMaxLength(200);
            e.HasIndex(x => new { x.DocumentNo, x.LineSeq }).IsUnique();
            e.HasIndex(x => x.PostingDate);
            e.HasIndex(x => x.ProjectNo);
        });

        b.Entity<BillingAllocation>(e =>
        {
            e.ToTable("BillingAllocation");
            e.HasKey(x => new { x.BillingInvoiceLineId, x.ResourceId });
            e.Property(x => x.Quantity).HasColumnType("decimal(18,4)");
            e.Property(x => x.UpdatedBy).HasMaxLength(200);
            e.HasOne<BillingInvoiceLine>().WithMany()
                .HasForeignKey(x => x.BillingInvoiceLineId).OnDelete(DeleteBehavior.Cascade);
            e.HasOne<ResourceItem>().WithMany()
                .HasForeignKey(x => x.ResourceId).OnDelete(DeleteBehavior.Restrict);
            e.HasIndex(x => x.ResourceId);
        });

        b.Entity<BillingMandayRate>(e =>
        {
            e.ToTable("BillingMandayRate");
            e.HasKey(x => x.Year);
            e.Property(x => x.Year).ValueGeneratedNever();
            e.Property(x => x.Rate).HasColumnType("decimal(18,2)");
            e.Property(x => x.UpdatedBy).HasMaxLength(200);
        });

        b.Entity<RevenueAllocatePlan>(e =>
        {
            e.ToTable("RevenueAllocatePlan");
            e.HasKey(x => x.RevenueMonthId);
            e.Property(x => x.RevenueMonthId).ValueGeneratedNever();
            e.Property(x => x.UpdatedBy).HasMaxLength(200);
            e.HasOne<RevenueMonth>().WithOne().HasForeignKey<RevenueAllocatePlan>(x => x.RevenueMonthId).OnDelete(DeleteBehavior.Cascade);
        });

        b.Entity<PositionCostRate>(e =>
        {
            e.ToTable("PositionCostRate");
            e.HasKey(x => x.Position);
            e.Property(x => x.Position).HasMaxLength(10);
            e.Property(x => x.UnitCostRate).HasColumnType("decimal(18,2)");
            e.Property(x => x.UpdatedBy).HasMaxLength(200);
        });

        b.Entity<BcJobInfo>(e =>
        {
            e.ToTable("BcJobInfo");
            e.HasKey(x => x.JobNo);
            e.Property(x => x.JobNo).HasMaxLength(50);
            e.Property(x => x.JobName).HasMaxLength(300);
            e.Property(x => x.ProjectManager).HasMaxLength(50);
            e.Property(x => x.PmEmail).HasMaxLength(200);
            e.Property(x => x.CustomerName).HasMaxLength(300);
            e.Property(x => x.Status).HasMaxLength(50);
        });

        b.Entity<RevenueMonthManualLine>(e =>
        {
            e.ToTable("RevenueMonthManualLine");
            e.HasKey(x => x.RevenueMonthManualLineId);
            e.Property(x => x.JobNo).HasMaxLength(50);
            e.Property(x => x.JobName).HasMaxLength(300);
            e.Property(x => x.Customer).HasMaxLength(300);
            e.Property(x => x.Note).HasMaxLength(300);
            e.Property(x => x.CreatedBy).HasMaxLength(200);
            e.Property(x => x.Revenue).HasColumnType("decimal(18,2)");
            e.Property(x => x.Amount).HasColumnType("decimal(18,2)");
            e.Property(x => x.PrevProgress).HasColumnType("decimal(9,4)");
            e.Property(x => x.CurrProgress).HasColumnType("decimal(9,4)");
            e.HasIndex(x => new { x.RevenueMonthId, x.JobNo }).IsUnique();
            e.HasOne(x => x.Month)
                .WithMany(m => m.ManualLines)
                .HasForeignKey(x => x.RevenueMonthId);
        });

        b.Entity<RevenueMonthSnapshot>(e =>
        {
            e.ToTable("RevenueMonthSnapshot");
            e.HasKey(x => x.RevenueSnapshotId);
            e.Property(x => x.Side).HasMaxLength(4);
            e.Property(x => x.JobNo).HasMaxLength(50);
            e.Property(x => x.JobName).HasMaxLength(300);
            e.Property(x => x.Customer).HasMaxLength(300);
            e.Property(x => x.Pm).HasMaxLength(200);
            e.Property(x => x.StdGroup).HasMaxLength(50);
            e.Property(x => x.Stage).HasMaxLength(100);
            e.Property(x => x.Revenue).HasColumnType("decimal(18,2)");
            e.Property(x => x.RevenueProgress).HasColumnType("decimal(18,2)");
            e.Property(x => x.ProgressStd).HasColumnType("decimal(9,4)");
            e.Property(x => x.ProgressAct).HasColumnType("decimal(9,4)");
            e.Property(x => x.OverrideProgressStd).HasColumnType("decimal(9,4)");
            e.Property(x => x.OverrideProgressAct).HasColumnType("decimal(9,4)");
            e.Property(x => x.OverrideBy).HasMaxLength(200);
            e.HasIndex(x => new { x.RevenueMonthId, x.Side, x.JobNo }).IsUnique();
            e.HasOne(x => x.Month)
                .WithMany(m => m.Snapshots)
                .HasForeignKey(x => x.RevenueMonthId);
        });
    }
}
