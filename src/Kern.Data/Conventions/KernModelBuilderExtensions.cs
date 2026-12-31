using System.Linq.Expressions;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata;

namespace Kern.Data.Conventions;

/// <summary>
/// ModelBuilder extensions that apply Kern's soft-delete query filters (<see cref="ISoftDeletable"/>)
/// and PostgreSQL <c>xmin</c> optimistic concurrency tokens (<see cref="IConcurrencyEntity"/>).
/// </summary>
public static class KernModelBuilderExtensions
{
    public static ModelBuilder ApplyKernConventions(this ModelBuilder modelBuilder)
    {
        ArgumentNullException.ThrowIfNull(modelBuilder);

        foreach (IMutableEntityType entityType in modelBuilder.Model.GetEntityTypes())
        {
            Type clrType = entityType.ClrType;

            if (typeof(ISoftDeletable).IsAssignableFrom(clrType))
            {
                ParameterExpression parameter = Expression.Parameter(clrType, "e");
                MemberExpression deletedAt = Expression.Property(parameter, nameof(ISoftDeletable.DeletedAt));
                BinaryExpression filterBody = Expression.Equal(deletedAt, Expression.Constant(null, typeof(DateTimeOffset?)));
                LambdaExpression lambda = Expression.Lambda(filterBody, parameter);
                modelBuilder.Entity(clrType).HasQueryFilter(lambda);
            }

            if (typeof(IConcurrencyEntity).IsAssignableFrom(clrType))
            {
                modelBuilder.Entity(clrType)
                    .Property<uint>(nameof(IConcurrencyEntity.RowVersion))
                    .IsRowVersion();
            }
        }

        return modelBuilder;
    }
}
