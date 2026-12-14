using System.Linq.Expressions;
using JobsFinder.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata;

namespace JobsFinder.IntegrationTests.Tenancy;

/// <summary>One named group of entity types that are deliberately not tenant-filtered, with the decision behind it.</summary>
/// <param name="Name">The category, shown in failure messages.</param>
/// <param name="Reason">Why these types are not tenant-scoped (the rule or decision it comes from).</param>
/// <param name="Types">Exact CLR entity types. Each must exist in the model, so the list cannot go stale.</param>
/// <param name="NamesOnly">
/// Entity names allowed before a CLR type exists (BR2's <c>JobSource</c> is code today, not an entity). These are not
/// checked for staleness.
/// </param>
internal sealed record SharedEntityCategory(string Name, string Reason, IReadOnlyList<Type> Types, IReadOnlyList<string> NamesOnly);

/// <summary>
/// F1.2-AC4: checks an EF model so that every entity type is either filtered by tenant or deliberately shared. It walks
/// the EF model itself (not the <c>ITenantOwned</c> marker), so an entity that never got the marker is still caught.
/// </summary>
internal static class TenantFilterCoverage
{
    private const string TenantIdProperty = "TenantId";

    /// <summary>The context member every tenant filter reads (<c>AppDbContext.CurrentTenantId</c>, private there).</summary>
    private const string CurrentTenantIdMember = "CurrentTenantId";

    public static IReadOnlyList<string> FindViolations(IModel model, IReadOnlyList<SharedEntityCategory> allowlist)
    {
        ArgumentNullException.ThrowIfNull(model);
        ArgumentNullException.ThrowIfNull(allowlist);

        var violations = new List<string>();
        var entityTypes = model.GetEntityTypes().ToList();

        foreach (var entityType in entityTypes.OrderBy(e => e.Name, StringComparer.Ordinal))
        {
            if (entityType.IsOwned())
            {
                // EF cannot filter an owned type; it is only reachable through its owner, so the owner must be covered.
                var root = OwnerRoot(entityType);
                if (Category(root, allowlist) is null && TenantFilterProblem(root) is not null)
                {
                    violations.Add(
                        $"{entityType.DisplayName()} is owned by {root.DisplayName()}, which is neither tenant-filtered nor shared.");
                }

                continue;
            }

            if (entityType.BaseType is not null)
            {
                // Filters live on the root of a hierarchy, which is checked in its own right: a child of a filtered root
                // inherits the filter, and an unfiltered root that is not shared is already reported. A child of a
                // shared root inherits "no filter", so it is only allowed when it is itself listed by exact type.
                var root = entityType.GetRootType();
                if (Category(root, allowlist) is { } rootCategory && !IsListedExactly(entityType, allowlist))
                {
                    violations.Add(
                        $"{entityType.DisplayName()} derives from {root.DisplayName()}, which is shared ({rootCategory.Name}), so it "
                        + $"inherits no tenant filter. Make it a separate ITenantOwned entity, or, if it really is shared, list "
                        + $"{entityType.DisplayName()} itself in an allowlist category with a reason.");
                }

                continue;
            }

            if (Category(entityType, allowlist) is { } category)
            {
                if (HasAnyTenantFilter(entityType))
                {
                    violations.Add(
                        $"{entityType.DisplayName()} is shared ({category.Name}) but has a tenant filter, which would hide shared data from tenants (F1.2-BR2).");
                }

                continue;
            }

            if (TenantFilterProblem(entityType) is { } problem)
            {
                violations.Add(
                    $"{entityType.DisplayName()} is not tenant-filtered: {problem}. Implement ITenantOwned (AppDbContext then adds the "
                    + $"'{AppDbContext.TenantFilter}' filter), or, if it really is shared, add it to an allowlist category with a reason.");
            }
        }

        // Stale entries: an allowlisted type that is no longer mapped must be removed, so the list stays exact.
        var mapped = entityTypes.Where(e => !e.HasSharedClrType).Select(e => e.ClrType).ToHashSet();
        foreach (var category in allowlist)
        {
            foreach (var type in category.Types.Where(t => !mapped.Contains(t)))
            {
                violations.Add($"Allowlist category {category.Name} lists {type.Name}, which is not an entity type in the model.");
            }
        }

        return violations;
    }

    /// <summary>
    /// Null when the entity has the named tenant filter and it really compares the entity's <c>TenantId</c> with the
    /// current context's tenant; otherwise what is wrong.
    /// </summary>
    public static string? TenantFilterProblem(IReadOnlyEntityType entityType)
    {
        ArgumentNullException.ThrowIfNull(entityType);

        var filter = entityType.GetDeclaredQueryFilters().FirstOrDefault(f => f.Key == AppDbContext.TenantFilter);
        if (filter is null)
        {
            return $"it has no query filter named '{AppDbContext.TenantFilter}'";
        }

        var property = entityType.FindProperty(TenantIdProperty);
        if (property is null || property.ClrType != typeof(Guid) || property.IsNullable)
        {
            return $"it has no required Guid {TenantIdProperty} property";
        }

        return ComparesTenantIdWithContext(filter.Expression)
            ? null
            : $"its '{AppDbContext.TenantFilter}' filter does not compare {TenantIdProperty} with the current context's tenant";
    }

    private static SharedEntityCategory? Category(IReadOnlyEntityType entityType, IReadOnlyList<SharedEntityCategory> allowlist) =>
        allowlist.FirstOrDefault(c =>
            (!entityType.HasSharedClrType && c.Types.Contains(entityType.ClrType))
            || c.NamesOnly.Contains(entityType.ClrType.Name, StringComparer.Ordinal)
            || c.NamesOnly.Contains(entityType.ShortName(), StringComparer.Ordinal));

    private static bool IsListedExactly(IReadOnlyEntityType entityType, IReadOnlyList<SharedEntityCategory> allowlist) =>
        !entityType.HasSharedClrType && allowlist.Any(c => c.Types.Contains(entityType.ClrType));

    private static IReadOnlyEntityType OwnerRoot(IReadOnlyEntityType entityType)
    {
        var current = entityType;
        while (current.IsOwned())
        {
            current = current.FindOwnership()!.PrincipalEntityType;
        }

        return current.GetRootType();
    }

    private static bool HasAnyTenantFilter(IReadOnlyEntityType entityType) =>
        entityType.GetDeclaredQueryFilters().Any(f =>
            f.Key == AppDbContext.TenantFilter || (f.Expression is { } e && MentionsTenantId(e)));

    private static bool MentionsTenantId(Expression expression)
    {
        var finder = new TenantIdFinder();
        finder.Visit(expression);
        return finder.Found;
    }

    /// <summary>
    /// The filter body must be <c>e.TenantId == &lt;DbContext&gt;.CurrentTenantId</c> (either order, conversions
    /// allowed): the entity's own tenant compared with the context's current tenant, read per query. Never a constant or
    /// any other context member (a fixed "default tenant" property would pass a looser check).
    /// </summary>
    private static bool ComparesTenantIdWithContext(LambdaExpression? lambda)
    {
        if (lambda is not { Parameters.Count: 1 } || StripConvert(lambda.Body) is not BinaryExpression { NodeType: ExpressionType.Equal } equal)
        {
            return false;
        }

        var entity = lambda.Parameters[0];
        var left = StripConvert(equal.Left);
        var right = StripConvert(equal.Right);
        return (IsEntityTenantId(left, entity) && IsContextValue(right))
            || (IsEntityTenantId(right, entity) && IsContextValue(left));
    }

    private static bool IsEntityTenantId(Expression expression, ParameterExpression entity) =>
        expression is MemberExpression { Member.Name: TenantIdProperty } member && member.Expression == entity;

    private static bool IsContextValue(Expression expression) =>
        expression is MemberExpression { Member.Name: CurrentTenantIdMember, Expression: { } owner }
        && StripConvert(owner) is ConstantExpression { Value: DbContext };

    private static Expression StripConvert(Expression expression)
    {
        while (expression is UnaryExpression { NodeType: ExpressionType.Convert or ExpressionType.ConvertChecked } unary)
        {
            expression = unary.Operand;
        }

        return expression;
    }

    private sealed class TenantIdFinder : ExpressionVisitor
    {
        public bool Found { get; private set; }

        protected override Expression VisitMember(MemberExpression node)
        {
            Found |= node.Member.Name == TenantIdProperty;
            return base.VisitMember(node);
        }
    }
}
