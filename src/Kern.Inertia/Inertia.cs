using System.Diagnostics.CodeAnalysis;
using System.Text.Json;
using System.Text.Json.Serialization.Metadata;
using Microsoft.AspNetCore.Http;

namespace Kern.Inertia;

[SuppressMessage("Naming", "CA1724:Type names should not match namespaces", Justification = "Inertia is the canonical static entry-point API in Kern.Inertia, matching Inertia.js and Laravel Go conventions.")]
public static partial class Inertia
{
    private static readonly JsonSerializerOptions _propsSerializerOptions = CreateSerializerOptions();

    public static IResult Render(string component, InertiaProps? props = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(component);
        return new InertiaResult(component, props is null ? [] : new InertiaProps(props));
    }

    public static IResult Render<TProps>(string component, TProps props, JsonTypeInfo<TProps>? typeInfo = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(component);
        ArgumentNullException.ThrowIfNull(props);

        if (props is InertiaProps inertiaProps)
        {
            return new InertiaResult(component, new InertiaProps(inertiaProps));
        }

        if (props is IDictionary<string, object?> dictionary)
        {
            return new InertiaResult(component, new InertiaProps(dictionary));
        }

        JsonElement element = typeInfo is not null
            ? JsonSerializer.SerializeToElement(props, typeInfo)
            : JsonSerializer.SerializeToElement(props, _propsSerializerOptions);

        if (element.ValueKind != JsonValueKind.Object)
        {
            throw new ArgumentException(
                $"Inertia props must serialize to a JSON object, but got {element.ValueKind}.",
                nameof(props));
        }

        InertiaProps converted = [];
        foreach (JsonProperty property in element.EnumerateObject())
        {
            converted[property.Name] = property.Value.Clone();
        }

        return new InertiaResult(component, converted);
    }

    public static IResult Location(string url)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(url);
        return new InertiaLocationResult(url);
    }

    public static IResult Location(Uri url)
    {
        ArgumentNullException.ThrowIfNull(url);
        return Location(url.OriginalString);
    }

    public static InertiaProp Always(object? value) =>
        new(InertiaPropLoad.Always, (_, _) => Task.FromResult(value));

    public static InertiaProp Always(Func<HttpContext, CancellationToken, Task<object?>> factory) =>
        new(InertiaPropLoad.Always, factory);

    public static InertiaProp Optional(Func<HttpContext, CancellationToken, Task<object?>> factory) =>
        new(InertiaPropLoad.Optional, factory);

    public static InertiaProp Optional(Func<object?> factory)
    {
        ArgumentNullException.ThrowIfNull(factory);
        return new InertiaProp(InertiaPropLoad.Optional, (_, _) => Task.FromResult(factory()));
    }

    public static InertiaProp Lazy(Func<HttpContext, CancellationToken, Task<object?>> factory) =>
        new(InertiaPropLoad.Eager, factory, isLazy: true);

    public static InertiaProp Lazy(Func<object?> factory)
    {
        ArgumentNullException.ThrowIfNull(factory);
        return new InertiaProp(InertiaPropLoad.Eager, (_, _) => Task.FromResult(factory()), isLazy: true);
    }

    public static InertiaProp Defer(
        Func<HttpContext, CancellationToken, Task<object?>> factory,
        string group = "default") =>
        new(InertiaPropLoad.Deferred, factory, deferredGroup: group);

    public static InertiaProp Defer(Func<object?> factory, string group = "default")
    {
        ArgumentNullException.ThrowIfNull(factory);
        return new InertiaProp(InertiaPropLoad.Deferred, (_, _) => Task.FromResult(factory()), deferredGroup: group);
    }

    public static InertiaProp Merge(object? value) =>
        new InertiaProp(InertiaPropLoad.Eager, (_, _) => Task.FromResult(value)).Merge();

    public static InertiaProp DeepMerge(object? value) =>
        new InertiaProp(InertiaPropLoad.Eager, (_, _) => Task.FromResult(value)).DeepMerge();

    public static InertiaProp Once(object? value, string? key = null, TimeSpan? ttl = null) =>
        new InertiaProp(InertiaPropLoad.Eager, (_, _) => Task.FromResult(value)).Once(key, ttl);

    public static InertiaProp Live(string channel, object? value) =>
        new InertiaProp(InertiaPropLoad.Eager, (_, _) => Task.FromResult(value)).Live(channel);

    public static InertiaProp Live(string channel, Func<HttpContext, CancellationToken, Task<object?>> factory) =>
        new InertiaProp(InertiaPropLoad.Eager, factory).Live(channel);

    public static InertiaProp Live(string channel, Func<object?> factory)
    {
        ArgumentNullException.ThrowIfNull(factory);
        return new InertiaProp(InertiaPropLoad.Eager, (_, _) => Task.FromResult(factory())).Live(channel);
    }

    public static void ValidationErrors(
        HttpContext context,
        IDictionary<string, string[]> errors,
        string? errorBag = null)
    {
        ArgumentNullException.ThrowIfNull(context);
        ArgumentNullException.ThrowIfNull(errors);

        if (errorBag is not null)
        {
            ArgumentException.ThrowIfNullOrWhiteSpace(errorBag);
        }

        Dictionary<string, object?> target = GetOrCreateValidationErrors(context);

        if (errorBag is null)
        {
            foreach (KeyValuePair<string, string[]> entry in errors)
            {
                ArgumentException.ThrowIfNullOrWhiteSpace(entry.Key, nameof(errors));
                string[] messages = entry.Value is null ? [] : [.. entry.Value];
                target[entry.Key] = messages;
            }

            return;
        }

        if (!target.TryGetValue(errorBag, out object? existingBag) ||
            existingBag is not Dictionary<string, string[]> bag)
        {
            bag = new Dictionary<string, string[]>(StringComparer.Ordinal);
            target[errorBag] = bag;
        }

        foreach (KeyValuePair<string, string[]> entry in errors)
        {
            ArgumentException.ThrowIfNullOrWhiteSpace(entry.Key, nameof(errors));
            bag[entry.Key] = entry.Value is null ? [] : [.. entry.Value];
        }
    }

    private static Dictionary<string, object?> GetOrCreateValidationErrors(HttpContext context)
    {
        KernInertiaState? state = KernInertiaState.TryGet(context);
        if (state is not null)
        {
            state.ValidationErrors ??= new Dictionary<string, object?>(StringComparer.Ordinal);
            return state.ValidationErrors;
        }

        if (context.Items.TryGetValue(KernInertiaState.ValidationErrorsItemKey, out object? existing) &&
            existing is Dictionary<string, object?> dictionary)
        {
            return dictionary;
        }

        Dictionary<string, object?> created = new(StringComparer.Ordinal);
        context.Items[KernInertiaState.ValidationErrorsItemKey] = created;
        return created;
    }

    private static JsonSerializerOptions CreateSerializerOptions()
    {
        JsonSerializerOptions options = new()
        {
            PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
            DictionaryKeyPolicy = null,
        };
        options.MakeReadOnly(populateMissingResolver: true);
        return options;
    }

    private sealed class InertiaLocationResult(string url) : IResult
    {
        public Task ExecuteAsync(HttpContext httpContext)
        {
            httpContext.Response.StatusCode = StatusCodes.Status409Conflict;
            httpContext.Response.Headers[InertiaHeaderNames.Location] = url;
            return Task.CompletedTask;
        }
    }
}
