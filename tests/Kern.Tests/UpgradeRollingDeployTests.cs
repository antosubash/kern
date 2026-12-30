using System.Net;
using System.Security.Claims;
using System.Text.Json;
using System.Xml.Linq;
using Kern.AI.Stores;
using Kern.Auth;
using Kern.Auth.Stores;
using Kern.Cache;
using Kern.Cache.Stores;
using Kern.Data.Testing;
using Kern.Jobs;
using Kern.Jobs.Drivers;
using Kern.Jobs.Scheduling;
using Kern.Jobs.Workflows;
using Kern.RateLimiting.Stores;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Time.Testing;
using Npgsql;
using NpgsqlTypes;

namespace Kern.Tests;

public sealed class UpgradeRollingDeployTests
{
    private const string _defaultPostgresConnectionString =
        "Host=127.0.0.1;Port=5432;Database=kern;Username=kern;Password=kern";

    private const string _applicationName = "UpgradeRollingTest";
    private const string _queueName = "default";
    private const string _jobType = "rolling-probe";

    private static readonly DateTimeOffset _fixedNow = new(2026, 12, 30, 12, 0, 0, TimeSpan.Zero);
    private static readonly byte[] _ticketBytes = "legacy-serialized-auth-ticket"u8.ToArray();

    [Fact]
    public async Task RollingDeploy_SharedPostgres_KeepsAuthCookiesValidAndDrainsJobsAcrossHosts()
    {
        CancellationToken cancellationToken = TestContext.Current.CancellationToken;
        await using KernPostgresTestDatabase database = await KernPostgresTestDatabase.CreateAsync(
            GetAdminConnectionString(),
            cancellationToken: cancellationToken);

        await using WebApplication hostA = await StartNodeAsync(database.ConnectionString, "node-a", cancellationToken);
        HttpClient clientA = hostA.GetTestServer().CreateClient();

        string cookieFromA = await SignInAsync(clientA, "alice-before-rollout", cancellationToken);
        Assert.Equal("alice-before-rollout", await GetAuthenticatedUserAsync(clientA, cookieFromA, cancellationToken));

        FakeTimeProvider timeProvider = new(_fixedNow);
        await using PostgresQueueDriver queueA = new(database.ConnectionString, timeProvider, useClientClock: true);
        await queueA.EnsureSchemaAsync(cancellationToken);

        QueueEnqueueResult enqueuedByA = await queueA.PushAsync(
            new QueueEnqueueItem(
                _queueName,
                _jobType,
                "{\"origin\":\"node-a\"}",
                MaxAttempts: 3,
                Delay: TimeSpan.Zero,
                DeduplicationKey: "rolling-job-a"),
            cancellationToken);
        Assert.True(enqueuedByA.Enqueued);
        Assert.NotNull(enqueuedByA.JobId);

        // Start a second independent host simulating an upgraded node joining the cluster.
        await using WebApplication hostB = await StartNodeAsync(database.ConnectionString, "node-b", cancellationToken);
        HttpClient clientB = hostB.GetTestServer().CreateClient();

        Assert.Equal("alice-before-rollout", await GetAuthenticatedUserAsync(clientB, cookieFromA, cancellationToken));

        await using PostgresQueueDriver queueB = new(database.ConnectionString, timeProvider, useClientClock: true);
        await queueB.EnsureSchemaAsync(cancellationToken);

        IReadOnlyList<ReservedJob> reservedByB = await queueB.ReserveBatchAsync(
            _queueName,
            batchSize: 1,
            lease: TimeSpan.FromMinutes(1),
            workerId: "worker-node-b",
            cancellationToken);
        ReservedJob jobFromA = Assert.Single(reservedByB);
        Assert.Equal(enqueuedByA.JobId, jobFromA.Id);
        using (JsonDocument doc = JsonDocument.Parse(jobFromA.PayloadJson))
        {
            Assert.Equal("node-a", doc.RootElement.GetProperty("origin").GetString());
        }

        Assert.True(await queueB.AckAsync(jobFromA.Id, jobFromA.LeaseToken, cancellationToken));

        // Verify reverse compatibility while both nodes overlap side by side.
        string cookieFromB = await SignInAsync(clientB, "bob-during-rollout", cancellationToken);
        Assert.Equal("bob-during-rollout", await GetAuthenticatedUserAsync(clientA, cookieFromB, cancellationToken));

        QueueEnqueueResult enqueuedByB = await queueB.PushAsync(
            new QueueEnqueueItem(
                _queueName,
                _jobType,
                "{\"origin\":\"node-b\"}",
                MaxAttempts: 3,
                Delay: TimeSpan.Zero,
                DeduplicationKey: "rolling-job-b"),
            cancellationToken);
        Assert.True(enqueuedByB.Enqueued);
        Assert.NotNull(enqueuedByB.JobId);

        IReadOnlyList<ReservedJob> reservedByA = await queueA.ReserveBatchAsync(
            _queueName,
            batchSize: 1,
            lease: TimeSpan.FromMinutes(1),
            workerId: "worker-node-a",
            cancellationToken);
        ReservedJob jobFromB = Assert.Single(reservedByA);
        Assert.Equal(enqueuedByB.JobId, jobFromB.Id);
        Assert.True(await queueA.AckAsync(jobFromB.Id, jobFromB.LeaseToken, cancellationToken));

        QueueSizes sizes = await queueB.GetSizesAsync(_queueName, cancellationToken);
        Assert.Equal(0, sizes.Pending);
        Assert.Equal(0, sizes.Reserved);
        Assert.Equal(0, sizes.Failed);

        await hostB.StopAsync(cancellationToken);
        await hostA.StopAsync(cancellationToken);
    }

    [Fact]
    public async Task AdditiveSchemaUpgrade_FromLegacyAuthTables_PreservesSessionsAndCreatesNewTables()
    {
        CancellationToken cancellationToken = TestContext.Current.CancellationToken;
        await using KernPostgresTestDatabase database = await KernPostgresTestDatabase.CreateAsync(
            GetAdminConnectionString(),
            cancellationToken: cancellationToken);

        Guid legacySessionId = Guid.CreateVersion7();
        const string legacyKeyHash = "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa";
        const string legacyUserId = "user-from-legacy-schema";
        DateTimeOffset expiresAt = _fixedNow.AddHours(2);
        XElement legacyKeyElement = new(
            "key",
            new XAttribute("id", "aaaaaaaa-bbbb-cccc-dddd-eeeeeeeeeeee"),
            new XAttribute("version", "1"));
        string legacyKeyXml = legacyKeyElement.ToString(SaveOptions.DisableFormatting);

        // Seed only the v0.0.1-era auth tables (before kern_api_tokens and kern_auth_tokens existed).
        await using (NpgsqlConnection connection = new(database.ConnectionString))
        {
            await connection.OpenAsync(cancellationToken);
            await using NpgsqlCommand ddl = new("""
                CREATE TABLE kern_auth_sessions (
                    id uuid PRIMARY KEY,
                    session_key_hash text NOT NULL UNIQUE,
                    user_id text NOT NULL,
                    ticket bytea NOT NULL,
                    created_at timestamptz NOT NULL,
                    last_seen_at timestamptz NOT NULL,
                    expires_at timestamptz NOT NULL,
                    revoked_at timestamptz NULL
                );
                CREATE INDEX ix_kern_auth_sessions_user_active
                    ON kern_auth_sessions (user_id, last_seen_at DESC)
                    WHERE revoked_at IS NULL;
                CREATE INDEX ix_kern_auth_sessions_expires
                    ON kern_auth_sessions (expires_at);
                CREATE TABLE kern_data_protection_keys (
                    friendly_name text PRIMARY KEY,
                    xml text NOT NULL,
                    created_at timestamptz NOT NULL
                );
                """, connection);
            await ddl.ExecuteNonQueryAsync(cancellationToken);

            await using NpgsqlCommand insertSession = new("""
                INSERT INTO kern_auth_sessions (
                    id, session_key_hash, user_id, ticket, created_at, last_seen_at, expires_at
                )
                VALUES (@id, @hash, @userId, @ticket, @now, @now, @expires);
                """, connection);
            insertSession.Parameters.Add("id", NpgsqlDbType.Uuid).Value = legacySessionId;
            insertSession.Parameters.Add("hash", NpgsqlDbType.Text).Value = legacyKeyHash;
            insertSession.Parameters.Add("userId", NpgsqlDbType.Text).Value = legacyUserId;
            insertSession.Parameters.Add("ticket", NpgsqlDbType.Bytea).Value = _ticketBytes;
            insertSession.Parameters.Add("now", NpgsqlDbType.TimestampTz).Value = _fixedNow;
            insertSession.Parameters.Add("expires", NpgsqlDbType.TimestampTz).Value = expiresAt;
            await insertSession.ExecuteNonQueryAsync(cancellationToken);

            await using NpgsqlCommand insertKey = new("""
                INSERT INTO kern_data_protection_keys (friendly_name, xml, created_at)
                VALUES (@name, @xml, @now);
                """, connection);
            insertKey.Parameters.Add("name", NpgsqlDbType.Text).Value = "key-legacy";
            insertKey.Parameters.Add("xml", NpgsqlDbType.Text).Value = legacyKeyXml;
            insertKey.Parameters.Add("now", NpgsqlDbType.TimestampTz).Value = _fixedNow;
            await insertKey.ExecuteNonQueryAsync(cancellationToken);
        }

        FakeTimeProvider timeProvider = new(_fixedNow);

        await using PostgresAuthSessionStore upgradedSessionStore = new(database.ConnectionString, timeProvider, useClientClock: true);
        await upgradedSessionStore.EnsureSchemaAsync(cancellationToken);

        AuthSessionRecord? preservedSession = await upgradedSessionStore.GetActiveByKeyHashAsync(legacyKeyHash, cancellationToken);
        Assert.NotNull(preservedSession);
        Assert.Equal(legacySessionId, preservedSession.SessionId);
        Assert.Equal(legacyUserId, preservedSession.UserId);
        Assert.Equal(_ticketBytes, preservedSession.TicketBytes);

        using PostgresDataProtectionKeyRepository upgradedKeyRepo = new(database.ConnectionString, timeProvider);
        XElement preservedKey = Assert.Single(upgradedKeyRepo.GetAllElements());
        Assert.Equal(legacyKeyXml, preservedKey.ToString(SaveOptions.DisableFormatting));

        // Verify the newly added tables exist and accept reads/writes immediately.
        await using PostgresApiTokenStore apiTokenStore = new(database.ConnectionString, timeProvider, useClientClock: true);
        Guid apiTokenId = Guid.CreateVersion7();
        const string apiTokenHash = "bbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbb";
        _ = await apiTokenStore.CreateAsync(apiTokenId, apiTokenHash, legacyUserId, "Post-Upgrade", ["tasks:read"], expiresAt, cancellationToken);
        ApiTokenSummary? apiToken = await apiTokenStore.ValidateAndTouchByHashAsync(apiTokenHash, cancellationToken);
        Assert.NotNull(apiToken);
        Assert.Equal(apiTokenId, apiToken.TokenId);

        await using PostgresAuthTokenStore authTokenStore = new(database.ConnectionString, timeProvider, useClientClock: true);
        Guid authTokenId = Guid.CreateVersion7();
        const string authTokenHash = "cccccccccccccccccccccccccccccccccccccccccccccccccccccccccccccccc";
        _ = await authTokenStore.CreateAsync(authTokenId, authTokenHash, legacyUserId, AuthTokenPurposes.PasswordReset, expiresAt, cancellationToken);
        AuthTokenRecord? consumed = await authTokenStore.ConsumeByHashAsync(authTokenHash, AuthTokenPurposes.PasswordReset, cancellationToken);
        Assert.NotNull(consumed);
        Assert.Equal(authTokenId, consumed.TokenId);
    }

    [Fact]
    public async Task SchemaFastPath_WhileDmlTransactionHoldsRowLocks_CompletesWithoutBlocking()
    {
        CancellationToken cancellationToken = TestContext.Current.CancellationToken;
        await using KernPostgresTestDatabase database = await KernPostgresTestDatabase.CreateAsync(
            GetAdminConnectionString(),
            cancellationToken: cancellationToken);

        FakeTimeProvider timeProvider = new(_fixedNow);
        KernCacheOptions cacheOptions = new()
        {
            KeyPrefix = "fastpath",
            DefaultExpiration = TimeSpan.FromHours(1),
        };

        // Pre-create every subsystem schema so upgraded nodes hit the lock-free to_regclass fast-path.
        await EnsureAllSchemasAsync(database.ConnectionString, cacheOptions, timeProvider, cancellationToken);

        // Hold active DML RowExclusiveLocks across all primary tables without committing.
        await using NpgsqlConnection dmlConnection = new(database.ConnectionString);
        await dmlConnection.OpenAsync(cancellationToken);
        await using NpgsqlTransaction transaction = await dmlConnection.BeginTransactionAsync(cancellationToken);

        await using (NpgsqlCommand lockCmd = new("""
            INSERT INTO kern_jobs (queue, job_type, payload, attempts, max_attempts, available_at, created_at)
            VALUES ('default', 'lock-probe', '{}'::jsonb, 0, 3, now(), now());
            INSERT INTO kern_workflow_runs (id, workflow_name, queue, input, status, version, failure_count, max_attempts, created_at, updated_at)
            VALUES (gen_random_uuid(), 'lock-wf', 'default', '{}'::jsonb, 'pending', 0, 0, 3, now(), now());
            INSERT INTO kern_schedules (name, cron_expression, time_zone, job_type, queue, updated_at)
            VALUES ('lock-sched', '0 * * * *', 'UTC', 'lock-probe', 'default', now());
            INSERT INTO kern_agent_sessions (session_id, agent_name, state, version, created_at, updated_at)
            VALUES ('lock-agent', 'agent', '{}'::json, 1, now(), now());
            INSERT INTO kern_auth_sessions (id, session_key_hash, user_id, ticket, created_at, last_seen_at, expires_at)
            VALUES (gen_random_uuid(), 'dddddddddddddddddddddddddddddddddddddddddddddddddddddddddddddddd', 'u1', '\x01'::bytea, now(), now(), now() + interval '1 hour');
            INSERT INTO kern_cache_entries (key, value, expires_at, updated_at)
            VALUES ('fastpath:lock', '\x01'::bytea, now() + interval '1 hour', now());
            INSERT INTO kern_rate_limits (partition_key, window_start, window_end, hit_count)
            VALUES ('lock-rl', now(), now() + interval '1 minute', 1);
            """, dmlConnection, transaction))
        {
            await lockCmd.ExecuteNonQueryAsync(cancellationToken);
        }

        // Run fresh store EnsureSchemaAsync calls with a tight timeout while DML remains uncommitted.
        using CancellationTokenSource fastPathCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        fastPathCts.CancelAfter(TimeSpan.FromSeconds(5));

        await EnsureAllSchemasAsync(database.ConnectionString, cacheOptions, timeProvider, fastPathCts.Token);

        await transaction.RollbackAsync(cancellationToken);
    }

    private static async Task EnsureAllSchemasAsync(
        string connectionString,
        KernCacheOptions cacheOptions,
        FakeTimeProvider timeProvider,
        CancellationToken cancellationToken)
    {
        await using PostgresQueueDriver queueDriver = new(connectionString, timeProvider, useClientClock: true);
        await queueDriver.EnsureSchemaAsync(cancellationToken);

        await using PostgresWorkflowStore workflowStore = new(connectionString, timeProvider, useClientClock: true);
        await workflowStore.EnsureSchemaAsync(cancellationToken);

        await using PostgresScheduleStore scheduleStore = new(connectionString, timeProvider, useClientClock: true);
        await scheduleStore.EnsureSchemaAsync(cancellationToken);

        await using PostgresAgentSessionStore agentSessionStore = new(connectionString, timeProvider, useClientClock: true);
        await agentSessionStore.EnsureSchemaAsync(cancellationToken);

        await using PostgresAuthSessionStore sessionStore = new(connectionString, timeProvider, useClientClock: true);
        await sessionStore.EnsureSchemaAsync(cancellationToken);

        await using PostgresApiTokenStore apiTokenStore = new(connectionString, timeProvider, useClientClock: true);
        await apiTokenStore.EnsureSchemaAsync(cancellationToken);

        await using PostgresAuthTokenStore authTokenStore = new(connectionString, timeProvider, useClientClock: true);
        await authTokenStore.EnsureSchemaAsync(cancellationToken);

        await using PostgresCacheStore cacheStore = new(connectionString, cacheOptions, timeProvider, useClientClock: true);
        await cacheStore.EnsureSchemaAsync(cancellationToken);

        await using PostgresRateLimitStore rateLimitStore = new(connectionString, timeProvider, useClientClock: true);
        await rateLimitStore.EnsureSchemaAsync(cancellationToken);
    }

    private static async Task<WebApplication> StartNodeAsync(
        string connectionString,
        string nodeName,
        CancellationToken cancellationToken)
    {
        WebApplicationBuilder builder = WebApplication.CreateBuilder();
        builder.WebHost.UseTestServer();

        builder.Services.AddKernAuth(options =>
        {
            options.PostgresConnectionString = connectionString;
            options.ApplicationName = _applicationName;
        });

        WebApplication app = builder.Build();
        app.UseKernAuth();

        app.MapPost("/signin/{userId}", async (
            string userId,
            HttpContext httpContext,
            IKernSessionManager sessionManager) =>
        {
            ClaimsIdentity identity = new(
                [new Claim(ClaimTypes.NameIdentifier, userId)],
                KernAuthDefaults.AuthenticationScheme);
            Guid sessionId = await sessionManager.SignInAsync(
                httpContext,
                new ClaimsPrincipal(identity),
                cancellationToken: httpContext.RequestAborted);
            return Results.Ok(new { sessionId, node = nodeName });
        });

        app.MapGet("/api/me", (HttpContext httpContext) =>
                Results.Ok(new
                {
                    user = httpContext.User.FindFirstValue(ClaimTypes.NameIdentifier),
                    node = nodeName,
                }))
            .RequireAuthorization();

        await app.StartAsync(cancellationToken);
        return app;
    }

    private static async Task<string> SignInAsync(
        HttpClient client,
        string userId,
        CancellationToken cancellationToken)
    {
        using HttpResponseMessage response = await client.PostAsync(
            new Uri($"/signin/{Uri.EscapeDataString(userId)}", UriKind.Relative),
            content: null,
            cancellationToken);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);

        Assert.True(response.Headers.TryGetValues("Set-Cookie", out IEnumerable<string>? values));
        string prefix = $"{KernAuthDefaults.DefaultCookieName}=";
        string setCookie = Assert.Single(values, header => header.StartsWith(prefix, StringComparison.Ordinal));
        int separatorIndex = setCookie.IndexOf(';', StringComparison.Ordinal);
        return separatorIndex >= 0 ? setCookie[..separatorIndex] : setCookie;
    }

    private static async Task<string?> GetAuthenticatedUserAsync(
        HttpClient client,
        string cookieHeader,
        CancellationToken cancellationToken)
    {
        using HttpRequestMessage request = new(HttpMethod.Get, new Uri("/api/me", UriKind.Relative));
        request.Headers.Add("Cookie", cookieHeader);
        using HttpResponseMessage response = await client.SendAsync(request, cancellationToken);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);

        using JsonDocument doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync(cancellationToken));
        return doc.RootElement.GetProperty("user").GetString();
    }

    private static string GetAdminConnectionString()
    {
        string? configured = Environment.GetEnvironmentVariable("KERN_TEST_POSTGRES_URL");
        return string.IsNullOrWhiteSpace(configured) ? _defaultPostgresConnectionString : configured;
    }
}
