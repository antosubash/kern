using System.Collections;
using System.ComponentModel.DataAnnotations;
using System.Diagnostics.CodeAnalysis;
using System.Reflection;
using Microsoft.Extensions.Validation;

namespace Kern.Core;

internal sealed record SometimesPropertyPlan(
    PropertyInfo Property,
    string Name,
    string DisplayName,
    Type ValueType,
    ValidationAttribute[] Attributes);

internal static class SometimesValidationHelpers
{
    public static string CombinePath(string basePath, string segment) =>
        string.IsNullOrEmpty(basePath) ? segment : $"{basePath}.{segment}";

    public static bool ValidateSyncAttributes(
        ValidateContext context,
        ValidationAttribute[] attributes,
        object? value,
        ValidationContext validationContext,
        string displayName,
        string targetPath,
        string basePath,
        object container,
        bool skipAsyncAttributes)
    {
        bool hasErrors = false;
        for (int i = 0; i < attributes.Length; i++)
        {
            ValidationAttribute attribute = attributes[i];
            if (skipAsyncAttributes && attribute is AsyncValidationAttribute)
            {
                continue;
            }

            ValidationResult? result = attribute.GetValidationResult(value, validationContext);
            if (result is not null && result != ValidationResult.Success)
            {
                hasErrors = true;
                AddValidationResultErrors(context, result, displayName, targetPath, basePath, container);
            }
        }

        return hasErrors;
    }

    public static async Task ValidateAsyncAttributesAsync(
        ValidateContext context,
        ValidationAttribute[] attributes,
        object? value,
        ValidationContext validationContext,
        string displayName,
        string targetPath,
        string basePath,
        object container,
        CancellationToken cancellationToken)
    {
        for (int i = 0; i < attributes.Length; i++)
        {
            if (attributes[i] is not AsyncValidationAttribute asyncAttribute)
            {
                continue;
            }

            ValidationResult? result = await asyncAttribute.GetValidationResultAsync(
                value,
                validationContext,
                cancellationToken);

            if (result is not null && result != ValidationResult.Success)
            {
                AddValidationResultErrors(context, result, displayName, targetPath, basePath, container);
            }
        }
    }

    public static void AddValidationResultErrors(
        ValidateContext context,
        ValidationResult result,
        string displayName,
        string propertyPath,
        string basePath,
        object container)
    {
        string errorMessage = result.ErrorMessage ?? "Validation failed.";
        bool addedAny = false;
        foreach (string memberName in result.MemberNames)
        {
            if (string.IsNullOrEmpty(memberName))
            {
                continue;
            }

            addedAny = true;
            context.AddValidationError(new ValidationError
            {
                Name = memberName,
                Path = CombinePath(basePath, memberName),
                ErrorMessage = errorMessage,
                Container = container,
            });
        }

        if (!addedAny)
        {
            context.AddValidationError(new ValidationError
            {
                Name = displayName,
                Path = propertyPath,
                ErrorMessage = errorMessage,
                Container = container,
            });
        }
    }

    public static void ValidateNestedValue(
        object value,
        Type declaredType,
        string basePath,
        ValidateContext context)
    {
        if (value is string)
        {
            return;
        }

        if (value is IEnumerable enumerable)
        {
            int index = 0;
            foreach (object? item in enumerable)
            {
                if (item is not null && context.ValidationOptions.TryGetValidatableTypeInfo(item.GetType(), out IValidatableTypeInfo? itemInfo))
                {
                    ValidateWithDepthGuard(itemInfo, item, $"{basePath}[{index}]", context);
                }

                index++;
            }

            return;
        }

        Type runtimeType = value.GetType();
        if (context.ValidationOptions.TryGetValidatableTypeInfo(runtimeType, out IValidatableTypeInfo? nestedInfo) ||
            (runtimeType != declaredType && context.ValidationOptions.TryGetValidatableTypeInfo(declaredType, out nestedInfo)))
        {
            ValidateWithDepthGuard(nestedInfo, value, basePath, context);
        }
    }

    public static async Task ValidateNestedValueAsync(
        object value,
        Type declaredType,
        string basePath,
        ValidateContext context,
        CancellationToken cancellationToken)
    {
        if (value is string)
        {
            return;
        }

        if (value is IEnumerable enumerable)
        {
            int index = 0;
            foreach (object? item in enumerable)
            {
                if (item is not null && context.ValidationOptions.TryGetValidatableTypeInfo(item.GetType(), out IValidatableTypeInfo? itemInfo))
                {
                    await ValidateWithDepthGuardAsync(itemInfo, item, $"{basePath}[{index}]", context, cancellationToken);
                }

                index++;
            }

            return;
        }

        Type runtimeType = value.GetType();
        if (context.ValidationOptions.TryGetValidatableTypeInfo(runtimeType, out IValidatableTypeInfo? nestedInfo) ||
            (runtimeType != declaredType && context.ValidationOptions.TryGetValidatableTypeInfo(declaredType, out nestedInfo)))
        {
            await ValidateWithDepthGuardAsync(nestedInfo, value, basePath, context, cancellationToken);
        }
    }

    public static void ThrowIfMaxDepthExceeded(ValidateContext context)
    {
        if (context.CurrentDepth >= context.ValidationOptions.MaxDepth)
        {
            throw new InvalidOperationException(
                $"Validation exceeded maximum depth of {context.ValidationOptions.MaxDepth}.");
        }
    }

    private static void ValidateWithDepthGuard(
        IValidatableTypeInfo typeInfo,
        object value,
        string path,
        ValidateContext context)
    {
        ThrowIfMaxDepthExceeded(context);
        string previousPath = context.CurrentValidationPath;
        int previousDepth = context.CurrentDepth;
        context.CurrentValidationPath = path;
        context.CurrentDepth = previousDepth + 1;
        try
        {
            typeInfo.Validate(value, context);
        }
        finally
        {
            context.CurrentValidationPath = previousPath;
            context.CurrentDepth = previousDepth;
        }
    }

    private static async Task ValidateWithDepthGuardAsync(
        IValidatableTypeInfo typeInfo,
        object value,
        string path,
        ValidateContext context,
        CancellationToken cancellationToken)
    {
        ThrowIfMaxDepthExceeded(context);
        string previousPath = context.CurrentValidationPath;
        int previousDepth = context.CurrentDepth;
        context.CurrentValidationPath = path;
        context.CurrentDepth = previousDepth + 1;
        try
        {
            await typeInfo.ValidateAsync(value, context, cancellationToken);
        }
        finally
        {
            context.CurrentValidationPath = previousPath;
            context.CurrentDepth = previousDepth;
        }
    }
}

internal sealed class SometimesValueTypeInfo : IValidatableTypeInfo
{
    private readonly Type _valueType;

    public SometimesValueTypeInfo(Type valueType)
    {
        _valueType = valueType;
    }

    public bool TryFindProperty(
        string propertyName,
        ValidationOptions validationOptions,
        [NotNullWhen(true)] out IValidatablePropertyInfo? validatablePropertyInfo)
    {
        validatablePropertyInfo = null;
        return false;
    }

    public void Validate(object? value, ValidateContext context)
    {
        ArgumentNullException.ThrowIfNull(context);
        if (value is ISometimes { IsPresent: true, UntypedValue: { } unwrapped })
        {
            SometimesValidationHelpers.ValidateNestedValue(unwrapped, _valueType, context.CurrentValidationPath, context);
        }
    }

    public async Task ValidateAsync(object? value, ValidateContext context, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(context);
        if (value is ISometimes { IsPresent: true, UntypedValue: { } unwrapped })
        {
            await SometimesValidationHelpers.ValidateNestedValueAsync(unwrapped, _valueType, context.CurrentValidationPath, context, cancellationToken);
        }
    }
}

internal sealed class SometimesValidatablePropertyInfo : IValidatablePropertyInfo
{
    private readonly SometimesPropertyPlan _plan;

    public SometimesValidatablePropertyInfo(SometimesPropertyPlan plan)
    {
        _plan = plan;
    }

    public void Validate(object containingObject, ValidateContext context)
    {
        ArgumentNullException.ThrowIfNull(containingObject);
        ArgumentNullException.ThrowIfNull(context);

        if (_plan.Property.GetValue(containingObject) is not ISometimes { IsPresent: true } sometimes)
        {
            return;
        }

        object? unwrapped = sometimes.UntypedValue;
        string basePath = context.CurrentValidationPath;
        string propertyPath = SometimesValidationHelpers.CombinePath(basePath, _plan.Name);
        ValidationContext validationContext = new(containingObject, context.ServiceProvider, items: null)
        {
            MemberName = _plan.Name,
            DisplayName = _plan.DisplayName,
        };

        _ = SometimesValidationHelpers.ValidateSyncAttributes(
            context,
            _plan.Attributes,
            unwrapped,
            validationContext,
            _plan.DisplayName,
            propertyPath,
            basePath,
            containingObject,
            skipAsyncAttributes: false);

        if (unwrapped is not null)
        {
            SometimesValidationHelpers.ValidateNestedValue(unwrapped, _plan.ValueType, propertyPath, context);
        }
    }

    public async Task ValidateAsync(object containingObject, ValidateContext context, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(containingObject);
        ArgumentNullException.ThrowIfNull(context);

        if (_plan.Property.GetValue(containingObject) is not ISometimes { IsPresent: true } sometimes)
        {
            return;
        }

        object? unwrapped = sometimes.UntypedValue;
        string basePath = context.CurrentValidationPath;
        string propertyPath = SometimesValidationHelpers.CombinePath(basePath, _plan.Name);
        ValidationContext validationContext = new(containingObject, context.ServiceProvider, items: null)
        {
            MemberName = _plan.Name,
            DisplayName = _plan.DisplayName,
        };

        bool hasSyncErrors = SometimesValidationHelpers.ValidateSyncAttributes(
            context,
            _plan.Attributes,
            unwrapped,
            validationContext,
            _plan.DisplayName,
            propertyPath,
            basePath,
            containingObject,
            skipAsyncAttributes: true);

        if (!hasSyncErrors)
        {
            await SometimesValidationHelpers.ValidateAsyncAttributesAsync(
                context,
                _plan.Attributes,
                unwrapped,
                validationContext,
                _plan.DisplayName,
                propertyPath,
                basePath,
                containingObject,
                cancellationToken);
        }

        if (unwrapped is not null)
        {
            await SometimesValidationHelpers.ValidateNestedValueAsync(unwrapped, _plan.ValueType, propertyPath, context, cancellationToken);
        }
    }
}

internal sealed class SometimesContainingTypeInfo : IValidatableTypeInfo
{
    private readonly string _typeDisplayName;
    private readonly IValidatableTypeInfo _innerTypeInfo;
    private readonly List<SometimesPropertyPlan> _sometimesProperties;
    private readonly Dictionary<string, SometimesValidatablePropertyInfo> _sometimesByName;
    private readonly List<string> _otherPropertyNames;
    private readonly ValidationAttribute[] _typeAttributes;

    public SometimesContainingTypeInfo(
        string typeDisplayName,
        IValidatableTypeInfo innerTypeInfo,
        List<SometimesPropertyPlan> sometimesProperties,
        Dictionary<string, SometimesValidatablePropertyInfo> sometimesByName,
        List<string> otherPropertyNames,
        ValidationAttribute[] typeAttributes)
    {
        _typeDisplayName = typeDisplayName;
        _innerTypeInfo = innerTypeInfo;
        _sometimesProperties = sometimesProperties;
        _sometimesByName = sometimesByName;
        _otherPropertyNames = otherPropertyNames;
        _typeAttributes = typeAttributes;
    }

    public bool TryFindProperty(
        string propertyName,
        ValidationOptions validationOptions,
        [NotNullWhen(true)] out IValidatablePropertyInfo? validatablePropertyInfo)
    {
        if (_sometimesByName.TryGetValue(propertyName, out SometimesValidatablePropertyInfo? sometimesProperty))
        {
            validatablePropertyInfo = sometimesProperty;
            return true;
        }

        return _innerTypeInfo.TryFindProperty(propertyName, validationOptions, out validatablePropertyInfo);
    }

    public void Validate(object? value, ValidateContext context)
    {
        ArgumentNullException.ThrowIfNull(context);
        if (value is null)
        {
            return;
        }

        SometimesValidationHelpers.ThrowIfMaxDepthExceeded(context);

        int errorCountBefore = context.ValidationErrors?.Count ?? 0;
        for (int i = 0; i < _otherPropertyNames.Count; i++)
        {
            if (_innerTypeInfo.TryFindProperty(_otherPropertyNames[i], context.ValidationOptions, out IValidatablePropertyInfo? otherProperty) &&
                otherProperty is not null)
            {
                otherProperty.Validate(value, context);
            }
        }

        for (int i = 0; i < _sometimesProperties.Count; i++)
        {
            _sometimesByName[_sometimesProperties[i].Name].Validate(value, context);
        }

        if ((context.ValidationErrors?.Count ?? 0) == errorCountBefore)
        {
            ValidateTypeLevel(value, context);
        }
    }

    public async Task ValidateAsync(object? value, ValidateContext context, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(context);
        if (value is null)
        {
            return;
        }

        SometimesValidationHelpers.ThrowIfMaxDepthExceeded(context);

        int errorCountBefore = context.ValidationErrors?.Count ?? 0;
        for (int i = 0; i < _otherPropertyNames.Count; i++)
        {
            if (_innerTypeInfo.TryFindProperty(_otherPropertyNames[i], context.ValidationOptions, out IValidatablePropertyInfo? otherProperty) &&
                otherProperty is not null)
            {
                await otherProperty.ValidateAsync(value, context, cancellationToken);
            }
        }

        for (int i = 0; i < _sometimesProperties.Count; i++)
        {
            await _sometimesByName[_sometimesProperties[i].Name].ValidateAsync(value, context, cancellationToken);
        }

        if ((context.ValidationErrors?.Count ?? 0) == errorCountBefore)
        {
            await ValidateTypeLevelAsync(value, context, cancellationToken);
        }
    }

    private void ValidateTypeLevel(object value, ValidateContext context)
    {
        if (_typeAttributes.Length == 0 && value is not IValidatableObject)
        {
            return;
        }

        string basePath = context.CurrentValidationPath;
        ValidationContext validationContext = new(value, context.ServiceProvider, items: null) { DisplayName = _typeDisplayName };

        _ = SometimesValidationHelpers.ValidateSyncAttributes(
            context, _typeAttributes, value, validationContext, _typeDisplayName, basePath, basePath, value, skipAsyncAttributes: false);

        if (value is IValidatableObject validatable)
        {
            foreach (ValidationResult result in validatable.Validate(validationContext))
            {
                if (result != ValidationResult.Success)
                {
                    SometimesValidationHelpers.AddValidationResultErrors(context, result, _typeDisplayName, basePath, basePath, value);
                }
            }
        }
    }

    private async Task ValidateTypeLevelAsync(object value, ValidateContext context, CancellationToken cancellationToken)
    {
        if (_typeAttributes.Length == 0 && value is not IValidatableObject)
        {
            return;
        }

        string basePath = context.CurrentValidationPath;
        ValidationContext validationContext = new(value, context.ServiceProvider, items: null) { DisplayName = _typeDisplayName };

        bool hasSyncErrors = SometimesValidationHelpers.ValidateSyncAttributes(
            context, _typeAttributes, value, validationContext, _typeDisplayName, basePath, basePath, value, skipAsyncAttributes: true);

        if (!hasSyncErrors)
        {
            await SometimesValidationHelpers.ValidateAsyncAttributesAsync(
                context, _typeAttributes, value, validationContext, _typeDisplayName, basePath, basePath, value, cancellationToken);
        }

        if (value is IValidatableObject validatable)
        {
            foreach (ValidationResult result in validatable.Validate(validationContext))
            {
                if (result != ValidationResult.Success)
                {
                    SometimesValidationHelpers.AddValidationResultErrors(context, result, _typeDisplayName, basePath, basePath, value);
                }
            }
        }
    }
}
