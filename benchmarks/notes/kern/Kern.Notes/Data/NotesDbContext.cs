using Microsoft.EntityFrameworkCore;

namespace Kern.Notes.Data;

public sealed class NotesDbContext : DbContext
{
    public NotesDbContext(DbContextOptions<NotesDbContext> options)
        : base(options)
    {
    }

    public DbSet<User> Users => Set<User>();

    public DbSet<Note> Notes => Set<Note>();

    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        ArgumentNullException.ThrowIfNull(modelBuilder);

        modelBuilder.Entity<User>(static entity =>
        {
            entity.ToTable("users");
            entity.HasKey(static user => user.Id);
            entity.Property(static user => user.Id).HasColumnName("id").UseIdentityByDefaultColumn();
            entity.Property(static user => user.Name).HasColumnName("name").HasMaxLength(100).IsRequired();
            entity.Property(static user => user.Email).HasColumnName("email").HasMaxLength(254).IsRequired();
            entity.Property(static user => user.Password).HasColumnName("password").IsRequired();
            entity.Property(static user => user.CreatedAt).HasColumnName("created_at").IsRequired();
            entity.Property(static user => user.UpdatedAt).HasColumnName("updated_at").IsRequired();
            entity.HasIndex(static user => user.Email).IsUnique().HasDatabaseName("users_email_unique");
        });

        modelBuilder.Entity<Note>(static entity =>
        {
            entity.ToTable(
                "notes",
                static table => table.HasCheckConstraint(
                    "notes_visibility_check",
                    "visibility IN ('public','private')"));

            entity.HasKey(static note => note.Id);
            entity.Property(static note => note.Id).HasColumnName("id").UseIdentityByDefaultColumn();
            entity.Property(static note => note.UserId).HasColumnName("user_id").IsRequired();
            entity.Property(static note => note.Title).HasColumnName("title").HasMaxLength(200).IsRequired();
            entity.Property(static note => note.Body).HasColumnName("body").IsRequired().HasDefaultValue(string.Empty);
            entity.Property(static note => note.Visibility)
                .HasColumnName("visibility")
                .HasMaxLength(10)
                .IsRequired()
                .HasDefaultValue(NoteVisibility.Private);
            entity.Property(static note => note.CreatedAt).HasColumnName("created_at").IsRequired();
            entity.Property(static note => note.UpdatedAt).HasColumnName("updated_at").IsRequired();

            entity.HasOne(static note => note.User)
                .WithMany()
                .HasForeignKey(static note => note.UserId)
                .OnDelete(DeleteBehavior.Cascade)
                .HasConstraintName("notes_user_id_foreign");

            entity.HasIndex(static note => new { note.UserId, note.Id })
                .IsDescending(false, true)
                .HasDatabaseName("notes_user_id_id_index");

            entity.HasIndex(static note => note.Id)
                .IsDescending(true)
                .HasFilter("visibility = 'public'")
                .HasDatabaseName("notes_public_id_index");
        });
    }
}
