using Microsoft.AspNetCore.DataProtection.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore;

namespace Notes.MinimalApi.Data;

public sealed class User
{
    public long Id { get; set; }
    public required string Name { get; set; }
    public required string Email { get; set; }
    public required string Password { get; set; }
    public DateTime CreatedAt { get; set; }
    public DateTime UpdatedAt { get; set; }
}

public sealed class Note
{
    public long Id { get; set; }
    public long UserId { get; set; }
    public User? User { get; set; }
    public required string Title { get; set; }
    public string Body { get; set; } = "";
    public string Visibility { get; set; } = "private";
    public DateTime CreatedAt { get; set; }
    public DateTime UpdatedAt { get; set; }
}

public sealed class PersonalAccessToken
{
    public long Id { get; set; }
    public long UserId { get; set; }
    public User? User { get; set; }
    public required string Name { get; set; }
    public required string TokenHash { get; set; }
    public DateTime CreatedAt { get; set; }
}

/// <summary>Server-side cookie session; the primary key is the SHA-256 of the key held in the cookie.</summary>
public sealed class AuthSession
{
    public required string Id { get; set; }
    [System.Diagnostics.CodeAnalysis.SuppressMessage("Performance", "CA1819:Properties should not return arrays", Justification = "EF Core bytea column mapping.")]
    public required byte[] Ticket { get; set; }
    public DateTime ExpiresAt { get; set; }
}

public sealed class NotesDbContext(DbContextOptions<NotesDbContext> options) : DbContext(options), IDataProtectionKeyContext
{
    public DbSet<User> Users => Set<User>();
    public DbSet<Note> Notes => Set<Note>();
    public DbSet<PersonalAccessToken> PersonalAccessTokens => Set<PersonalAccessToken>();
    public DbSet<AuthSession> AuthSessions => Set<AuthSession>();
    public DbSet<DataProtectionKey> DataProtectionKeys => Set<DataProtectionKey>();

    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        modelBuilder.Entity<User>(e =>
        {
            e.ToTable("users");
            e.Property(u => u.Id).HasColumnName("id").UseIdentityByDefaultColumn();
            e.Property(u => u.Name).HasColumnName("name").HasMaxLength(100);
            e.Property(u => u.Email).HasColumnName("email").HasMaxLength(254);
            e.Property(u => u.Password).HasColumnName("password");
            e.Property(u => u.CreatedAt).HasColumnName("created_at");
            e.Property(u => u.UpdatedAt).HasColumnName("updated_at");
            e.HasIndex(u => u.Email).IsUnique().HasDatabaseName("users_email_unique");
        });

        modelBuilder.Entity<Note>(e =>
        {
            e.ToTable("notes", t => t.HasCheckConstraint("notes_visibility_check", "visibility IN ('public','private')"));
            e.Property(n => n.Id).HasColumnName("id").UseIdentityByDefaultColumn();
            e.Property(n => n.UserId).HasColumnName("user_id");
            e.Property(n => n.Title).HasColumnName("title").HasMaxLength(200);
            e.Property(n => n.Body).HasColumnName("body").HasDefaultValue("");
            e.Property(n => n.Visibility).HasColumnName("visibility").HasMaxLength(10).HasDefaultValue("private");
            e.Property(n => n.CreatedAt).HasColumnName("created_at");
            e.Property(n => n.UpdatedAt).HasColumnName("updated_at");
            e.HasOne(n => n.User).WithMany().HasForeignKey(n => n.UserId).OnDelete(DeleteBehavior.Cascade);
            e.HasIndex(n => new { n.UserId, n.Id }).IsDescending(false, true).HasDatabaseName("notes_user_id_id_index");
            e.HasIndex(n => n.Id).IsDescending().HasFilter("visibility = 'public'").HasDatabaseName("notes_public_id_index");
        });

        modelBuilder.Entity<PersonalAccessToken>(e =>
        {
            e.ToTable("personal_access_tokens");
            e.Property(t => t.Id).HasColumnName("id").UseIdentityByDefaultColumn();
            e.Property(t => t.UserId).HasColumnName("user_id");
            e.Property(t => t.Name).HasColumnName("name").HasMaxLength(100);
            e.Property(t => t.TokenHash).HasColumnName("token_hash").HasMaxLength(64);
            e.Property(t => t.CreatedAt).HasColumnName("created_at");
            e.HasOne(t => t.User).WithMany().HasForeignKey(t => t.UserId).OnDelete(DeleteBehavior.Cascade);
            e.HasIndex(t => t.TokenHash).IsUnique().HasDatabaseName("personal_access_tokens_token_hash_unique");
            e.HasIndex(t => t.UserId).HasDatabaseName("personal_access_tokens_user_id_index");
        });

        modelBuilder.Entity<AuthSession>(e =>
        {
            e.ToTable("auth_sessions");
            e.Property(s => s.Id).HasColumnName("id").HasMaxLength(64);
            e.Property(s => s.Ticket).HasColumnName("ticket");
            e.Property(s => s.ExpiresAt).HasColumnName("expires_at");
            e.HasIndex(s => s.ExpiresAt).HasDatabaseName("auth_sessions_expires_at_index");
        });

        modelBuilder.Entity<DataProtectionKey>(e =>
        {
            e.ToTable("data_protection_keys");
            e.Property(k => k.Id).HasColumnName("id");
            e.Property(k => k.FriendlyName).HasColumnName("friendly_name");
            e.Property(k => k.Xml).HasColumnName("xml");
        });
    }
}
