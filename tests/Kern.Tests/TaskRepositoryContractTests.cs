using Kern.Core;
using Kern.Data.Testing;
using Kern.Playground.Data;
using Kern.Playground.Models;
using Kern.Playground.Services;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Time.Testing;
using Npgsql;

namespace Kern.Tests;

public sealed class TaskRepositoryContractTests
{
    private const string _defaultPostgresConnectionString =
        "Host=127.0.0.1;Port=5432;Database=kern;Username=kern;Password=kern";

    private static readonly DateTimeOffset _fixedNow = new(2026, 12, 30, 12, 0, 0, TimeSpan.Zero);

    [Fact]
    public async Task InMemoryTaskRepository_SatisfiesSharedContract()
    {
        FakeTimeProvider timeProvider = new(_fixedNow);
        InMemoryTaskRepository repository = new(timeProvider);

        await RunContractSuiteAsync(repository, timeProvider, TestContext.Current.CancellationToken);
    }

    [Fact]
    public async Task PostgresTaskRepository_SatisfiesSharedContract()
    {
        CancellationToken cancellationToken = TestContext.Current.CancellationToken;
        await using KernPostgresTestDatabase database = await KernPostgresTestDatabase.CreateAsync(
            GetAdminConnectionString(),
            MigrateAsync,
            cancellationToken);

        FakeTimeProvider timeProvider = new(_fixedNow);
        await using PlaygroundDbContext dbContext = CreateDbContext(database.ConnectionString);
        PostgresTaskRepository repository = new(dbContext, timeProvider);

        await RunContractSuiteAsync(repository, timeProvider, cancellationToken);
    }

    [Fact]
    public async Task PostgresTaskEntity_SingleCharacterTitle_FailsCheckConstraint()
    {
        CancellationToken cancellationToken = TestContext.Current.CancellationToken;
        await using KernPostgresTestDatabase database = await KernPostgresTestDatabase.CreateAsync(
            GetAdminConnectionString(),
            MigrateAsync,
            cancellationToken);

        await using PlaygroundDbContext dbContext = CreateDbContext(database.ConnectionString);
        dbContext.Tasks.Add(new TaskEntity
        {
            Title = "x",
            Notes = string.Empty,
            Done = false,
            CreatedAt = _fixedNow,
        });

        DbUpdateException exception = await Assert.ThrowsAsync<DbUpdateException>(
            () => dbContext.SaveChangesAsync(cancellationToken));

        PostgresException postgresException = Assert.IsType<PostgresException>(exception.InnerException);
        Assert.Equal("CK_Tasks_Title_MinLength", postgresException.ConstraintName);
    }

    [Fact]
    public async Task PostgresTaskEntity_TitleExceedingMaxLength_ThrowsDbUpdateException()
    {
        CancellationToken cancellationToken = TestContext.Current.CancellationToken;
        await using KernPostgresTestDatabase database = await KernPostgresTestDatabase.CreateAsync(
            GetAdminConnectionString(),
            MigrateAsync,
            cancellationToken);

        await using PlaygroundDbContext dbContext = CreateDbContext(database.ConnectionString);
        dbContext.Tasks.Add(new TaskEntity
        {
            Title = new string('a', 121),
            Notes = string.Empty,
            Done = false,
            CreatedAt = _fixedNow,
        });

        DbUpdateException exception = await Assert.ThrowsAsync<DbUpdateException>(
            () => dbContext.SaveChangesAsync(cancellationToken));

        PostgresException postgresException = Assert.IsType<PostgresException>(exception.InnerException);
        Assert.Equal(PostgresErrorCodes.StringDataRightTruncation, postgresException.SqlState);
    }

    private static async Task RunContractSuiteAsync(
        ITaskRepository repository,
        FakeTimeProvider timeProvider,
        CancellationToken cancellationToken)
    {
        int initialCount = await repository.CountAsync(cancellationToken);
        IReadOnlyList<TaskItem> initialTasks = await repository.GetAllAsync(cancellationToken);
        Assert.Equal(initialCount, initialTasks.Count);

        DateTimeOffset firstTimestamp = timeProvider.GetUtcNow();
        TaskItem first = await repository.AddAsync(
            "  Write contract tests  ",
            "  Verify both drivers  ",
            cancellationToken);

        Assert.Equal("Write contract tests", first.Title);
        Assert.Equal("Verify both drivers", first.Notes);
        Assert.False(first.Done);
        Assert.Equal(firstTimestamp, first.CreatedAt);
        Assert.Equal(initialCount + 1, await repository.CountAsync(cancellationToken));

        timeProvider.Advance(TimeSpan.FromMinutes(15));
        DateTimeOffset secondTimestamp = timeProvider.GetUtcNow();
        TaskItem second = await repository.AddAsync("Check toggle state", "   ", cancellationToken);

        Assert.Equal("Check toggle state", second.Title);
        Assert.Equal(string.Empty, second.Notes);
        Assert.False(second.Done);
        Assert.Equal(secondTimestamp, second.CreatedAt);
        Assert.True(second.Id > first.Id);

        timeProvider.Advance(TimeSpan.FromMinutes(15));
        DateTimeOffset thirdTimestamp = timeProvider.GetUtcNow();
        TaskItem third = await repository.AddAsync("Handle null notes", null, cancellationToken);

        Assert.Equal("Handle null notes", third.Title);
        Assert.Equal(string.Empty, third.Notes);
        Assert.False(third.Done);
        Assert.Equal(thirdTimestamp, third.CreatedAt);
        Assert.True(third.Id > second.Id);
        Assert.Equal(initialCount + 3, await repository.CountAsync(cancellationToken));

        IReadOnlyList<TaskItem> afterAdd = await repository.GetAllAsync(cancellationToken);
        Assert.Equal(initialCount + 3, afterAdd.Count);
        Assert.Contains(afterAdd, task => task == first);
        Assert.Contains(afterAdd, task => task == second);
        Assert.Contains(afterAdd, task => task == third);

        bool toggledOn = await repository.ToggleAsync(first.Id, cancellationToken);
        Assert.True(toggledOn);
        IReadOnlyList<TaskItem> afterToggleOn = await repository.GetAllAsync(cancellationToken);
        Assert.True(Assert.Single(afterToggleOn, task => task.Id == first.Id).Done);

        bool toggledOff = await repository.ToggleAsync(first.Id, cancellationToken);
        Assert.True(toggledOff);
        IReadOnlyList<TaskItem> afterToggleOff = await repository.GetAllAsync(cancellationToken);
        Assert.False(Assert.Single(afterToggleOff, task => task.Id == first.Id).Done);

        bool missingToggled = await repository.ToggleAsync(999999, cancellationToken);
        Assert.False(missingToggled);

        TaskItem? patchedDone = await repository.PatchAsync(
            first.Id,
            Sometimes<string>.None,
            Sometimes<string?>.None,
            Sometimes.Of(true),
            cancellationToken);
        Assert.NotNull(patchedDone);
        Assert.Equal("Write contract tests", patchedDone.Title);
        Assert.Equal("Verify both drivers", patchedDone.Notes);
        Assert.True(patchedDone.Done);

        TaskItem? patchedTitleAndClearNotes = await repository.PatchAsync(
            first.Id,
            Sometimes.Of("  Patched contract title  "),
            new Sometimes<string?>(null),
            Sometimes<bool>.None,
            cancellationToken);
        Assert.NotNull(patchedTitleAndClearNotes);
        Assert.Equal("Patched contract title", patchedTitleAndClearNotes.Title);
        Assert.Equal(string.Empty, patchedTitleAndClearNotes.Notes);
        Assert.True(patchedTitleAndClearNotes.Done);

        TaskItem? missingPatched = await repository.PatchAsync(
            999999,
            Sometimes<string>.None,
            Sometimes<string?>.None,
            Sometimes.Of(true),
            cancellationToken);
        Assert.Null(missingPatched);

        await Assert.ThrowsAnyAsync<ArgumentException>(
            () => repository.PatchAsync(
                first.Id,
                Sometimes.Of("   "),
                Sometimes<string?>.None,
                Sometimes<bool>.None,
                cancellationToken));
        await Assert.ThrowsAnyAsync<ArgumentException>(
            () => repository.PatchAsync(
                first.Id,
                new Sometimes<string>(null!),
                Sometimes<string?>.None,
                Sometimes<bool>.None,
                cancellationToken));

        await Assert.ThrowsAnyAsync<ArgumentException>(
            () => repository.AddAsync(string.Empty, "notes", cancellationToken));
        await Assert.ThrowsAnyAsync<ArgumentException>(
            () => repository.AddAsync("   ", "notes", cancellationToken));
        await Assert.ThrowsAnyAsync<ArgumentException>(
            () => repository.AddAsync(null!, "notes", cancellationToken));

        Assert.Equal(initialCount + 3, await repository.CountAsync(cancellationToken));

        TaskItem owned = await repository.AddAsync("Owned task", "notes", cancellationToken, ownerId: "  user-42  ");
        Assert.Equal("user-42", owned.OwnerId);

        TaskItem? loaded = await repository.GetByIdAsync(owned.Id, cancellationToken);
        Assert.NotNull(loaded);
        Assert.Equal("user-42", loaded.OwnerId);
        Assert.Null(await repository.GetByIdAsync(999999, cancellationToken));

        Assert.True(await repository.DeleteAsync(owned.Id, cancellationToken));
        Assert.False(await repository.DeleteAsync(owned.Id, cancellationToken));
        Assert.Null(await repository.GetByIdAsync(owned.Id, cancellationToken));
        Assert.Equal(initialCount + 3, await repository.CountAsync(cancellationToken));
    }

    private static async Task MigrateAsync(string connectionString, CancellationToken cancellationToken)
    {
        await using PlaygroundDbContext dbContext = CreateDbContext(connectionString);
        await dbContext.Database.MigrateAsync(cancellationToken);
    }

    private static PlaygroundDbContext CreateDbContext(string connectionString)
    {
        DbContextOptions<PlaygroundDbContext> options = new DbContextOptionsBuilder<PlaygroundDbContext>()
            .UseNpgsql(connectionString)
            .Options;

        return new PlaygroundDbContext(options);
    }

    private static string GetAdminConnectionString()
    {
        string? configured = Environment.GetEnvironmentVariable("KERN_TEST_POSTGRES_URL");
        return string.IsNullOrWhiteSpace(configured) ? _defaultPostgresConnectionString : configured;
    }
}
