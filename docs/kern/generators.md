# TypeScript Props Generator

`Kern.Generators` is a Roslyn incremental source generator (`IIncrementalGenerator`, targeting `netstandard2.0` with zero runtime reflection) that emits strict TypeScript `export interface` declarations from C# types annotated with `[KernProps]` (`Kern.Inertia.KernPropsAttribute`).

## Project Setup

Install `Kern.Inertia` and `Kern.Generators` from NuGet (`Kern.Generators` packs under `analyzers/dotnet/cs/` so it runs at compile time without adding a runtime dependency):

```xml
<ItemGroup>
  <PackageReference Include="Kern.Inertia" Version="..." />
  <PackageReference Include="Kern.Generators" Version="..." PrivateAssets="all" />
</ItemGroup>
```

When referencing `Kern.Generators` directly from source inside the Kern repository via `<ProjectReference>`, add `OutputItemType="Analyzer" ReferenceOutputAssembly="false"`.

`Kern.Generators` targets `netstandard2.0` with `<IsRoslynComponent>true</IsRoslynComponent>`, `<EnforceExtendedAnalyzerRules>true</EnforceExtendedAnalyzerRules>`, and `<IncludeBuildOutput>false</IncludeBuildOutput>`.

## Annotating Types with `[KernProps]`

Decorate DTOs, records, classes, or structs with `Kern.Inertia.KernPropsAttribute`:

```csharp
using System.Text.Json.Serialization;
using Kern.Inertia;

[KernProps]
public sealed record DashboardProps(
    string UserName,
    int UnreadCount,
    bool IsAdmin,
    [property: JsonPropertyName("active_team")] TeamSummaryProps? ActiveTeam,
    IReadOnlyList<string> Roles)
{
    [JsonIgnore]
    public string InternalNote { get; init; } = string.Empty;
}

[KernProps]
public sealed record TeamSummaryProps(Guid Id, string Name);
```

`KernPropsTypeScriptGenerator` collects public instance properties with public getters across the type hierarchy (derived members shadow base members by name; static properties and indexers are skipped). Properties are emitted as `readonly` TypeScript fields:

- `[JsonIgnore]` skips the property before type mapping, so ignored properties never trigger `KERN001`.
- `[JsonPropertyName("...")]` uses the specified non-empty name verbatim. Otherwise, property names are camelCased (`UserName` → `userName`).
- Names that are not valid TypeScript identifiers are double-quoted and escaped.
- Interfaces are emitted in ordinal order by simple type name. Duplicate simple type names are emitted once.

## Type Mapping Table

| C# Type | Generated TypeScript Type | Notes |
| --- | --- | --- |
| `string`, `char` | `string` | |
| `bool` | `boolean` | |
| `byte`, `sbyte`, `short`, `ushort`, `int`, `uint`, `long`, `ulong`, `float`, `double`, `decimal` | `number` | |
| `System.Guid`, `System.DateTime`, `System.DateTimeOffset`, `System.DateOnly`, `System.TimeOnly`, `System.TimeSpan`, `System.Uri` | `string` | Common string-serialized BCL types. |
| `T?` (`Nullable<T>` or nullable reference annotation) | `T \| null` | Does not duplicate `\| null` if already nullable. |
| `enum` (`TypeKind.Enum`) | `number` | Any enum maps to `number`. |
| `T[]` (rank-1 array) | `readonly T[]` | Wrapped as `readonly (T)[]` when `T` contains `\|` or starts with `readonly `. Multi-dimensional arrays fail with `KERN001`. |
| `IEnumerable<T>`, `IReadOnlyCollection<T>`, `IReadOnlyList<T>`, `ICollection<T>`, `IList<T>`, `List<T>`, `HashSet<T>`, `ISet<T>`, `IReadOnlySet<T>`, `Collection<T>`, `ReadOnlyCollection<T>` | `readonly T[]` | Wrapped as `readonly (T)[]` when `T` contains `\|` or starts with `readonly `. |
| `IDictionary<string, TValue>`, `IReadOnlyDictionary<string, TValue>`, `Dictionary<string, TValue>` | `Readonly<Record<string, TValue>>` | Key must be non-nullable `string`. Non-`string` or `string?` keys fail with `KERN001`. |
| Non-generic nested or self-referencing `[KernProps]` type | `{TypeName}` | Annotated with `[Kern.Inertia.KernProps]`. |
| `Sometimes<T>` (`Kern.Core.Sometimes<T>`) | `readonly prop?: T` | Emits an optional TypeScript property (`?:`) and validates `T` recursively (unsupported inner types still emit `KERN001`). |
| `[JsonPropertyName("name")]` | `readonly name: ...` | Overrides default camelCase naming when non-empty. |
| `[JsonIgnore]` | *(omitted)* | Excluded from generated interface and type checking. |

## Strict Error Diagnostic (`KERN001`)

`Kern.Generators` never falls back to `any` (Rule 11). If a non-ignored property has an unsupported type (for example `object`, `JsonElement`, a multi-dimensional array, a dictionary with a non-`string` or `string?` key, a generic type outside the collections/dictionaries above, or an unannotated class/record/struct), compilation fails with `KERN001`:

| Property | Value |
| --- | --- |
| ID | `KERN001` |
| Descriptor | `DiagnosticDescriptors.UnsupportedPropType` |
| Title | `Unsupported KernProps property type` |
| Severity | `DiagnosticSeverity.Error` (enabled by default) |
| Category | `Kern.Generators` |
| Message | `Property '{0}' on '{1}' has unsupported type '{2}' and cannot be mapped to a strict TypeScript type` |

Fix `KERN001` by annotating nested DTOs with `[KernProps]`, changing the property to a supported type, or marking internal-only properties with `[JsonIgnore]`.

## Consuming Generated Output

The generator emits `KernGeneratedTypeScriptProps.g.cs` into the consuming assembly containing `internal static class KernGeneratedTypeScriptProps` in `namespace Kern.Generators`:

| Member | Type | Description |
| --- | --- | --- |
| `KernGeneratedTypeScriptProps.Content` | `const string` | Full generated TypeScript declaration (`.d.ts`) file content including the `// <auto-generated />` header and all `export interface` blocks. |
| `KernGeneratedTypeScriptProps.Interfaces` | `static readonly IReadOnlyDictionary<string, string>` | Individual `export interface` declarations keyed by C# type name (`StringComparer.Ordinal`). |

For example, write the generated declarations to your frontend folder from a CLI command or test:

```csharp
using Kern.Generators;

await File.WriteAllTextAsync(
    "Resources/js/types/props.generated.d.ts",
    KernGeneratedTypeScriptProps.Content,
    cancellationToken);

string dashboardInterface = KernGeneratedTypeScriptProps.Interfaces["DashboardProps"];
```

## Type-Safe Route Generation (`[KernRoutes]` & `KERN005`)

Declare named routes on a single `partial` class (e.g., `Routes/AppRoutes.cs`) using `[KernRoutes]` and `[KernRoute]`:

```csharp
using Kern.Core.Routing;

[KernRoutes]
[KernRoute("tasks.index", "/tasks", "GET")]
[KernRoute("api.tasks.patch", "/api/tasks/{id:int}", "PATCH")]
public static partial class AppRoutes;
```

`KernRoutesGenerator` emits:
- **C# URL builders & patterns:** `AppRoutes.TasksIndex()`, `AppRoutes.ApiTasksPatch(int id)`, `AppRoutes.ApiTasksPatchPattern`, and `AppRoutes.All`.
- **Strict TypeScript helpers (`KernGeneratedTypeScriptRoutes.Content`):** `routes.apiTasksPatch(id)` returning `{ readonly url: string; readonly method: "patch" }`.
- **Startup parity verification:** Register `options.Routes.DeclareRoutes(AppRoutes.All)` in `Bootstrap/AppOptions.cs` so `KernRoutesStartupValidator` fails startup if any declared route is not mapped in `EndpointDataSource`.
- **Diagnostic `KERN005`:** Fails compile time on non-partial classes, duplicate route names, invalid HTTP methods, malformed templates, or unsupported parameter constraints (supported: `int`, `long`, `guid`, `bool`, `alpha`, `string`).
