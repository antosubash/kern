using System.Linq.Expressions;
using System.Reflection;
using Kern.Core.Pagination;
using Kern.Core.Search;
using Microsoft.EntityFrameworkCore;
using NpgsqlTypes;

namespace Kern.Data.Search;

/// <summary>
/// Options controlling PostgreSQL full-text search ranking (<c>ts_rank</c> vs <c>ts_rank_cd</c>).
/// </summary>
public sealed record SearchRankingOptions
{
    /// <summary>
    /// When <see langword="true"/>, uses <c>ts_rank_cd</c> (cover density ranking) instead of <c>ts_rank</c>.
    /// </summary>
    public bool UseCoverDensity { get; init; }

    /// <summary>
    /// Optional PostgreSQL rank normalization flags passed directly to <c>ts_rank</c> / <c>ts_rank_cd</c>.
    /// </summary>
    public NpgsqlTsRankingNormalization Normalization { get; init; } = NpgsqlTsRankingNormalization.Default;
}

/// <summary>
/// PostgreSQL full-text search query extensions directly over EF Core <see cref="IQueryable{T}"/>
/// using Npgsql's built-in <c>websearch_to_tsquery</c>, <c>@@</c>, <c>ts_rank</c>/<c>ts_rank_cd</c>,
/// and <c>ts_headline</c> APIs (Rules 5, 8, 13 &amp; 14).
/// </summary>
public static class KernQueryableSearchExtensions
{
    private static readonly MethodInfo _webSearchToTsQueryMethod = typeof(NpgsqlFullTextSearchDbFunctionsExtensions)
        .GetMethod(
            nameof(NpgsqlFullTextSearchDbFunctionsExtensions.WebSearchToTsQuery),
            [typeof(DbFunctions), typeof(string), typeof(string)])!;

    private static readonly MethodInfo _matchesMethod = typeof(NpgsqlFullTextSearchLinqExtensions)
        .GetMethod(
            nameof(NpgsqlFullTextSearchLinqExtensions.Matches),
            [typeof(NpgsqlTsVector), typeof(NpgsqlTsQuery)])!;

    private static readonly MethodInfo _rankMethod = typeof(NpgsqlFullTextSearchLinqExtensions)
        .GetMethod(
            nameof(NpgsqlFullTextSearchLinqExtensions.Rank),
            [typeof(NpgsqlTsVector), typeof(NpgsqlTsQuery), typeof(NpgsqlTsRankingNormalization)])!;

    private static readonly MethodInfo _rankCdMethod = typeof(NpgsqlFullTextSearchLinqExtensions)
        .GetMethod(
            nameof(NpgsqlFullTextSearchLinqExtensions.RankCoverDensity),
            [typeof(NpgsqlTsVector), typeof(NpgsqlTsQuery), typeof(NpgsqlTsRankingNormalization)])!;

    private static readonly MethodInfo _getResultHeadlineMethod = typeof(NpgsqlFullTextSearchLinqExtensions)
        .GetMethod(
            nameof(NpgsqlFullTextSearchLinqExtensions.GetResultHeadline),
            [typeof(NpgsqlTsQuery), typeof(string), typeof(string), typeof(string)])!;

    private static readonly MethodInfo _stringReplaceMethod = typeof(string)
        .GetMethod(
            nameof(string.Replace),
            [typeof(string), typeof(string)])!;

    private static readonly PropertyInfo _efFunctionsProperty = typeof(EF)
        .GetProperty(nameof(EF.Functions))!;

    /// <summary>
    /// Filters an <see cref="IQueryable{TEntity}"/> to rows whose <c>tsvector</c> column matches
    /// <c>websearch_to_tsquery(config, query)</c>. Validates the configuration identifier before building SQL.
    /// </summary>
    public static IQueryable<TEntity> WhereFullTextMatches<TEntity>(
        this IQueryable<TEntity> query,
        Expression<Func<TEntity, NpgsqlTsVector>> vectorSelector,
        SearchQuery searchQuery)
    {
        ArgumentNullException.ThrowIfNull(query);
        ArgumentNullException.ThrowIfNull(vectorSelector);
        ArgumentNullException.ThrowIfNull(searchQuery);
        ValidateSearchQuery(searchQuery);

        ParameterExpression parameter = Expression.Parameter(typeof(TEntity), "entity");
        Expression vectorExpr = ParameterReplacer.Replace(vectorSelector.Parameters[0], parameter, vectorSelector.Body);
        Expression tsQueryExpr = BuildWebSearchExpression(searchQuery);
        Expression matchesExpr = Expression.Call(_matchesMethod, vectorExpr, tsQueryExpr);

        return query.Where(Expression.Lambda<Func<TEntity, bool>>(matchesExpr, parameter));
    }

    /// <summary>
    /// Executes a GIN-indexable PostgreSQL full-text search ordered by relevance rank (with deterministic
    /// tie-breaking), computes safe <see cref="SearchHeadlineSegment"/> highlights only for the current page,
    /// and returns a <see cref="Paginated{T}"/> envelope of <see cref="SearchHit{TResult}"/>.
    /// </summary>
    public static async Task<Paginated<SearchHit<TResult>>> PaginateSearchAsync<TEntity, TResult, TKey>(
        this IQueryable<TEntity> query,
        Expression<Func<TEntity, NpgsqlTsVector>> vectorSelector,
        Expression<Func<TEntity, string>> headlineSourceSelector,
        Expression<Func<TEntity, TResult>> resultSelector,
        Expression<Func<TEntity, TKey>> tieBreakerSelector,
        SearchQuery searchQuery,
        PageQuery pageQuery,
        SearchRankingOptions? rankingOptions = null,
        SearchHeadlineOptions? headlineOptions = null,
        CancellationToken cancellationToken = default)
        where TKey : IComparable<TKey>
    {
        ArgumentNullException.ThrowIfNull(query);
        ArgumentNullException.ThrowIfNull(vectorSelector);
        ArgumentNullException.ThrowIfNull(headlineSourceSelector);
        ArgumentNullException.ThrowIfNull(resultSelector);
        ArgumentNullException.ThrowIfNull(tieBreakerSelector);
        ArgumentNullException.ThrowIfNull(searchQuery);
        ArgumentNullException.ThrowIfNull(pageQuery);
        ValidateSearchQuery(searchQuery);

        SearchRankingOptions effectiveRanking = rankingOptions ?? new SearchRankingOptions();
        SearchHeadlineOptions effectiveHeadline = headlineOptions ?? new SearchHeadlineOptions();
        effectiveHeadline.Validate();

        string headlineOptsString = SearchHeadline.BuildOptionsString(effectiveHeadline);

        IQueryable<TEntity> matched = query.WhereFullTextMatches(vectorSelector, searchQuery);

        Expression<Func<TEntity, float>> rankLambda = BuildRankLambda(vectorSelector, searchQuery, effectiveRanking);

        IOrderedQueryable<TEntity> ordered = pageQuery.Direction == SortDirection.Ascending
            ? matched.OrderBy(rankLambda).ThenBy(tieBreakerSelector)
            : matched.OrderByDescending(rankLambda).ThenBy(tieBreakerSelector);

        Expression<Func<TEntity, RawSearchRow<TResult>>> projection = BuildRawRowProjection(
            vectorSelector,
            headlineSourceSelector,
            resultSelector,
            searchQuery,
            effectiveRanking,
            headlineOptsString);

        long total = await matched.LongCountAsync(cancellationToken);
        long offset = (long)(pageQuery.Page - 1) * pageQuery.PerPage;
        if (total == 0 || offset >= total || offset > int.MaxValue)
        {
            return Paginated.Create<SearchHit<TResult>>([], pageQuery.Page, pageQuery.PerPage, total);
        }

        List<RawSearchRow<TResult>> rawItems = await ordered
            .Select(projection)
            .Skip((int)offset)
            .Take(pageQuery.PerPage)
            .ToListAsync(cancellationToken);

        SearchHit<TResult>[] hits = new SearchHit<TResult>[rawItems.Count];
        for (int index = 0; index < rawItems.Count; index++)
        {
            RawSearchRow<TResult> row = rawItems[index];
            hits[index] = SearchHit.Create(
                row.Item,
                row.Rank,
                SearchHeadline.Parse(row.RawHeadline));
        }

        return Paginated.Create(hits, pageQuery.Page, pageQuery.PerPage, total);
    }

    private static void ValidateSearchQuery(SearchQuery searchQuery)
    {
        if (!SearchDefaults.IsValidConfigIdentifier(searchQuery.Config))
        {
            throw new ArgumentException(
                $"Text search configuration '{searchQuery.Config}' is not a valid lowercase PostgreSQL identifier.",
                nameof(searchQuery));
        }

        if (string.IsNullOrWhiteSpace(searchQuery.Query))
        {
            throw new ArgumentException("Search query text must not be blank.", nameof(searchQuery));
        }
    }

    private static MethodCallExpression BuildWebSearchExpression(SearchQuery searchQuery)
    {
        // Wrap runtime values in holder objects so EF Core emits SQL parameters rather than inline literals.
        MemberExpression configParam = CreateParameterExpression(searchQuery.Config);
        MemberExpression queryParam = CreateParameterExpression(searchQuery.Query);
        MemberExpression functionsExpr = Expression.Property(null, _efFunctionsProperty);

        return Expression.Call(_webSearchToTsQueryMethod, functionsExpr, configParam, queryParam);
    }

    private static Expression<Func<TEntity, float>> BuildRankLambda<TEntity>(
        Expression<Func<TEntity, NpgsqlTsVector>> vectorSelector,
        SearchQuery searchQuery,
        SearchRankingOptions rankingOptions)
    {
        ParameterExpression parameter = Expression.Parameter(typeof(TEntity), "entity");
        Expression vectorExpr = ParameterReplacer.Replace(vectorSelector.Parameters[0], parameter, vectorSelector.Body);
        Expression tsQueryExpr = BuildWebSearchExpression(searchQuery);
        MethodInfo method = rankingOptions.UseCoverDensity ? _rankCdMethod : _rankMethod;
        Expression normExpr = Expression.Constant(rankingOptions.Normalization, typeof(NpgsqlTsRankingNormalization));

        Expression call = Expression.Call(method, vectorExpr, tsQueryExpr, normExpr);
        return Expression.Lambda<Func<TEntity, float>>(call, parameter);
    }

    private static Expression<Func<TEntity, RawSearchRow<TResult>>> BuildRawRowProjection<TEntity, TResult>(
        Expression<Func<TEntity, NpgsqlTsVector>> vectorSelector,
        Expression<Func<TEntity, string>> headlineSourceSelector,
        Expression<Func<TEntity, TResult>> resultSelector,
        SearchQuery searchQuery,
        SearchRankingOptions rankingOptions,
        string headlineOptionsString)
    {
        ParameterExpression parameter = Expression.Parameter(typeof(TEntity), "entity");
        Expression vectorExpr = ParameterReplacer.Replace(vectorSelector.Parameters[0], parameter, vectorSelector.Body);
        Expression sourceExpr = ParameterReplacer.Replace(headlineSourceSelector.Parameters[0], parameter, headlineSourceSelector.Body);
        Expression itemExpr = ParameterReplacer.Replace(resultSelector.Parameters[0], parameter, resultSelector.Body);

        Expression tsQueryExpr = BuildWebSearchExpression(searchQuery);
        MethodInfo rankMethod = rankingOptions.UseCoverDensity ? _rankCdMethod : _rankMethod;
        Expression rankExpr = Expression.Call(
            rankMethod,
            vectorExpr,
            tsQueryExpr,
            Expression.Constant(rankingOptions.Normalization, typeof(NpgsqlTsRankingNormalization)));

        // Neutralize any literal occurrences of our delimiters in stored document text before ts_headline
        // runs so untrusted content cannot forge match boundaries (defense in depth alongside text escaping).
        MemberExpression startDelimParam = CreateParameterExpression(SearchHeadline.DefaultStartDelimiter);
        MemberExpression stopDelimParam = CreateParameterExpression(SearchHeadline.DefaultStopDelimiter);
        MemberExpression emptyParam = CreateParameterExpression(string.Empty);

        Expression strippedStart = Expression.Call(sourceExpr, _stringReplaceMethod, startDelimParam, emptyParam);
        Expression sanitizedSource = Expression.Call(strippedStart, _stringReplaceMethod, stopDelimParam, emptyParam);

        MemberExpression configParam = CreateParameterExpression(searchQuery.Config);
        MemberExpression optionsParam = CreateParameterExpression(headlineOptionsString);

        // Npgsql GetResultHeadline(tsQuery, config, document, options)
        Expression headlineExpr = Expression.Call(
            _getResultHeadlineMethod,
            tsQueryExpr,
            configParam,
            sanitizedSource,
            optionsParam);

        ConstructorInfo ctor = typeof(RawSearchRow<TResult>).GetConstructor([typeof(TResult), typeof(float), typeof(string)])!;
        NewExpression newRow = Expression.New(ctor, itemExpr, rankExpr, headlineExpr);

        return Expression.Lambda<Func<TEntity, RawSearchRow<TResult>>>(newRow, parameter);
    }

    private static MemberExpression CreateParameterExpression<TValue>(TValue value)
    {
        ParameterBox<TValue> box = new(value);
        return Expression.Property(Expression.Constant(box), nameof(ParameterBox<TValue>.Value));
    }

    private sealed class RawSearchRow<TResult>(TResult item, float rank, string rawHeadline)
    {
        public TResult Item { get; } = item;

        public float Rank { get; } = rank;

        public string RawHeadline { get; } = rawHeadline;
    }

    private sealed class ParameterBox<TValue>(TValue value)
    {
        public TValue Value { get; } = value;
    }

    private sealed class ParameterReplacer(ParameterExpression source, ParameterExpression target) : ExpressionVisitor
    {
        public static Expression Replace(ParameterExpression source, ParameterExpression target, Expression body) =>
            new ParameterReplacer(source, target).Visit(body);

        protected override Expression VisitParameter(ParameterExpression node) =>
            node == source ? target : base.VisitParameter(node);
    }
}
