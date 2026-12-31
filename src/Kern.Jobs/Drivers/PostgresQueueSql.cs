namespace Kern.Jobs.Drivers;

internal static class PostgresQueueSql
{
    public const string PushDbClock =
        "INSERT INTO kern_jobs (queue, job_type, payload, max_attempts, available_at, deduplication_key, created_at) " +
        "VALUES (@queue, @jobType, @payload, @maxAttempts, now() + make_interval(secs => @delaySeconds), @dedupKey, now()) " +
        "ON CONFLICT (queue, deduplication_key) WHERE deduplication_key IS NOT NULL DO NOTHING RETURNING id;";

    public const string PushClientClock =
        "INSERT INTO kern_jobs (queue, job_type, payload, max_attempts, available_at, deduplication_key, created_at) " +
        "VALUES (@queue, @jobType, @payload, @maxAttempts, @now + make_interval(secs => @delaySeconds), @dedupKey, @now) " +
        "ON CONFLICT (queue, deduplication_key) WHERE deduplication_key IS NOT NULL DO NOTHING RETURNING id;";

    public const string PushReplaceDbClock =
        "INSERT INTO kern_jobs (queue, job_type, payload, max_attempts, available_at, deduplication_key, created_at) " +
        "VALUES (@queue, @jobType, @payload, @maxAttempts, now() + make_interval(secs => @delaySeconds), @dedupKey, now()) " +
        "ON CONFLICT (queue, deduplication_key) WHERE deduplication_key IS NOT NULL " +
        "DO UPDATE SET job_type = EXCLUDED.job_type, payload = EXCLUDED.payload, " +
        "max_attempts = EXCLUDED.max_attempts, available_at = EXCLUDED.available_at " +
        "WHERE kern_jobs.reserved_until IS NULL RETURNING id;";

    public const string PushReplaceClientClock =
        "INSERT INTO kern_jobs (queue, job_type, payload, max_attempts, available_at, deduplication_key, created_at) " +
        "VALUES (@queue, @jobType, @payload, @maxAttempts, @now + make_interval(secs => @delaySeconds), @dedupKey, @now) " +
        "ON CONFLICT (queue, deduplication_key) WHERE deduplication_key IS NOT NULL " +
        "DO UPDATE SET job_type = EXCLUDED.job_type, payload = EXCLUDED.payload, " +
        "max_attempts = EXCLUDED.max_attempts, available_at = EXCLUDED.available_at " +
        "WHERE kern_jobs.reserved_until IS NULL RETURNING id;";

    public const string PushBulkDbClock =
        "INSERT INTO kern_jobs (queue, job_type, payload, max_attempts, available_at, deduplication_key, created_at) " +
        "SELECT q, jt, p, ma, now() + make_interval(secs => d), dk, now() " +
        "FROM unnest(@queues, @jobTypes, @payloads, @maxAttempts, @delaysSeconds, @dedupKeys) AS t(q, jt, p, ma, d, dk) " +
        "ON CONFLICT (queue, deduplication_key) WHERE deduplication_key IS NOT NULL DO NOTHING;";

    public const string PushBulkClientClock =
        "INSERT INTO kern_jobs (queue, job_type, payload, max_attempts, available_at, deduplication_key, created_at) " +
        "SELECT q, jt, p, ma, @now + make_interval(secs => d), dk, @now " +
        "FROM unnest(@queues, @jobTypes, @payloads, @maxAttempts, @delaysSeconds, @dedupKeys) AS t(q, jt, p, ma, d, dk) " +
        "ON CONFLICT (queue, deduplication_key) WHERE deduplication_key IS NOT NULL DO NOTHING;";

    public const string FindByDeduplicationKey =
        "SELECT id FROM kern_jobs WHERE queue = @queue AND deduplication_key = @dedupKey LIMIT 1;";

    public const string ReserveBatchDbClock =
        "WITH next_jobs AS (" +
        "SELECT id FROM kern_jobs " +
        "WHERE queue = @queue AND reserved_until IS NULL AND available_at <= now() " +
        "ORDER BY available_at, id FOR UPDATE SKIP LOCKED LIMIT @batchSize) " +
        "UPDATE kern_jobs AS j " +
        "SET reserved_until = now() + make_interval(secs => @leaseSeconds), " +
        "reserved_by = @workerId, lease_token = gen_random_uuid(), attempts = j.attempts + 1 " +
        "FROM next_jobs WHERE j.id = next_jobs.id " +
        "RETURNING j.id, j.queue, j.job_type, j.payload::text, j.attempts, j.max_attempts, j.lease_token, j.reserved_until;";

    public const string ReserveBatchClientClock =
        "WITH next_jobs AS (" +
        "SELECT id FROM kern_jobs " +
        "WHERE queue = @queue AND reserved_until IS NULL AND available_at <= @now " +
        "ORDER BY available_at, id FOR UPDATE SKIP LOCKED LIMIT @batchSize) " +
        "UPDATE kern_jobs AS j " +
        "SET reserved_until = @now + make_interval(secs => @leaseSeconds), " +
        "reserved_by = @workerId, lease_token = gen_random_uuid(), attempts = j.attempts + 1 " +
        "FROM next_jobs WHERE j.id = next_jobs.id " +
        "RETURNING j.id, j.queue, j.job_type, j.payload::text, j.attempts, j.max_attempts, j.lease_token, j.reserved_until;";

    public const string ReapExpiredDbClock =
        "UPDATE kern_jobs SET reserved_until = NULL, reserved_by = NULL, lease_token = NULL " +
        "WHERE reserved_until IS NOT NULL AND reserved_until <= now();";

    public const string ReapExpiredClientClock =
        "UPDATE kern_jobs SET reserved_until = NULL, reserved_by = NULL, lease_token = NULL " +
        "WHERE reserved_until IS NOT NULL AND reserved_until <= @now;";

    public const string RenewLeaseDbClock =
        "UPDATE kern_jobs SET reserved_until = now() + make_interval(secs => @leaseSeconds) " +
        "WHERE id = @id AND lease_token = @leaseToken;";

    public const string RenewLeaseClientClock =
        "UPDATE kern_jobs SET reserved_until = @now + make_interval(secs => @leaseSeconds) " +
        "WHERE id = @id AND lease_token = @leaseToken;";

    public const string Ack =
        "DELETE FROM kern_jobs WHERE id = @id AND lease_token = @leaseToken;";

    public const string ReleaseDbClock =
        "UPDATE kern_jobs SET reserved_until = NULL, reserved_by = NULL, lease_token = NULL, " +
        "available_at = now() + make_interval(secs => @delaySeconds), " +
        "attempts = CASE WHEN @preserveAttempt THEN GREATEST(attempts - 1, 0) ELSE attempts END " +
        "WHERE id = @id AND lease_token = @leaseToken;";

    public const string ReleaseClientClock =
        "UPDATE kern_jobs SET reserved_until = NULL, reserved_by = NULL, lease_token = NULL, " +
        "available_at = @now + make_interval(secs => @delaySeconds), " +
        "attempts = CASE WHEN @preserveAttempt THEN GREATEST(attempts - 1, 0) ELSE attempts END " +
        "WHERE id = @id AND lease_token = @leaseToken;";

    public const string DeleteForFail =
        "DELETE FROM kern_jobs WHERE id = @id AND lease_token = @leaseToken " +
        "RETURNING queue, job_type, payload::text, attempts;";

    public const string InsertFailedDbClock =
        "INSERT INTO kern_failed_jobs (queue, job_type, payload, exception_type, exception_message, attempts, failed_at) " +
        "VALUES (@queue, @jobType, @payload, @exceptionType, @exceptionMessage, @attempts, now());";

    public const string InsertFailedClientClock =
        "INSERT INTO kern_failed_jobs (queue, job_type, payload, exception_type, exception_message, attempts, failed_at) " +
        "VALUES (@queue, @jobType, @payload, @exceptionType, @exceptionMessage, @attempts, @now);";

    public const string GetSizesDbClock =
        "SELECT " +
        "COUNT(*) FILTER (WHERE reserved_until IS NULL AND available_at <= now()), " +
        "COUNT(*) FILTER (WHERE reserved_until IS NULL AND available_at > now()), " +
        "COUNT(*) FILTER (WHERE reserved_until IS NOT NULL), " +
        "(SELECT COUNT(*) FROM kern_failed_jobs WHERE queue = @queue) " +
        "FROM kern_jobs WHERE queue = @queue;";

    public const string GetSizesClientClock =
        "SELECT " +
        "COUNT(*) FILTER (WHERE reserved_until IS NULL AND available_at <= @now), " +
        "COUNT(*) FILTER (WHERE reserved_until IS NULL AND available_at > @now), " +
        "COUNT(*) FILTER (WHERE reserved_until IS NOT NULL), " +
        "(SELECT COUNT(*) FROM kern_failed_jobs WHERE queue = @queue) " +
        "FROM kern_jobs WHERE queue = @queue;";

    public const string GetFailed =
        "SELECT id, queue, job_type, payload::text, exception_type, exception_message, attempts, failed_at " +
        "FROM kern_failed_jobs ORDER BY failed_at DESC, id DESC LIMIT @limit;";

    public const string RetryFailedSingleDbClock =
        "WITH moved AS (DELETE FROM kern_failed_jobs WHERE id = @id RETURNING queue, job_type, payload, attempts) " +
        "INSERT INTO kern_jobs (queue, job_type, payload, attempts, max_attempts, available_at, created_at) " +
        "SELECT queue, job_type, payload, 0, GREATEST(attempts, 3), now(), now() FROM moved;";

    public const string RetryFailedSingleClientClock =
        "WITH moved AS (DELETE FROM kern_failed_jobs WHERE id = @id RETURNING queue, job_type, payload, attempts) " +
        "INSERT INTO kern_jobs (queue, job_type, payload, attempts, max_attempts, available_at, created_at) " +
        "SELECT queue, job_type, payload, 0, GREATEST(attempts, 3), @now, @now FROM moved;";

    public const string RetryFailedAllDbClock =
        "WITH moved AS (DELETE FROM kern_failed_jobs RETURNING queue, job_type, payload, attempts) " +
        "INSERT INTO kern_jobs (queue, job_type, payload, attempts, max_attempts, available_at, created_at) " +
        "SELECT queue, job_type, payload, 0, GREATEST(attempts, 3), now(), now() FROM moved;";

    public const string RetryFailedAllClientClock =
        "WITH moved AS (DELETE FROM kern_failed_jobs RETURNING queue, job_type, payload, attempts) " +
        "INSERT INTO kern_jobs (queue, job_type, payload, attempts, max_attempts, available_at, created_at) " +
        "SELECT queue, job_type, payload, 0, GREATEST(attempts, 3), @now, @now FROM moved;";

    public const string ForgetFailedSingle = "DELETE FROM kern_failed_jobs WHERE id = @id;";

    public const string ForgetFailedAll = "DELETE FROM kern_failed_jobs;";

    public const string ClearQueue = "DELETE FROM kern_jobs WHERE queue = @queue;";
}
