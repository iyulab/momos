using Microsoft.EntityFrameworkCore;
using Momos.Host.Domain;

namespace Momos.Host.Data;

public sealed class MomosDbContext(DbContextOptions<MomosDbContext> options) : DbContext(options)
{
    public DbSet<Project> Projects => Set<Project>();
    public DbSet<InspectionRequest> InspectionRequests => Set<InspectionRequest>();
    public DbSet<InspectionReport> InspectionReports => Set<InspectionReport>();
    public DbSet<Finding> Findings => Set<Finding>();
    public DbSet<ToolCall> ToolCalls => Set<ToolCall>();
    public DbSet<ProjectModel> ProjectModels => Set<ProjectModel>();
    public DbSet<ModelClaim> ModelClaims => Set<ModelClaim>();
    public DbSet<WorkerNode> Workers => Set<WorkerNode>();
    public DbSet<Checkup> Checkups => Set<Checkup>();
    public DbSet<ExamRun> ExamRuns => Set<ExamRun>();
    public DbSet<IntegrationClient> IntegrationClients => Set<IntegrationClient>();
    public DbSet<IntegrationClientProject> IntegrationClientProjects => Set<IntegrationClientProject>();

    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        modelBuilder.Entity<InspectionRequest>()
            .Property(r => r.Kind)
            .HasConversion<string>();

        modelBuilder.Entity<InspectionRequest>()
            .Property(r => r.Status)
            .HasConversion<string>();

        modelBuilder.Entity<InspectionRequest>()
            .Property(r => r.FailureCause)
            .HasConversion<string>();

        modelBuilder.Entity<WorkerNode>().HasKey(w => w.Name);

        modelBuilder.Entity<Finding>()
            .Property(f => f.Category)
            .HasConversion<string>();

        modelBuilder.Entity<InspectionReport>()
            .HasIndex(r => r.InspectionRequestId)
            .IsUnique();

        modelBuilder.Entity<InspectionReport>()
            .HasMany(r => r.Findings)
            .WithOne()
            .HasForeignKey(f => f.InspectionReportId)
            .OnDelete(DeleteBehavior.Cascade);

        modelBuilder.Entity<InspectionRequest>()
            .HasMany(r => r.ToolCalls)
            .WithOne()
            .HasForeignKey(t => t.InspectionRequestId)
            .OnDelete(DeleteBehavior.Cascade);

        // Restrict, not Cascade: inspection history is an audit trail and should not
        // silently disappear through a project deletion. No DELETE endpoint exists yet;
        // revisit this once one does and a real product decision endorses cascading it.
        modelBuilder.Entity<InspectionRequest>()
            .HasOne<Project>()
            .WithMany()
            .HasForeignKey(r => r.ProjectId)
            .OnDelete(DeleteBehavior.Restrict);

        // Required one-to-one: within a single DbContext/request lifetime, adding a second
        // InspectionReport for the same InspectionRequest silently replaces the first
        // (EF's relationship fixup deletes the orphaned dependent) rather than erroring. The
        // real protection against a duplicate report is the DB-level unique index below,
        // which two independent DbContext instances (e.g. two concurrent requests) will
        // both genuinely hit.
        modelBuilder.Entity<InspectionReport>()
            .HasOne<InspectionRequest>()
            .WithOne()
            .HasForeignKey<InspectionReport>(r => r.InspectionRequestId)
            .OnDelete(DeleteBehavior.Cascade);

        var projectModel = modelBuilder.Entity<ProjectModel>();
        projectModel.Property(m => m.Components).HasJsonColumn();
        projectModel.Property(m => m.Relations).HasJsonColumn();
        projectModel.Property(m => m.Patterns).HasJsonColumn();
        projectModel.Property(m => m.Decisions).HasJsonColumn();
        projectModel.Property(m => m.Intents).HasJsonColumn();
        projectModel.Property(m => m.Flows).HasJsonColumn();
        projectModel.Property(m => m.Invariants).HasJsonColumn();
        projectModel.Property(m => m.Outline).HasJsonColumn();
        projectModel.Property(m => m.Coverage).HasJsonObjectColumn();
        projectModel.HasIndex(m => new { m.ProjectId, m.ModelVersion }).IsUnique();
        projectModel.HasOne<Project>().WithMany().HasForeignKey(m => m.ProjectId).OnDelete(DeleteBehavior.Restrict);
        projectModel.HasOne<InspectionRequest>().WithMany().HasForeignKey(m => m.AnalysisRequestId).OnDelete(DeleteBehavior.Restrict);
        projectModel.HasMany(m => m.Claims).WithOne().HasForeignKey(c => c.ProjectModelId).OnDelete(DeleteBehavior.Cascade);

        var claim = modelBuilder.Entity<ModelClaim>();
        claim.Property(c => c.Evidence).HasJsonColumn();
        claim.Property(c => c.Tier).HasConversion<string>();
        claim.Property(c => c.Confidence).HasConversion<string>();
        claim.Property(c => c.Status).HasConversion<string>();
        claim.Property(c => c.Origin).HasConversion<string>();
        claim.HasIndex(c => new { c.ProjectModelId, c.Key }).IsUnique();

        // Restrict throughout, like the request history: a checkup is an audit record of what was
        // examined and must not disappear through a project, request or model deletion.
        var checkup = modelBuilder.Entity<Checkup>();
        checkup.Property(c => c.Status).HasConversion<string>();
        checkup.HasIndex(c => new { c.ProjectId, c.CreatedAt });
        checkup.HasOne<Project>().WithMany().HasForeignKey(c => c.ProjectId).OnDelete(DeleteBehavior.Restrict);
        checkup.HasMany(c => c.Exams).WithOne().HasForeignKey(e => e.CheckupId).OnDelete(DeleteBehavior.Cascade);

        var exam = modelBuilder.Entity<ExamRun>();
        exam.Property(e => e.Status).HasConversion<string>();
        exam.HasIndex(e => e.RequestId).IsUnique();
        exam.HasOne<InspectionRequest>().WithMany().HasForeignKey(e => e.RequestId).OnDelete(DeleteBehavior.Restrict);
        exam.HasOne<ProjectModel>().WithMany().HasForeignKey(e => e.ProjectModelId).OnDelete(DeleteBehavior.Restrict);
        exam.Property(e => e.Measurements).HasJsonColumn();
        exam.HasMany(e => e.Results).WithOne().HasForeignKey(r => r.ExamRunId).OnDelete(DeleteBehavior.Cascade);
        exam.HasMany(e => e.FollowUps).WithOne().HasForeignKey(f => f.ExamRunId).OnDelete(DeleteBehavior.Cascade);

        var result = modelBuilder.Entity<ExamResult>();
        result.ToTable("ExamResults");
        result.Property(r => r.Verdict).HasConversion<string>();
        result.Property(r => r.Evidence).HasJsonColumn();
        result.HasIndex(r => new { r.ExamRunId, r.AxisKey }).IsUnique();

        var followUp = modelBuilder.Entity<FollowUp>();
        followUp.ToTable("FollowUps");
        followUp.Property(f => f.Severity).HasConversion<string>();
        followUp.Property(f => f.Grade).HasConversion<string>();
        followUp.Property(f => f.Locations).HasJsonColumn();
        followUp.HasIndex(f => new { f.ExamRunId, f.Key }).IsUnique();

        // Access, not history: removing either side simply withdraws the grant.
        modelBuilder.Entity<IntegrationClient>().HasIndex(c => c.TokenHash).IsUnique();
        modelBuilder.Entity<IntegrationClient>()
            .HasMany(c => c.Projects).WithOne().HasForeignKey(g => g.IntegrationClientId).OnDelete(DeleteBehavior.Cascade);
        var grant = modelBuilder.Entity<IntegrationClientProject>();
        grant.HasKey(g => new { g.IntegrationClientId, g.ProjectId });
        grant.HasOne<Project>().WithMany().HasForeignKey(g => g.ProjectId).OnDelete(DeleteBehavior.Cascade);
    }
}
