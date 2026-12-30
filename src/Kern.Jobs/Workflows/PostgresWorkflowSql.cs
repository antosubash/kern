namespace Kern.Jobs.Workflows;

internal static class PostgresWorkflowSql
{
    internal const string CreateRunDbClock =
        "INSERT INTO kern_workflow_runs (" +
        "id, workflow_name, queue, input, status, version, failure_count, max_attempts, " +
        "deduplication_key, created_at, updated_at) " +
        "VALUES (@runId, @workflowName, @queue, @input, 'pending', 0, 0, @maxAttempts, @dedupKey, now(), now()) " +
        "ON CONFLICT (workflow_name, deduplication_key) WHERE deduplication_key IS NOT NULL DO NOTHING " +
        "RETURNING id;";

    internal const string CreateRunClientClock =
        "INSERT INTO kern_workflow_runs (" +
        "id, workflow_name, queue, input, status, version, failure_count, max_attempts, " +
        "deduplication_key, created_at, updated_at) " +
        "VALUES (@runId, @workflowName, @queue, @input, 'pending', 0, 0, @maxAttempts, @dedupKey, @now, @now) " +
        "ON CONFLICT (workflow_name, deduplication_key) WHERE deduplication_key IS NOT NULL DO NOTHING " +
        "RETURNING id;";

    internal const string SelectDedupRunId =
        "SELECT id FROM kern_workflow_runs WHERE workflow_name = @workflowName AND deduplication_key = @dedupKey;";

    internal const string AcquireLeaseDbClock =
        "UPDATE kern_workflow_runs SET status = 'running', lease_token = gen_random_uuid(), " +
        "leased_by = @workerId, lease_until = now() + make_interval(secs => @leaseSeconds), " +
        "version = version + 1, updated_at = now() " +
        "WHERE id = @runId AND status IN ('pending','running','sleeping','waiting') " +
        "AND (lease_until IS NULL OR lease_until <= now()) " +
        "RETURNING id, workflow_name, queue, input::text, version, lease_token, lease_until, now();";

    internal const string AcquireLeaseClientClock =
        "UPDATE kern_workflow_runs SET status = 'running', lease_token = gen_random_uuid(), " +
        "leased_by = @workerId, lease_until = @now + make_interval(secs => @leaseSeconds), " +
        "version = version + 1, updated_at = @now " +
        "WHERE id = @runId AND status IN ('pending','running','sleeping','waiting') " +
        "AND (lease_until IS NULL OR lease_until <= @now) " +
        "RETURNING id, workflow_name, queue, input::text, version, lease_token, lease_until, @now;";

    internal const string SelectStepsByRunId =
        "SELECT run_id, sequence, step_key, step_kind, output::text, completed_at " +
        "FROM kern_workflow_steps WHERE run_id = @runId ORDER BY sequence ASC;";

    internal const string SelectTokensByRunId =
        "SELECT token_id, run_id, sequence, step_key, status, payload::text, expires_at, created_at, resolved_at " +
        "FROM kern_workflow_tokens WHERE run_id = @runId ORDER BY sequence ASC;";

    internal const string RenewLeaseDbClock =
        "UPDATE kern_workflow_runs SET lease_until = now() + make_interval(secs => @leaseSeconds), updated_at = now() " +
        "WHERE id = @runId AND lease_token = @leaseToken AND status = 'running';";

    internal const string RenewLeaseClientClock =
        "UPDATE kern_workflow_runs SET lease_until = @now + make_interval(secs => @leaseSeconds), updated_at = @now " +
        "WHERE id = @runId AND lease_token = @leaseToken AND status = 'running';";

    internal const string TouchRunVersionDbClock =
        "UPDATE kern_workflow_runs SET version = version + 1, updated_at = now() " +
        "WHERE id = @runId AND lease_token = @leaseToken AND status = 'running';";

    internal const string TouchRunVersionClientClock =
        "UPDATE kern_workflow_runs SET version = version + 1, updated_at = @now " +
        "WHERE id = @runId AND lease_token = @leaseToken AND status = 'running';";

    internal const string InsertStepDbClock =
        "INSERT INTO kern_workflow_steps (run_id, sequence, step_key, step_kind, output, completed_at) " +
        "VALUES (@runId, @sequence, @stepKey, @stepKind, @output, now());";

    internal const string InsertStepClientClock =
        "INSERT INTO kern_workflow_steps (run_id, sequence, step_key, step_kind, output, completed_at) " +
        "VALUES (@runId, @sequence, @stepKey, @stepKind, @output, @now);";

    internal const string SuspendSleepRelativeDbClock =
        "UPDATE kern_workflow_runs SET status = 'sleeping', " +
        "wake_at = now() + make_interval(secs => @delaySeconds), " +
        "lease_token = NULL, leased_by = NULL, lease_until = NULL, version = version + 1, updated_at = now() " +
        "WHERE id = @runId AND lease_token = @leaseToken AND status = 'running' RETURNING wake_at;";

    internal const string SuspendSleepRelativeClientClock =
        "UPDATE kern_workflow_runs SET status = 'sleeping', " +
        "wake_at = @now + make_interval(secs => @delaySeconds), " +
        "lease_token = NULL, leased_by = NULL, lease_until = NULL, version = version + 1, updated_at = @now " +
        "WHERE id = @runId AND lease_token = @leaseToken AND status = 'running' RETURNING wake_at;";

    internal const string SuspendSleepAbsoluteDbClock =
        "UPDATE kern_workflow_runs SET status = 'sleeping', wake_at = @wakeAt, " +
        "lease_token = NULL, leased_by = NULL, lease_until = NULL, version = version + 1, updated_at = now() " +
        "WHERE id = @runId AND lease_token = @leaseToken AND status = 'running' RETURNING wake_at;";

    internal const string SuspendSleepAbsoluteClientClock =
        "UPDATE kern_workflow_runs SET status = 'sleeping', wake_at = @wakeAt, " +
        "lease_token = NULL, leased_by = NULL, lease_until = NULL, version = version + 1, updated_at = @now " +
        "WHERE id = @runId AND lease_token = @leaseToken AND status = 'running' RETURNING wake_at;";

    internal const string SelectExpiresAtDbClock =
        "SELECT now() + make_interval(secs => @timeoutSeconds);";

    internal const string SelectExpiresAtClientClock =
        "SELECT @now + make_interval(secs => @timeoutSeconds);";

    internal const string SelectExistingTokenExpiresAt =
        "SELECT expires_at FROM kern_workflow_tokens WHERE token_id = @tokenId AND run_id = @runId;";

    internal const string SuspendWaitDbClock =
        "UPDATE kern_workflow_runs SET status = 'waiting', wake_at = @expiresAt, " +
        "lease_token = NULL, leased_by = NULL, lease_until = NULL, version = version + 1, updated_at = now() " +
        "WHERE id = @runId AND lease_token = @leaseToken AND status = 'running';";

    internal const string SuspendWaitClientClock =
        "UPDATE kern_workflow_runs SET status = 'waiting', wake_at = @expiresAt, " +
        "lease_token = NULL, leased_by = NULL, lease_until = NULL, version = version + 1, updated_at = @now " +
        "WHERE id = @runId AND lease_token = @leaseToken AND status = 'running';";

    internal const string InsertTokenDbClock =
        "INSERT INTO kern_workflow_tokens (token_id, run_id, sequence, step_key, status, expires_at, created_at) " +
        "VALUES (@tokenId, @runId, @sequence, @stepKey, 'pending', @expiresAt, now()) " +
        "ON CONFLICT (token_id) DO NOTHING;";

    internal const string InsertTokenClientClock =
        "INSERT INTO kern_workflow_tokens (token_id, run_id, sequence, step_key, status, expires_at, created_at) " +
        "VALUES (@tokenId, @runId, @sequence, @stepKey, 'pending', @expiresAt, @now) " +
        "ON CONFLICT (token_id) DO NOTHING;";

    internal const string MarkTokenExpired =
        "UPDATE kern_workflow_tokens SET status = 'expired' " +
        "WHERE token_id = @tokenId AND run_id = @runId AND status = 'pending';";

    internal const string CompleteRunDbClock =
        "UPDATE kern_workflow_runs SET status = 'completed', completed_at = now(), wake_at = NULL, " +
        "lease_token = NULL, leased_by = NULL, lease_until = NULL, version = version + 1, updated_at = now() " +
        "WHERE id = @runId AND lease_token = @leaseToken AND status = 'running';";

    internal const string CompleteRunClientClock =
        "UPDATE kern_workflow_runs SET status = 'completed', completed_at = @now, wake_at = NULL, " +
        "lease_token = NULL, leased_by = NULL, lease_until = NULL, version = version + 1, updated_at = @now " +
        "WHERE id = @runId AND lease_token = @leaseToken AND status = 'running';";

    internal const string FailRunPermanentlyDbClock =
        "UPDATE kern_workflow_runs SET status = 'failed', failure_type = @failureType, " +
        "failure_message = @failureMessage, completed_at = now(), wake_at = NULL, " +
        "lease_token = NULL, leased_by = NULL, lease_until = NULL, version = version + 1, updated_at = now() " +
        "WHERE id = @runId AND lease_token = @leaseToken AND status = 'running';";

    internal const string FailRunPermanentlyClientClock =
        "UPDATE kern_workflow_runs SET status = 'failed', failure_type = @failureType, " +
        "failure_message = @failureMessage, completed_at = @now, wake_at = NULL, " +
        "lease_token = NULL, leased_by = NULL, lease_until = NULL, version = version + 1, updated_at = @now " +
        "WHERE id = @runId AND lease_token = @leaseToken AND status = 'running';";

    internal const string RecordFailureDbClock =
        "UPDATE kern_workflow_runs SET failure_count = failure_count + 1, failure_type = @failureType, " +
        "failure_message = @failureMessage, " +
        "status = CASE WHEN failure_count + 1 >= @maxAttempts THEN 'failed' ELSE 'pending' END, " +
        "completed_at = CASE WHEN failure_count + 1 >= @maxAttempts THEN now() ELSE NULL END, " +
        "wake_at = NULL, lease_token = NULL, leased_by = NULL, lease_until = NULL, " +
        "version = version + 1, updated_at = now() " +
        "WHERE id = @runId AND lease_token = @leaseToken AND status = 'running' " +
        "RETURNING status, failure_count;";

    internal const string RecordFailureClientClock =
        "UPDATE kern_workflow_runs SET failure_count = failure_count + 1, failure_type = @failureType, " +
        "failure_message = @failureMessage, " +
        "status = CASE WHEN failure_count + 1 >= @maxAttempts THEN 'failed' ELSE 'pending' END, " +
        "completed_at = CASE WHEN failure_count + 1 >= @maxAttempts THEN @now ELSE NULL END, " +
        "wake_at = NULL, lease_token = NULL, leased_by = NULL, lease_until = NULL, " +
        "version = version + 1, updated_at = @now " +
        "WHERE id = @runId AND lease_token = @leaseToken AND status = 'running' " +
        "RETURNING status, failure_count;";

    internal const string LockRunForTokenUpdateDbClock =
        "SELECT id, status, now() FROM kern_workflow_runs " +
        "WHERE id = (SELECT run_id FROM kern_workflow_tokens WHERE token_id = @tokenId) FOR UPDATE;";

    internal const string LockRunForTokenUpdateClientClock =
        "SELECT id, status, @now FROM kern_workflow_runs " +
        "WHERE id = (SELECT run_id FROM kern_workflow_tokens WHERE token_id = @tokenId) FOR UPDATE;";

    internal const string SelectTokenRowForUpdate =
        "SELECT status, expires_at FROM kern_workflow_tokens WHERE token_id = @tokenId AND run_id = @runId FOR UPDATE;";

    internal const string ResolveTokenRowDbClock =
        "UPDATE kern_workflow_tokens SET status = 'resolved', payload = @payload, resolved_at = now() " +
        "WHERE token_id = @tokenId;";

    internal const string ResolveTokenRowClientClock =
        "UPDATE kern_workflow_tokens SET status = 'resolved', payload = @payload, resolved_at = @now " +
        "WHERE token_id = @tokenId;";

    internal const string WakeRunFromWaitDbClock =
        "UPDATE kern_workflow_runs " +
        "SET status = CASE WHEN status = 'waiting' THEN 'pending' ELSE status END, " +
        "wake_at = CASE WHEN status = 'waiting' THEN NULL ELSE wake_at END, " +
        "version = version + 1, updated_at = now() " +
        "WHERE id = @runId;";

    internal const string WakeRunFromWaitClientClock =
        "UPDATE kern_workflow_runs " +
        "SET status = CASE WHEN status = 'waiting' THEN 'pending' ELSE status END, " +
        "wake_at = CASE WHEN status = 'waiting' THEN NULL ELSE wake_at END, " +
        "version = version + 1, updated_at = @now " +
        "WHERE id = @runId;";

    internal const string CancelRunDbClock =
        "UPDATE kern_workflow_runs SET status = 'cancelled', completed_at = now(), wake_at = NULL, " +
        "lease_token = NULL, leased_by = NULL, lease_until = NULL, version = version + 1, updated_at = now() " +
        "WHERE id = @runId AND status IN ('pending','running','sleeping','waiting');";

    internal const string CancelRunClientClock =
        "UPDATE kern_workflow_runs SET status = 'cancelled', completed_at = @now, wake_at = NULL, " +
        "lease_token = NULL, leased_by = NULL, lease_until = NULL, version = version + 1, updated_at = @now " +
        "WHERE id = @runId AND status IN ('pending','running','sleeping','waiting');";

    internal const string CancelPendingTokens =
        "UPDATE kern_workflow_tokens SET status = 'cancelled' WHERE run_id = @runId AND status = 'pending';";

    internal const string SelectRunSummary =
        "SELECT id, workflow_name, queue, status, version, created_at, updated_at, " +
        "wake_at, completed_at, failure_type, failure_message " +
        "FROM kern_workflow_runs WHERE id = @runId;";

    internal const string ListRunsAll =
        "SELECT id, workflow_name, queue, status, version, created_at, updated_at, " +
        "wake_at, completed_at, failure_type, failure_message " +
        "FROM kern_workflow_runs ORDER BY updated_at DESC, id DESC LIMIT @limit;";

    internal const string ListRunsByStatus =
        "SELECT id, workflow_name, queue, status, version, created_at, updated_at, " +
        "wake_at, completed_at, failure_type, failure_message " +
        "FROM kern_workflow_runs WHERE status = @status ORDER BY updated_at DESC, id DESC LIMIT @limit;";

    internal static string ToDbStatus(WorkflowStatus status) => status switch
    {
        WorkflowStatus.Pending => "pending",
        WorkflowStatus.Running => "running",
        WorkflowStatus.Sleeping => "sleeping",
        WorkflowStatus.Waiting => "waiting",
        WorkflowStatus.Completed => "completed",
        WorkflowStatus.Failed => "failed",
        WorkflowStatus.Cancelled => "cancelled",
        _ => throw new ArgumentOutOfRangeException(nameof(status), status, "Unknown workflow status."),
    };

    internal static WorkflowStatus ParseStatus(string status) => status switch
    {
        "pending" => WorkflowStatus.Pending,
        "running" => WorkflowStatus.Running,
        "sleeping" => WorkflowStatus.Sleeping,
        "waiting" => WorkflowStatus.Waiting,
        "completed" => WorkflowStatus.Completed,
        "failed" => WorkflowStatus.Failed,
        "cancelled" => WorkflowStatus.Cancelled,
        _ => throw new InvalidOperationException("Database returned an unrecognized workflow status."),
    };
}
