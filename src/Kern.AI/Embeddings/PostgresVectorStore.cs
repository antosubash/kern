using System.Text.Json;
using Kern.Data;
using Npgsql;
using NpgsqlTypes;

namespace Kern.AI.Embeddings;

#pragma warning disable CA2100 // All SQL statements are compile-time const literals; all user values are strictly parameterized.
/// <summary>
/// Multi-node PostgreSQL <see cref="IKernVectorStore"/> backed by <c>kern_ai_vectors</c> using
/// <c>double precision[]</c> embeddings and a stored <c>tsvector</c> generated column for native
/// cosine similarity and hybrid FTS+vector ranking with zero external PostgreSQL extensions required.
/// </summary>
public sealed class PostgresVectorStore : IKernVectorStore, IDisposable, IAsyncDisposable
{
    private const string _advisoryLockSql = "SELECT pg_advisory_xact_lock(739182665);";

    private const string _createVectorsTableSql = """
        CREATE TABLE IF NOT EXISTS kern_ai_vectors (
            namespace text NOT NULL DEFAULT 'default',
            id text NOT NULL,
            content text NOT NULL,
            embedding double precision[] NOT NULL,
            embedding_norm double precision NOT NULL,
            dimensions integer NOT NULL CHECK (dimensions > 0),
            metadata jsonb NOT NULL DEFAULT '{}'::jsonb,
            search_vector tsvector GENERATED ALWAYS AS (to_tsvector('english', coalesce(content, ''))) STORED,
            created_at timestamptz NOT NULL,
            updated_at timestamptz NOT NULL,
            PRIMARY KEY (namespace, id)
        );
        """;

    private const string _createSearchIndexSql =
        "CREATE INDEX IF NOT EXISTS ix_kern_ai_vectors_search " +
        "ON kern_ai_vectors USING gin (search_vector);";

    private const string _createNamespaceDimensionsIndexSql =
        "CREATE INDEX IF NOT EXISTS ix_kern_ai_vectors_ns_dims " +
        "ON kern_ai_vectors (namespace, dimensions);";

    private const string _schemaExistsSql = """
        SELECT
            to_regclass('kern_ai_vectors') IS NOT NULL
            AND to_regclass('ix_kern_ai_vectors_search') IS NOT NULL
            AND to_regclass('ix_kern_ai_vectors_ns_dims') IS NOT NULL;
        """;

    private const string _upsertDbClockSql = """
        INSERT INTO kern_ai_vectors (
            namespace, id, content, embedding, embedding_norm, dimensions, metadata, created_at, updated_at
        )
        VALUES (
            @namespace, @id, @content, @embedding, @embedding_norm, @dimensions, @metadata::jsonb, now(), now()
        )
        ON CONFLICT (namespace, id) DO UPDATE SET
            content = EXCLUDED.content,
            embedding = EXCLUDED.embedding,
            embedding_norm = EXCLUDED.embedding_norm,
            dimensions = EXCLUDED.dimensions,
            metadata = EXCLUDED.metadata,
            updated_at = now();
        """;

    private const string _upsertClientClockSql = """
        INSERT INTO kern_ai_vectors (
            namespace, id, content, embedding, embedding_norm, dimensions, metadata, created_at, updated_at
        )
        VALUES (
            @namespace, @id, @content, @embedding, @embedding_norm, @dimensions, @metadata::jsonb, @now, @now
        )
        ON CONFLICT (namespace, id) DO UPDATE SET
            content = EXCLUDED.content,
            embedding = EXCLUDED.embedding,
            embedding_norm = EXCLUDED.embedding_norm,
            dimensions = EXCLUDED.dimensions,
            metadata = EXCLUDED.metadata,
            updated_at = @now;
        """;

    private const string _getVectorSql = """
        SELECT id, content, embedding, metadata::text, namespace
        FROM kern_ai_vectors
        WHERE namespace = @namespace AND id = @id;
        """;

    private const string _deleteVectorSql = """
        DELETE FROM kern_ai_vectors
        WHERE namespace = @namespace AND id = @id;
        """;

    private const string _searchVectorOnlySql = """
        WITH scored AS (
            SELECT
                v.id,
                v.content,
                v.metadata::text AS metadata_json,
                v.namespace,
                COALESCE(
                    (SELECT SUM(a * b) FROM unnest(v.embedding, @query_embedding) AS t(a, b))
                    / NULLIF(v.embedding_norm * @query_norm, 0.0),
                    0.0
                ) AS vector_score
            FROM kern_ai_vectors v
            WHERE v.namespace = @namespace
              AND v.dimensions = @dimensions
        )
        SELECT id, content, metadata_json, namespace, vector_score AS score, vector_score, 0.0::double precision AS keyword_score
        FROM scored
        WHERE vector_score >= @min_score
        ORDER BY vector_score DESC, id ASC
        LIMIT @limit;
        """;

    private const string _searchHybridSql = """
        WITH query_ts AS (
            SELECT plainto_tsquery('english', @keyword_query) AS q
        ),
        scored AS (
            SELECT
                v.id,
                v.content,
                v.metadata::text AS metadata_json,
                v.namespace,
                COALESCE(
                    (SELECT SUM(a * b) FROM unnest(v.embedding, @query_embedding) AS t(a, b))
                    / NULLIF(v.embedding_norm * @query_norm, 0.0),
                    0.0
                ) AS vector_score,
                CASE
                    WHEN numnode(qt.q) > 0 THEN COALESCE(ts_rank(v.search_vector, qt.q), 0.0)::double precision
                    ELSE 0.0::double precision
                END AS keyword_score,
                numnode(qt.q) AS query_terms
            FROM kern_ai_vectors v
            CROSS JOIN query_ts qt
            WHERE v.namespace = @namespace
              AND v.dimensions = @dimensions
        ),
        ranked AS (
            SELECT
                id,
                content,
                metadata_json,
                namespace,
                vector_score,
                keyword_score,
                CASE
                    WHEN query_terms > 0 AND (@vector_weight + @keyword_weight) > 0
                        THEN ((@vector_weight * vector_score) + (@keyword_weight * keyword_score)) / (@vector_weight + @keyword_weight)
                    ELSE vector_score
                END AS score
            FROM scored
        )
        SELECT id, content, metadata_json, namespace, score, vector_score, keyword_score
        FROM ranked
        WHERE score >= @min_score
        ORDER BY score DESC, id ASC
        LIMIT @limit;
        """;

    private readonly NpgsqlDataSource _dataSource;
    private readonly TimeProvider _timeProvider;
    private readonly bool _useClientClock;
    private int _disposed;
    private volatile bool _schemaEnsured;

    public PostgresVectorStore(string connectionString, TimeProvider timeProvider, bool useClientClock = false)
    {
        ArgumentNullException.ThrowIfNull(timeProvider);
        KernPostgresValidator.Validate(new KernPostgresOptions { ConnectionString = connectionString });

        _dataSource = NpgsqlDataSource.Create(connectionString);
        _timeProvider = timeProvider;
        _useClientClock = useClientClock;
    }

    public async Task EnsureSchemaAsync(CancellationToken cancellationToken = default)
    {
        ThrowIfDisposed();
        await EnsureInitializedAsync(cancellationToken);
    }

    public async Task UpsertAsync(VectorDocument document, CancellationToken cancellationToken = default)
    {
        ThrowIfDisposed();
        VectorStoreValidation.ValidateDocument(document);
        await EnsureInitializedAsync(cancellationToken);

        await using NpgsqlConnection connection = await _dataSource.OpenConnectionAsync(cancellationToken);
        await ExecuteUpsertAsync(connection, transaction: null, document, cancellationToken);
    }

    public async Task UpsertBatchAsync(IEnumerable<VectorDocument> documents, CancellationToken cancellationToken = default)
    {
        ThrowIfDisposed();
        ArgumentNullException.ThrowIfNull(documents);

        List<VectorDocument> validated = [];
        foreach (VectorDocument document in documents)
        {
            VectorStoreValidation.ValidateDocument(document);
            validated.Add(document);
        }

        if (validated.Count == 0)
        {
            return;
        }

        await EnsureInitializedAsync(cancellationToken);

        await using NpgsqlConnection connection = await _dataSource.OpenConnectionAsync(cancellationToken);
        await using NpgsqlTransaction transaction = await connection.BeginTransactionAsync(cancellationToken);

        foreach (VectorDocument document in validated)
        {
            await ExecuteUpsertAsync(connection, transaction, document, cancellationToken);
        }

        await transaction.CommitAsync(cancellationToken);
    }

    public async Task<VectorDocument?> GetAsync(
        string id,
        string? vectorNamespace = null,
        CancellationToken cancellationToken = default)
    {
        ThrowIfDisposed();
        string normalizedId = VectorStoreValidation.ValidateId(id);
        string normalizedNamespace = VectorStoreValidation.NormalizeNamespace(vectorNamespace);
        await EnsureInitializedAsync(cancellationToken);

        await using NpgsqlConnection connection = await _dataSource.OpenConnectionAsync(cancellationToken);
        await using NpgsqlCommand command = new(_getVectorSql, connection);
        command.Parameters.Add("namespace", NpgsqlDbType.Text).Value = normalizedNamespace;
        command.Parameters.Add("id", NpgsqlDbType.Text).Value = normalizedId;

        await using NpgsqlDataReader reader = await command.ExecuteReaderAsync(cancellationToken);
        if (!await reader.ReadAsync(cancellationToken))
        {
            return null;
        }

        double[] rawEmbedding = await reader.GetFieldValueAsync<double[]>(2, cancellationToken);
        float[] embedding = ToFloatArray(rawEmbedding);
        Dictionary<string, string> metadata = DeserializeMetadata(reader.GetString(3));

        return new VectorDocument(
            reader.GetString(0),
            reader.GetString(1),
            embedding,
            metadata,
            reader.GetString(4));
    }

    public async Task<bool> DeleteAsync(
        string id,
        string? vectorNamespace = null,
        CancellationToken cancellationToken = default)
    {
        ThrowIfDisposed();
        string normalizedId = VectorStoreValidation.ValidateId(id);
        string normalizedNamespace = VectorStoreValidation.NormalizeNamespace(vectorNamespace);
        await EnsureInitializedAsync(cancellationToken);

        await using NpgsqlConnection connection = await _dataSource.OpenConnectionAsync(cancellationToken);
        await using NpgsqlCommand command = new(_deleteVectorSql, connection);
        command.Parameters.Add("namespace", NpgsqlDbType.Text).Value = normalizedNamespace;
        command.Parameters.Add("id", NpgsqlDbType.Text).Value = normalizedId;

        int affected = await command.ExecuteNonQueryAsync(cancellationToken);
        return affected > 0;
    }

    public async Task<IReadOnlyList<VectorSearchResult>> SearchAsync(
        ReadOnlyMemory<float> queryEmbedding,
        VectorSearchOptions? options = null,
        CancellationToken cancellationToken = default)
    {
        ThrowIfDisposed();
        VectorStoreValidation.ValidateEmbedding(queryEmbedding.Span, nameof(queryEmbedding));
        VectorSearchOptions effective = VectorStoreValidation.ValidateSearchOptions(options);
        await EnsureInitializedAsync(cancellationToken);

        string normalizedNamespace = VectorStoreValidation.NormalizeNamespace(effective.Namespace);
        double[] queryArray = ToDoubleArray(queryEmbedding.Span);
        double queryNorm = VectorStoreValidation.ComputeNorm(queryEmbedding.Span);
        bool useHybrid = !string.IsNullOrWhiteSpace(effective.KeywordQuery);

        await using NpgsqlConnection connection = await _dataSource.OpenConnectionAsync(cancellationToken);
        await using NpgsqlCommand command = new(useHybrid ? _searchHybridSql : _searchVectorOnlySql, connection);

        command.Parameters.Add("namespace", NpgsqlDbType.Text).Value = normalizedNamespace;
        command.Parameters.Add("dimensions", NpgsqlDbType.Integer).Value = queryArray.Length;
        command.Parameters.Add("query_embedding", NpgsqlDbType.Array | NpgsqlDbType.Double).Value = queryArray;
        command.Parameters.Add("query_norm", NpgsqlDbType.Double).Value = queryNorm;
        command.Parameters.Add("min_score", NpgsqlDbType.Double).Value = effective.MinScore;
        command.Parameters.Add("limit", NpgsqlDbType.Integer).Value = effective.Limit;

        if (useHybrid)
        {
            command.Parameters.Add("keyword_query", NpgsqlDbType.Text).Value = effective.KeywordQuery!.Trim();
            command.Parameters.Add("vector_weight", NpgsqlDbType.Double).Value = effective.VectorWeight;
            command.Parameters.Add("keyword_weight", NpgsqlDbType.Double).Value = effective.KeywordWeight;
        }

        List<VectorSearchResult> results = [];
        await using NpgsqlDataReader reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            results.Add(new VectorSearchResult(
                reader.GetString(0),
                reader.GetString(1),
                reader.GetDouble(4),
                reader.GetDouble(5),
                reader.GetDouble(6),
                DeserializeMetadata(reader.GetString(2)),
                reader.GetString(3)));
        }

        return results;
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        _dataSource.Dispose();
    }

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        await _dataSource.DisposeAsync();
    }

    private async Task ExecuteUpsertAsync(
        NpgsqlConnection connection,
        NpgsqlTransaction? transaction,
        VectorDocument document,
        CancellationToken cancellationToken)
    {
        string normalizedId = VectorStoreValidation.ValidateId(document.Id);
        string normalizedNamespace = VectorStoreValidation.NormalizeNamespace(document.Namespace);
        double[] embedding = ToDoubleArray(document.Embedding.Span);
        double norm = VectorStoreValidation.ComputeNorm(document.Embedding.Span);
        string metadataJson = JsonSerializer.Serialize(VectorStoreValidation.CloneMetadata(document.Metadata));

        await using NpgsqlCommand command = new(
            _useClientClock ? _upsertClientClockSql : _upsertDbClockSql,
            connection,
            transaction);

        command.Parameters.Add("namespace", NpgsqlDbType.Text).Value = normalizedNamespace;
        command.Parameters.Add("id", NpgsqlDbType.Text).Value = normalizedId;
        command.Parameters.Add("content", NpgsqlDbType.Text).Value = document.Content;
        command.Parameters.Add("embedding", NpgsqlDbType.Array | NpgsqlDbType.Double).Value = embedding;
        command.Parameters.Add("embedding_norm", NpgsqlDbType.Double).Value = norm;
        command.Parameters.Add("dimensions", NpgsqlDbType.Integer).Value = embedding.Length;
        command.Parameters.Add("metadata", NpgsqlDbType.Jsonb).Value = metadataJson;

        if (_useClientClock)
        {
            command.Parameters.Add("now", NpgsqlDbType.TimestampTz).Value = _timeProvider.GetUtcNow().ToUniversalTime();
        }

        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    private async Task EnsureInitializedAsync(CancellationToken cancellationToken)
    {
        if (_schemaEnsured)
        {
            return;
        }

        await using NpgsqlConnection connection = await _dataSource.OpenConnectionAsync(cancellationToken);
        if (await SchemaExistsAsync(connection, transaction: null, cancellationToken))
        {
            _schemaEnsured = true;
            return;
        }

        await using NpgsqlTransaction transaction = await connection.BeginTransactionAsync(cancellationToken);
        await ExecuteDdlAsync(_advisoryLockSql, connection, transaction, cancellationToken);

        if (await SchemaExistsAsync(connection, transaction, cancellationToken))
        {
            await transaction.CommitAsync(cancellationToken);
            _schemaEnsured = true;
            return;
        }

        await ExecuteDdlAsync(_createVectorsTableSql, connection, transaction, cancellationToken);
        await ExecuteDdlAsync(_createSearchIndexSql, connection, transaction, cancellationToken);
        await ExecuteDdlAsync(_createNamespaceDimensionsIndexSql, connection, transaction, cancellationToken);

        await transaction.CommitAsync(cancellationToken);
        _schemaEnsured = true;
    }

    private static async Task<bool> SchemaExistsAsync(
        NpgsqlConnection connection,
        NpgsqlTransaction? transaction,
        CancellationToken cancellationToken)
    {
        await using NpgsqlCommand command = new(_schemaExistsSql, connection, transaction);
        return await command.ExecuteScalarAsync(cancellationToken) is true;
    }

    private static async Task ExecuteDdlAsync(
        string sql,
        NpgsqlConnection connection,
        NpgsqlTransaction transaction,
        CancellationToken cancellationToken)
    {
        await using NpgsqlCommand command = new(sql, connection, transaction);
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    private static double[] ToDoubleArray(ReadOnlySpan<float> source)
    {
        double[] result = new double[source.Length];
        for (int i = 0; i < source.Length; i++)
        {
            result[i] = source[i];
        }

        return result;
    }

    private static float[] ToFloatArray(double[] source)
    {
        float[] result = new float[source.Length];
        for (int i = 0; i < source.Length; i++)
        {
            result[i] = (float)source[i];
        }

        return result;
    }

    private static Dictionary<string, string> DeserializeMetadata(string json)
    {
        if (string.IsNullOrWhiteSpace(json))
        {
            return new Dictionary<string, string>(StringComparer.Ordinal);
        }

        Dictionary<string, string>? parsed = JsonSerializer.Deserialize<Dictionary<string, string>>(json);
        return parsed is null
            ? new Dictionary<string, string>(StringComparer.Ordinal)
            : new Dictionary<string, string>(parsed, StringComparer.Ordinal);
    }

    private void ThrowIfDisposed() => ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
}
#pragma warning restore CA2100
