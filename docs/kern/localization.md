# Localization & Culture Resolution (`Kern.Core.Localization`)

Kern provides fail-closed culture resolution and lock-free `FrozenDictionary` message catalogs (`IKernLocalizer`) wired directly into `KernUiContext` (for Blazor SSR) and `InertiaLocalization.ShareTranslations()` (for Inertia React pages), with zero extra NuGet packages.

## Wiring

Register `KernLocalizationPackage` in `Bootstrap/AppOptions.cs`:

```csharp
options.Packages.Add(new KernLocalizationPackage(static loc =>
{
    loc.DefaultCulture = "en";
    loc.SupportedCultures.Add("de");
    loc.ResourcesPath = "Resources/lang"; // optional {culture}.json files
    loc.AddCatalog("en", new Dictionary<string, string>
    {
        ["tasks.title"] = "Tasks",
        ["tasks.count.one"] = "{0} task",
        ["tasks.count.other"] = "{0} tasks",
    });
    loc.AddCatalog("de", new Dictionary<string, string>
    {
        ["tasks.title"] = "Aufgaben",
        ["tasks.count.one"] = "{0} Aufgabe",
        ["tasks.count.other"] = "{0} Aufgaben",
    });
}));

options.Register = static registrar => registrar.ShareTranslations();
```

## Culture Resolution Order (Fail-Closed)

Every request resolves strictly against `SupportedCultures` (unknown or malformed values always fall back to `DefaultCulture`):
1. Query parameter (`?lang=de`, configurable via `QueryParamName`, or `null` to disable)
2. Authenticated user claim (`kern:locale`)
3. Cookie (`kern.locale`)
4. `Accept-Language` header (quality-weighted, matching exact or two-letter parent tag)
5. `DefaultCulture`

`KernLocalizationMiddleware` sets `CultureInfo.CurrentCulture` and `CultureInfo.CurrentUICulture` for the request and restores them in `finally`, so `KernUiContext.HtmlLang` and `FormatTimestamp(...)` stay synchronized automatically.
