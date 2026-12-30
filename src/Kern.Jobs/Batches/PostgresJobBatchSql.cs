namespace Kern.Jobs.Batches;

internal static class PostgresJobBatchSql
{
    public const string InsertBatchDbClock = """
        INSERT INTO kern_job_batches (
            id, name, mode, status, allow_failures, total_jobs, pending_jobs, completed_jobs, failed_jobs,
            then_callback, catch_callback, finally_callback, created_at, updated_at)
        VALUES (
            @id, @name, @mode, 'pending', @allowFailures, @totalJobs, @totalJobs, 0, 0,
            @thenCb, @catchCb, @finallyCb, now(), now())
        RETURNING created_at;
        """;

    public const string InsertBatchClientClock = """
        INSERT INTO kern_job_batches (
            id, name, mode, status, allow_failures, total_jobs, pending_jobs, completed_jobs, failed_jobs,
            then_callback, catch_callback, finally_callback, created_at, updated_at)
        VALUES (
            @id, @name, @mode, 'pending', @allowFailures, @totalJobs, @totalJobs, 0, 0,
            @thenCb, @catchCb, @finallyCb, @now, @now)
        RETURNING created_at;
        """;

    public const string InsertItemsBulk = """
        INSERT INTO kern_job_batch_items (batch_id, sequence, queue, job_type, payload, max_attempts, status)
        SELECT @batchId, s, q, jt, p, ma, 'pending'
        FROM unnest(@sequences, @queues, @jobTypes, @payloads, @maxAttempts) AS t(s, q, jt, p, ma);
        """;

    public const string SelectBatch = """
        SELECT id, name, mode, status, allow_failures, total_jobs, pending_jobs, completed_jobs, failed_jobs,
            then_callback::text, catch_callback::text, finally_callback::text,
            then_dispatched, catch_dispatched, finally_dispatched,
            created_at, updated_at, finished_at, cancelled_at
        FROM kern_job_batches WHERE id = @id;
        """;

    public const string SelectBatchForUpdate = """
        SELECT id, name, mode, status, allow_failures, total_jobs, pending_jobs, completed_jobs, failed_jobs,
            then_callback::text, catch_callback::text, finally_callback::text,
            then_dispatched, catch_dispatched, finally_dispatched,
            created_at, updated_at, finished_at, cancelled_at
        FROM kern_job_batches WHERE id = @id FOR UPDATE;
        """;

    public const string SelectItem = """
        SELECT batch_id, sequence, queue, job_type, payload::text, max_attempts, status,
            queue_job_id, failure_type, failure_message, completed_at
        FROM kern_job_batch_items WHERE batch_id = @batchId AND sequence = @sequence;
        """;

    public const string SelectItemForUpdate = """
        SELECT batch_id, sequence, queue, job_type, payload::text, max_attempts, status,
            queue_job_id, failure_type, failure_message, completed_at
        FROM kern_job_batch_items WHERE batch_id = @batchId AND sequence = @sequence FOR UPDATE;
        """;

    public const string SelectItems = """
        SELECT batch_id, sequence, queue, job_type, payload::text, max_attempts, status,
            queue_job_id, failure_type, failure_message, completed_at
        FROM kern_job_batch_items WHERE batch_id = @batchId ORDER BY sequence;
        """;

    public const string SelectNextPendingItem = """
        SELECT batch_id, sequence, queue, job_type, payload::text, max_attempts, status,
            queue_job_id, failure_type, failure_message, completed_at
        FROM kern_job_batch_items
        WHERE batch_id = @batchId AND sequence > @sequence AND status = 'pending'
        ORDER BY sequence LIMIT 1;
        """;

    public const string ListBatchesAll = """
        SELECT id, name, mode, status, allow_failures, total_jobs, pending_jobs, completed_jobs, failed_jobs,
            created_at, finished_at
        FROM kern_job_batches ORDER BY created_at DESC, id DESC LIMIT @limit;
        """;

    public const string ListBatchesByStatus = """
        SELECT id, name, mode, status, allow_failures, total_jobs, pending_jobs, completed_jobs, failed_jobs,
            created_at, finished_at
        FROM kern_job_batches WHERE status = @status ORDER BY created_at DESC, id DESC LIMIT @limit;
        """;

    public const string MarkItemDispatched = """
        UPDATE kern_job_batch_items SET status = 'dispatched', queue_job_id = @queueJobId
        WHERE batch_id = @batchId AND sequence = @sequence AND status = 'pending';
        """;

    public const string MarkBatchRunningDbClock = """
        UPDATE kern_job_batches SET status = 'running', updated_at = now()
        WHERE id = @id AND status = 'pending';
        """;

    public const string MarkBatchRunningClientClock = """
        UPDATE kern_job_batches SET status = 'running', updated_at = @now
        WHERE id = @id AND status = 'pending';
        """;

    public const string CompleteItemDbClock = """
        UPDATE kern_job_batch_items SET status = 'completed', completed_at = now()
        WHERE batch_id = @batchId AND sequence = @sequence;
        """;

    public const string CompleteItemClientClock = """
        UPDATE kern_job_batch_items SET status = 'completed', completed_at = @now
        WHERE batch_id = @batchId AND sequence = @sequence;
        """;

    public const string FailItemDbClock = """
        UPDATE kern_job_batch_items
        SET status = 'failed', failure_type = @failureType, failure_message = @failureMessage, completed_at = now()
        WHERE batch_id = @batchId AND sequence = @sequence;
        """;

    public const string FailItemClientClock = """
        UPDATE kern_job_batch_items
        SET status = 'failed', failure_type = @failureType, failure_message = @failureMessage, completed_at = @now
        WHERE batch_id = @batchId AND sequence = @sequence;
        """;

    public const string SkipPendingItems = """
        UPDATE kern_job_batch_items SET status = 'skipped'
        WHERE batch_id = @batchId AND status = 'pending';
        """;

    public const string UpdateBatchProgressDbClock = """
        UPDATE kern_job_batches
        SET status = @status, pending_jobs = @pendingJobs, completed_jobs = @completedJobs, failed_jobs = @failedJobs,
            updated_at = now(), finished_at = CASE WHEN @finished THEN now() ELSE finished_at END
        WHERE id = @id;
        """;

    public const string UpdateBatchProgressClientClock = """
        UPDATE kern_job_batches
        SET status = @status, pending_jobs = @pendingJobs, completed_jobs = @completedJobs, failed_jobs = @failedJobs,
            updated_at = @now, finished_at = CASE WHEN @finished THEN @now ELSE finished_at END
        WHERE id = @id;
        """;

    public const string CancelBatchDbClock = """
        UPDATE kern_job_batches
        SET status = 'cancelled', pending_jobs = @pendingJobs, cancelled_at = now(), finished_at = now(), updated_at = now()
        WHERE id = @id;
        """;

    public const string CancelBatchClientClock = """
        UPDATE kern_job_batches
        SET status = 'cancelled', pending_jobs = @pendingJobs, cancelled_at = @now, finished_at = @now, updated_at = @now
        WHERE id = @id;
        """;

    public const string MarkThenDispatchedDbClock =
        "UPDATE kern_job_batches SET then_dispatched = true, updated_at = now() WHERE id = @id AND then_dispatched = false;";

    public const string MarkThenDispatchedClientClock =
        "UPDATE kern_job_batches SET then_dispatched = true, updated_at = @now WHERE id = @id AND then_dispatched = false;";

    public const string MarkCatchDispatchedDbClock =
        "UPDATE kern_job_batches SET catch_dispatched = true, updated_at = now() WHERE id = @id AND catch_dispatched = false;";

    public const string MarkCatchDispatchedClientClock =
        "UPDATE kern_job_batches SET catch_dispatched = true, updated_at = @now WHERE id = @id AND catch_dispatched = false;";

    public const string MarkFinallyDispatchedDbClock =
        "UPDATE kern_job_batches SET finally_dispatched = true, updated_at = now() WHERE id = @id AND finally_dispatched = false;";

    public const string MarkFinallyDispatchedClientClock =
        "UPDATE kern_job_batches SET finally_dispatched = true, updated_at = @now WHERE id = @id AND finally_dispatched = false;";
}
