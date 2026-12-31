using Kern.Core.Search;
using Kern.Data.Search;
using Microsoft.EntityFrameworkCore;

namespace Kern.Playground.Data;

public sealed class PlaygroundDbContext : DbContext
{
    public PlaygroundDbContext(DbContextOptions<PlaygroundDbContext> options)
        : base(options)
    {
    }

    public DbSet<TaskEntity> Tasks => Set<TaskEntity>();

    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        ArgumentNullException.ThrowIfNull(modelBuilder);

        modelBuilder.Entity<TaskEntity>(static entity =>
        {
            entity.ToTable(
                "Tasks",
                static table => table.HasCheckConstraint(
                    "CK_Tasks_Title_MinLength",
                    "char_length(trim(\"Title\")) >= 2"));

            entity.HasKey(static task => task.Id);

            entity.Property(static task => task.Id)
                .ValueGeneratedOnAdd();

            entity.Property(static task => task.Title)
                .IsRequired()
                .HasMaxLength(120);

            entity.Property(static task => task.Notes)
                .IsRequired()
                .HasMaxLength(500)
                .HasDefaultValue(string.Empty);

            entity.Property(static task => task.Done)
                .IsRequired();

            entity.Property(static task => task.CreatedAt)
                .IsRequired();

            entity.Property(static task => task.OwnerId)
                .HasMaxLength(128);

            entity.HasIndex(static task => task.CreatedAt);

            entity.HasKernSearchVector(
                static task => task.SearchVector,
                static task => new { task.Title, task.Notes },
                SearchDefaults.DefaultConfig,
                "IX_Tasks_SearchVector");
        });

        Kern.Data.Conventions.KernModelBuilderExtensions.ApplyKernConventions(modelBuilder);
    }
}
