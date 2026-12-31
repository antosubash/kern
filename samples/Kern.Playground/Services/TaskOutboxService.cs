using Kern.Data.Outbox;
using Kern.Jobs;
using Kern.Jobs.Outbox;
using Kern.Mail;
using Kern.Mail.Outbox;
using Kern.Mail.Rendering;
using Kern.Playground.Components.Mail;
using Kern.Playground.Data;
using Kern.Playground.Jobs;
using Kern.Playground.Models;
using Kern.Realtime.Outbox;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using Microsoft.Extensions.Caching.Hybrid;
using Microsoft.Extensions.Logging;

namespace Kern.Playground.Services;

public interface ITaskOutboxWriter
{
    Task<TaskItem> CreateAsync(string title, string? notes, CancellationToken cancellationToken, string? ownerId = null);
}

internal static partial class TaskOutboxStaging
{
    public static async Task StageSideEffectsAsync(
        TaskItem task,
        IKernOutbox outbox,
        KernJobRegistry jobRegistry,
        KernJobsOptions jobsOptions,
        IKernMailTemplateRenderer templateRenderer,
        KernMailOptions mailOptions,
        System.Data.Common.DbTransaction transaction,
        CancellationToken cancellationToken)
    {
        _ = await outbox.EnqueueJobAsync(
            new AuditTaskCreatedJob(task.Id, task.Title),
            jobRegistry,
            jobsOptions,
            transaction,
            dedupKey: $"task-created:{task.Id}:job",
            cancellationToken: cancellationToken);

        string safeTitle = task.Title.Replace('\r', ' ').Replace('\n', ' ');
        _ = await outbox.SendMailTemplateAsync<TaskCreatedEmail>(
            new KernMailTemplateMessage
            {
                To = [new KernMailAddress("tasks@kern.playground.local", "Playground Team")],
                Subject = $"New task created: {safeTitle}",
            },
            templateRenderer,
            mailOptions,
            new Dictionary<string, object?>
            {
                ["TaskId"] = task.Id,
                ["TaskTitle"] = task.Title,
                ["Notes"] = task.Notes,
            },
            transaction,
            dedupKey: $"task-created:{task.Id}:mail",
            cancellationToken: cancellationToken);

        _ = await outbox.InvalidateAsync(
            "tasks",
            transaction,
            dedupKey: $"task-created:{task.Id}:realtime",
            cancellationToken: cancellationToken);
    }

    public static async Task BestEffortRelayAsync(
        KernOutboxRelayService relay,
        ILogger logger,
        CancellationToken cancellationToken)
    {
        try
        {
            _ = await relay.RelayBatchAsync(cancellationToken);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            // Committed outbox rows remain durable and will be relayed by the background worker.
        }
#pragma warning disable CA1031 // Post-commit relay is best-effort; committed rows remain durable for background delivery.
        catch (Exception ex)
#pragma warning restore CA1031
        {
            LogPostCommitRelayDeferred(logger, ex.GetType().Name);
        }
    }

    [LoggerMessage(
        Level = LogLevel.Warning,
        Message = "Post-commit outbox relay deferred after {ErrorType}; background relay will deliver pending messages.")]
    private static partial void LogPostCommitRelayDeferred(ILogger logger, string errorType);
}

public sealed class PostgresTaskOutboxWriter : ITaskOutboxWriter
{
    private readonly PlaygroundDbContext _dbContext;
    private readonly ITaskRepository _repository;
    private readonly IKernOutbox _outbox;
    private readonly KernJobRegistry _jobRegistry;
    private readonly KernJobsOptions _jobsOptions;
    private readonly IKernMailTemplateRenderer _templateRenderer;
    private readonly KernMailOptions _mailOptions;
    private readonly HybridCache _cache;
    private readonly KernOutboxRelayService _relay;
    private readonly ILogger<PostgresTaskOutboxWriter> _logger;

    public PostgresTaskOutboxWriter(
        PlaygroundDbContext dbContext,
        ITaskRepository repository,
        IKernOutbox outbox,
        KernJobRegistry jobRegistry,
        KernJobsOptions jobsOptions,
        IKernMailTemplateRenderer templateRenderer,
        KernMailOptions mailOptions,
        HybridCache cache,
        KernOutboxRelayService relay,
        ILogger<PostgresTaskOutboxWriter> logger)
    {
        ArgumentNullException.ThrowIfNull(dbContext);
        ArgumentNullException.ThrowIfNull(repository);
        ArgumentNullException.ThrowIfNull(outbox);
        ArgumentNullException.ThrowIfNull(jobRegistry);
        ArgumentNullException.ThrowIfNull(jobsOptions);
        ArgumentNullException.ThrowIfNull(templateRenderer);
        ArgumentNullException.ThrowIfNull(mailOptions);
        ArgumentNullException.ThrowIfNull(cache);
        ArgumentNullException.ThrowIfNull(relay);
        ArgumentNullException.ThrowIfNull(logger);

        _dbContext = dbContext;
        _repository = repository;
        _outbox = outbox;
        _jobRegistry = jobRegistry;
        _jobsOptions = jobsOptions;
        _templateRenderer = templateRenderer;
        _mailOptions = mailOptions;
        _cache = cache;
        _relay = relay;
        _logger = logger;
    }

    public async Task<TaskItem> CreateAsync(string title, string? notes, CancellationToken cancellationToken, string? ownerId = null)
    {
        IExecutionStrategy strategy = _dbContext.Database.CreateExecutionStrategy();
        TaskItem task = await strategy.ExecuteAsync(
            async ct =>
            {
                _dbContext.ChangeTracker.Clear();
                await using IDbContextTransaction transaction = await _dbContext.Database.BeginTransactionAsync(ct);

                TaskItem created = await _repository.AddAsync(title, notes, ct, ownerId);
                await TaskOutboxStaging.StageSideEffectsAsync(
                    created,
                    _outbox,
                    _jobRegistry,
                    _jobsOptions,
                    _templateRenderer,
                    _mailOptions,
                    transaction.GetDbTransaction(),
                    ct);

                await transaction.CommitAsync(ct);
                return created;
            },
            cancellationToken);

        await TaskStatsCache.InvalidateAsync(_cache, cancellationToken);
        await TaskOutboxStaging.BestEffortRelayAsync(_relay, _logger, cancellationToken);
        return task;
    }
}

public sealed class InMemoryTaskOutboxWriter : ITaskOutboxWriter
{
    private readonly ITaskRepository _repository;
    private readonly InMemoryOutboxStore _outboxStore;
    private readonly IKernOutbox _outbox;
    private readonly KernJobRegistry _jobRegistry;
    private readonly KernJobsOptions _jobsOptions;
    private readonly IKernMailTemplateRenderer _templateRenderer;
    private readonly KernMailOptions _mailOptions;
    private readonly HybridCache _cache;
    private readonly KernOutboxRelayService _relay;
    private readonly ILogger<InMemoryTaskOutboxWriter> _logger;

    public InMemoryTaskOutboxWriter(
        ITaskRepository repository,
        InMemoryOutboxStore outboxStore,
        IKernOutbox outbox,
        KernJobRegistry jobRegistry,
        KernJobsOptions jobsOptions,
        IKernMailTemplateRenderer templateRenderer,
        KernMailOptions mailOptions,
        HybridCache cache,
        KernOutboxRelayService relay,
        ILogger<InMemoryTaskOutboxWriter> logger)
    {
        ArgumentNullException.ThrowIfNull(repository);
        ArgumentNullException.ThrowIfNull(outboxStore);
        ArgumentNullException.ThrowIfNull(outbox);
        ArgumentNullException.ThrowIfNull(jobRegistry);
        ArgumentNullException.ThrowIfNull(jobsOptions);
        ArgumentNullException.ThrowIfNull(templateRenderer);
        ArgumentNullException.ThrowIfNull(mailOptions);
        ArgumentNullException.ThrowIfNull(cache);
        ArgumentNullException.ThrowIfNull(relay);
        ArgumentNullException.ThrowIfNull(logger);

        _repository = repository;
        _outboxStore = outboxStore;
        _outbox = outbox;
        _jobRegistry = jobRegistry;
        _jobsOptions = jobsOptions;
        _templateRenderer = templateRenderer;
        _mailOptions = mailOptions;
        _cache = cache;
        _relay = relay;
        _logger = logger;
    }

    public async Task<TaskItem> CreateAsync(string title, string? notes, CancellationToken cancellationToken, string? ownerId = null)
    {
        await using InMemoryOutboxTransaction transaction = _outboxStore.BeginTransaction();
        TaskItem task = await _repository.AddAsync(title, notes, cancellationToken, ownerId);
        try
        {
            await TaskOutboxStaging.StageSideEffectsAsync(
                task,
                _outbox,
                _jobRegistry,
                _jobsOptions,
                _templateRenderer,
                _mailOptions,
                transaction,
                cancellationToken);

            await transaction.CommitAsync(cancellationToken);
        }
        catch
        {
            await transaction.RollbackAsync(CancellationToken.None);
            if (_repository is InMemoryTaskRepository inMemoryRepository)
            {
                _ = inMemoryRepository.Remove(task.Id);
            }

            throw;
        }

        await TaskStatsCache.InvalidateAsync(_cache, cancellationToken);
        await TaskOutboxStaging.BestEffortRelayAsync(_relay, _logger, cancellationToken);
        return task;
    }
}
