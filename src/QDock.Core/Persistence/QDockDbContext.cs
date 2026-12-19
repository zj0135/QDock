using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage.ValueConversion;
using QDock.Core.Domain;

namespace QDock.Core.Persistence;

public sealed class QDockDbContext(DbContextOptions<QDockDbContext> options) : DbContext(options)
{
    public DbSet<ImageTemplate> ImageTemplates => Set<ImageTemplate>();
    public DbSet<Instance> Instances => Set<Instance>();
    public DbSet<InstanceSnapshot> InstanceSnapshots => Set<InstanceSnapshot>();
    public DbSet<BuildJob> BuildJobs => Set<BuildJob>();
    public DbSet<Artifact> Artifacts => Set<Artifact>();

    protected override void ConfigureConventions(ModelConfigurationBuilder configurationBuilder)
    {
        configurationBuilder.Properties<DateTimeOffset>()
            .HaveConversion<DateTimeOffsetToBinaryConverter>();
    }

    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        modelBuilder.Entity<ImageTemplate>(entity =>
        {
            entity.ToTable("ImageTemplates");
            entity.HasKey(x => x.Id);
            entity.Property(x => x.Name).HasMaxLength(128).IsRequired();
            entity.Property(x => x.Arch).HasMaxLength(32).IsRequired();
            entity.Property(x => x.OsName).HasMaxLength(64).IsRequired();
            entity.Property(x => x.OsVersion).HasMaxLength(64).IsRequired();
            entity.Property(x => x.LibcType).HasMaxLength(32);
            entity.Property(x => x.LibcVersion).HasMaxLength(32);
            entity.Property(x => x.ImageRef).HasMaxLength(256).IsRequired();
            entity.Property(x => x.ShellPath).HasMaxLength(128).IsRequired();
            entity.HasIndex(x => new { x.Arch, x.Mode, x.IsEnabled });
        });

        modelBuilder.Entity<Instance>(entity =>
        {
            entity.ToTable("Instances");
            entity.HasKey(x => x.Id);
            entity.Property(x => x.Name).HasMaxLength(128).IsRequired();
            entity.Property(x => x.Arch).HasMaxLength(32).IsRequired();
            entity.Property(x => x.ContainerId).HasMaxLength(128);
            entity.Property(x => x.RowVersion).IsConcurrencyToken();
            entity.HasIndex(x => x.Status);
            entity.HasIndex(x => x.ContainerId);
            entity.HasOne(x => x.Template)
                .WithMany()
                .HasForeignKey(x => x.TemplateId)
                .OnDelete(DeleteBehavior.Restrict);
        });

        modelBuilder.Entity<InstanceSnapshot>(entity =>
        {
            entity.ToTable("InstanceSnapshots");
            entity.HasKey(x => x.Id);
            entity.Property(x => x.SnapshotName).HasMaxLength(128).IsRequired();
            entity.HasIndex(x => new { x.InstanceId, x.SnapshotName }).IsUnique();
            entity.HasOne(x => x.Instance)
                .WithMany(x => x.Snapshots)
                .HasForeignKey(x => x.InstanceId)
                .OnDelete(DeleteBehavior.Cascade);
        });

        modelBuilder.Entity<BuildJob>(entity =>
        {
            entity.ToTable("BuildJobs");
            entity.HasKey(x => x.Id);
            entity.Property(x => x.Arch).HasMaxLength(32).IsRequired();
            entity.Property(x => x.SourcePath).IsRequired();
            entity.Property(x => x.Command).IsRequired();
            entity.HasIndex(x => x.Status);
            entity.HasIndex(x => x.StartedAt);
            entity.HasOne(x => x.Template)
                .WithMany()
                .HasForeignKey(x => x.TemplateId)
                .OnDelete(DeleteBehavior.Restrict);
        });

        modelBuilder.Entity<Artifact>(entity =>
        {
            entity.ToTable("Artifacts");
            entity.HasKey(x => x.Id);
            entity.Property(x => x.Arch).HasMaxLength(32).IsRequired();
            entity.Property(x => x.FileName).HasMaxLength(256).IsRequired();
            entity.Property(x => x.RelativePath).IsRequired();
            entity.Property(x => x.Sha256).HasMaxLength(64).IsRequired();
            entity.HasIndex(x => x.Arch);
            entity.HasIndex(x => x.CreatedAt);
            entity.HasOne(x => x.BuildJob)
                .WithMany(x => x.Artifacts)
                .HasForeignKey(x => x.BuildJobId)
                .OnDelete(DeleteBehavior.Cascade);
        });
    }
}
