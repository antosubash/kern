using System.Collections.Concurrent;
using System.ComponentModel.DataAnnotations;
using System.Diagnostics.CodeAnalysis;
using System.Reflection;
using Microsoft.Extensions.Validation;

namespace Kern.Core;

/// <summary>
/// <see cref="IValidatableInfoResolver"/> that makes <see cref="Sometimes{T}"/> properties participate
/// cleanly in ASP.NET Core <c>AddValidation()</c>: absent properties skip all validation attributes
/// and nested validation, while present properties unwrap <see cref="Sometimes{T}.Value"/> before
/// running attributes and nested object/collection validation.
/// </summary>
public sealed class SometimesValidatableInfoResolver : IValidatableInfoResolver
{
    private readonly IReadOnlyList<IValidatableInfoResolver> _innerResolvers;
    private readonly ConcurrentDictionary<Type, ResolvedTypeEntry> _cache = new();

    private SometimesValidatableInfoResolver(IReadOnlyList<IValidatableInfoResolver> innerResolvers)
    {
        _innerResolvers = innerResolvers;
    }

    /// <summary>
    /// Wraps all currently registered <see cref="ValidationOptions.Resolvers"/> so this resolver
    /// intercepts <see cref="Sometimes{T}"/> types and types containing <see cref="Sometimes{T}"/>
    /// properties without losing source-generated metadata from any assembly.
    /// </summary>
    public static void Install(ValidationOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);

        if (options.Resolvers.Count == 1 && options.Resolvers[0] is SometimesValidatableInfoResolver)
        {
            return;
        }

        IValidatableInfoResolver[] snapshot = [.. options.Resolvers];
        options.Resolvers.Clear();
        options.Resolvers.Add(new SometimesValidatableInfoResolver(snapshot));
    }

    public bool TryGetValidatableTypeInfo(
        Type type,
        [NotNullWhen(true)] out IValidatableTypeInfo? validatableTypeInfo)
    {
        ArgumentNullException.ThrowIfNull(type);

        ResolvedTypeEntry entry = _cache.GetOrAdd(type, ResolveTypeEntry);
        validatableTypeInfo = entry.TypeInfo;
        return entry.Found;
    }

    public bool TryGetValidatableParameterInfo(
        ParameterInfo parameterInfo,
        [NotNullWhen(true)] out IValidatableParameterInfo? validatableParameterInfo)
    {
        ArgumentNullException.ThrowIfNull(parameterInfo);

        for (int i = 0; i < _innerResolvers.Count; i++)
        {
            if (_innerResolvers[i].TryGetValidatableParameterInfo(parameterInfo, out validatableParameterInfo))
            {
                return true;
            }
        }

        validatableParameterInfo = null;
        return false;
    }

    private ResolvedTypeEntry ResolveTypeEntry(Type type)
    {
        bool foundInner = TryGetInnerTypeInfo(type, out IValidatableTypeInfo? innerTypeInfo);

        if (SometimesJsonConverterFactory.IsSometimesType(type))
        {
            Type valueType = type.GetGenericArguments()[0];
            return new ResolvedTypeEntry(true, new SometimesValueTypeInfo(valueType));
        }

        if (!foundInner || innerTypeInfo is null)
        {
            return ResolvedTypeEntry.NotFound;
        }

        PropertyInfo[] properties = type.GetProperties(BindingFlags.Public | BindingFlags.Instance);
        bool hasSometimesProperty = false;
        for (int i = 0; i < properties.Length; i++)
        {
            if (properties[i].CanRead &&
                properties[i].GetIndexParameters().Length == 0 &&
                SometimesJsonConverterFactory.IsSometimesType(properties[i].PropertyType))
            {
                hasSometimesProperty = true;
                break;
            }
        }

        if (!hasSometimesProperty)
        {
            return new ResolvedTypeEntry(true, innerTypeInfo);
        }

        List<SometimesPropertyPlan> sometimesProperties = [];
        List<string> otherPropertyNames = [];
        Dictionary<string, SometimesValidatablePropertyInfo> sometimesByName = new(StringComparer.Ordinal);

        for (int i = 0; i < properties.Length; i++)
        {
            PropertyInfo property = properties[i];
            if (!property.CanRead || property.GetIndexParameters().Length > 0)
            {
                continue;
            }

            if (SometimesJsonConverterFactory.IsSometimesType(property.PropertyType))
            {
                if (property.IsDefined(typeof(SkipValidationAttribute), inherit: true))
                {
                    continue;
                }

                SometimesPropertyPlan plan = CreatePropertyPlan(type, property);
                sometimesProperties.Add(plan);
                sometimesByName[property.Name] = new SometimesValidatablePropertyInfo(plan);
            }
            else if (!property.IsDefined(typeof(SkipValidationAttribute), inherit: true))
            {
                otherPropertyNames.Add(property.Name);
            }
        }

        ValidationAttribute[] typeAttributes = [.. type.GetCustomAttributes<ValidationAttribute>(inherit: true)];
        DisplayAttribute? displayAttribute = type.GetCustomAttribute<DisplayAttribute>(inherit: true);
        string typeDisplayName = displayAttribute?.GetName() ?? type.Name;

        return new ResolvedTypeEntry(
            true,
            new SometimesContainingTypeInfo(
                typeDisplayName,
                innerTypeInfo,
                sometimesProperties,
                sometimesByName,
                otherPropertyNames,
                typeAttributes));
    }

    private bool TryGetInnerTypeInfo(Type type, out IValidatableTypeInfo? validatableTypeInfo)
    {
        for (int i = 0; i < _innerResolvers.Count; i++)
        {
            if (_innerResolvers[i].TryGetValidatableTypeInfo(type, out validatableTypeInfo))
            {
                return true;
            }
        }

        validatableTypeInfo = null;
        return false;
    }

    private static SometimesPropertyPlan CreatePropertyPlan(Type containingType, PropertyInfo property)
    {
        List<ValidationAttribute> attributes = [.. property.GetCustomAttributes<ValidationAttribute>(inherit: true)];
        DisplayAttribute? displayAttribute = property.GetCustomAttribute<DisplayAttribute>(inherit: true);

        foreach (ConstructorInfo constructor in containingType.GetConstructors(BindingFlags.Public | BindingFlags.Instance))
        {
            ParameterInfo? matchingParameter = constructor.GetParameters()
                .FirstOrDefault(p => string.Equals(p.Name, property.Name, StringComparison.OrdinalIgnoreCase));

            if (matchingParameter is null)
            {
                continue;
            }

            attributes.AddRange(matchingParameter.GetCustomAttributes<ValidationAttribute>(inherit: true));
            displayAttribute ??= matchingParameter.GetCustomAttribute<DisplayAttribute>(inherit: true);
            break;
        }

        Type valueType = property.PropertyType.GetGenericArguments()[0];
        string displayName = displayAttribute?.GetName() ?? property.Name;
        return new SometimesPropertyPlan(property, property.Name, displayName, valueType, [.. attributes]);
    }

    private sealed record ResolvedTypeEntry(bool Found, IValidatableTypeInfo? TypeInfo)
    {
        public static readonly ResolvedTypeEntry NotFound = new(false, null);
    }
}
