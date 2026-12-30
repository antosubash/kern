using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Design;

namespace Kern.Playground.Data;

public sealed class PlaygroundDbContextFactory : IDesignTimeDbContextFactory<PlaygroundDbContext>
{
    private const string _defaultLocalConnectionString =
        "Host=127.0.0.1;Port=5432;Database=kern;Username=kern;Password=kern";

    public PlaygroundDbContext CreateDbContext(string[] args)
    {
        string? configured = Environment.GetEnvironmentVariable("DATABASE_URL");
        string connectionString = string.IsNullOrWhiteSpace(configured)
            ? _defaultLocalConnectionString
            : configured;

        DbContextOptionsBuilder<PlaygroundDbContext> optionsBuilder = new();
        optionsBuilder.UseNpgsql(connectionString);

        return new PlaygroundDbContext(optionsBuilder.Options);
    }
}
