using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Design;

namespace Kern.Notes.Data;

// Used only by `dotnet ef migrations add`; the running app gets its connection from AppOptions.
public sealed class NotesDbContextFactory : IDesignTimeDbContextFactory<NotesDbContext>
{
    private const string _designTimeConnectionString = "Host=127.0.0.1;Port=5432;Database=notes_kern_design";

    public NotesDbContext CreateDbContext(string[] args)
    {
        DbContextOptionsBuilder<NotesDbContext> optionsBuilder = new();
        optionsBuilder.UseNpgsql(_designTimeConnectionString);
        return new NotesDbContext(optionsBuilder.Options);
    }
}
