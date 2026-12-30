using System.Reflection;
using Spectre.Console.Cli;

namespace Kern.Cli;

/// <summary>
/// Lightweight, instance-scoped <see cref="ITypeRegistrar"/> with zero global state.
/// </summary>
public sealed class KernTypeRegistrar : ITypeRegistrar
{
    private readonly Dictionary<Type, List<Func<object>>> _registrations = [];

    /// <inheritdoc />
    public ITypeResolver Build() =>
        new KernTypeResolver(_registrations.ToDictionary(
            static pair => pair.Key,
            static pair => new List<Func<object>>(pair.Value)));

    /// <inheritdoc />
    public void Register(Type service, Type implementation)
    {
        ArgumentNullException.ThrowIfNull(service);
        ArgumentNullException.ThrowIfNull(implementation);

        AddRegistration(service, () => CreateInstance(implementation, _registrations));
    }

    /// <inheritdoc />
    public void RegisterInstance(Type service, object implementation)
    {
        ArgumentNullException.ThrowIfNull(service);
        ArgumentNullException.ThrowIfNull(implementation);

        AddRegistration(service, () => implementation);
    }

    /// <inheritdoc />
    public void RegisterLazy(Type service, Func<object> factory)
    {
        ArgumentNullException.ThrowIfNull(service);
        ArgumentNullException.ThrowIfNull(factory);

        Lazy<object> lazy = new(factory, LazyThreadSafetyMode.ExecutionAndPublication);
        AddRegistration(service, () => lazy.Value);
    }

    private void AddRegistration(Type service, Func<object> factory)
    {
        if (!_registrations.TryGetValue(service, out List<Func<object>>? factories))
        {
            factories = [];
            _registrations[service] = factories;
        }

        factories.Add(factory);
    }

    private static object CreateInstance(Type implementation, Dictionary<Type, List<Func<object>>> registrations)
    {
        ConstructorInfo[] constructors = implementation.GetConstructors(BindingFlags.Public | BindingFlags.Instance);
        if (constructors.Length == 0)
        {
            return Activator.CreateInstance(implementation)
                ?? throw new InvalidOperationException($"Unable to create instance of '{implementation.FullName}'.");
        }

        // Prefer the constructor with the most resolvable parameters.
        ConstructorInfo? bestConstructor = null;
        object?[]? bestArgs = null;

        foreach (ConstructorInfo constructor in constructors.OrderByDescending(static c => c.GetParameters().Length))
        {
            ParameterInfo[] parameters = constructor.GetParameters();
            object?[] args = new object?[parameters.Length];
            bool allResolved = true;

            for (int i = 0; i < parameters.Length; i++)
            {
                ParameterInfo parameter = parameters[i];
                if (registrations.TryGetValue(parameter.ParameterType, out List<Func<object>>? factories) &&
                    factories.Count > 0)
                {
                    args[i] = factories[^1]();
                }
                else if (TryResolveEnumerable(parameter.ParameterType, registrations, out object? enumerable))
                {
                    args[i] = enumerable;
                }
                else if (parameter.HasDefaultValue)
                {
                    args[i] = parameter.DefaultValue;
                }
                else
                {
                    allResolved = false;
                    break;
                }
            }

            if (allResolved)
            {
                bestConstructor = constructor;
                bestArgs = args;
                break;
            }
        }

        if (bestConstructor is null || bestArgs is null)
        {
            throw new InvalidOperationException(
                $"No public constructor of '{implementation.FullName}' could be satisfied from registered services.");
        }

        return bestConstructor.Invoke(bestArgs);
    }

    private static bool TryResolveEnumerable(
        Type type,
        Dictionary<Type, List<Func<object>>> registrations,
        out object? result)
    {
        if (type.IsGenericType && type.GetGenericTypeDefinition() == typeof(IEnumerable<>))
        {
            Type itemType = type.GetGenericArguments()[0];
            if (registrations.TryGetValue(itemType, out List<Func<object>>? factories) && factories.Count > 0)
            {
                Array array = Array.CreateInstance(itemType, factories.Count);
                for (int i = 0; i < factories.Count; i++)
                {
                    array.SetValue(factories[i](), i);
                }

                result = array;
                return true;
            }

            result = Array.CreateInstance(itemType, 0);
            return true;
        }

        result = null;
        return false;
    }

    private sealed class KernTypeResolver(Dictionary<Type, List<Func<object>>> registrations) : ITypeResolver
    {
        public object? Resolve(Type? type)
        {
            if (type is null)
            {
                return null;
            }

            if (registrations.TryGetValue(type, out List<Func<object>>? factories) && factories.Count > 0)
            {
                return factories[^1]();
            }

            if (TryResolveEnumerable(type, registrations, out object? enumerable))
            {
                return enumerable;
            }

            if (!type.IsAbstract && !type.IsInterface)
            {
                return CreateInstance(type, registrations);
            }

            return null;
        }
    }
}
