using System.Linq.Expressions;
using Kern.Core.Search;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using NpgsqlTypes;

namespace Kern.Data.Search;

/// <summary>
/// Model-builder helper configuring a stored generated PostgreSQL <c>tsvector</c> column
/// together with a GIN index using Npgsql's native full-text search APIs (Rules 5, 8 &amp; 13).
/// </summary>
public static class KernFullTextSearchModelBuilderExtensions
{
    /// <summary>
    /// Configures <paramref name="vectorProperty"/> as a stored generated <c>tsvector</c> column over
    /// <paramref name="includedProperties"/> and creates a GIN index on that column.
    /// </summary>
    public static EntityTypeBuilder<TEntity> HasKernSearchVector<TEntity>(
        this EntityTypeBuilder<TEntity> entityBuilder,
        Expression<Func<TEntity, NpgsqlTsVector>> vectorProperty,
        Expression<Func<TEntity, object>> includedProperties,
        string config = SearchDefaults.DefaultConfig,
        string? indexName = null)
        where TEntity : class
    {
        ArgumentNullException.ThrowIfNull(entityBuilder);
        ArgumentNullException.ThrowIfNull(vectorProperty);
        ArgumentNullException.ThrowIfNull(includedProperties);
        ArgumentException.ThrowIfNullOrWhiteSpace(config);

        if (!SearchDefaults.IsValidConfigIdentifier(config))
        {
            throw new ArgumentException(
                $"Text search configuration '{config}' is not a valid lowercase PostgreSQL identifier.",
                nameof(config));
        }

        entityBuilder.HasGeneratedTsVectorColumn(vectorProperty, config, includedProperties);

        Expression<Func<TEntity, object?>> indexExpression = Expression.Lambda<Func<TEntity, object?>>(
            Expression.Convert(vectorProperty.Body, typeof(object)),
            vectorProperty.Parameters);

        IndexBuilder<TEntity> indexBuilder = entityBuilder
            .HasIndex(indexExpression)
            .HasMethod("GIN");

        if (!string.IsNullOrWhiteSpace(indexName))
        {
            indexBuilder.HasDatabaseName(indexName);
        }

        return entityBuilder;
    }
}
