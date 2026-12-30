using System.Globalization;
using System.Text;
using System.Text.Json;
using Kern.Core;
using Kern.Verify.Verifiers;
using Spectre.Console;

namespace Kern.Verify.Specs;

/// <summary>
/// Executes a declarative <c>*.verify.json</c> specification as an <see cref="IKernVerifier"/>.
/// </summary>
public sealed class SpecKernVerifier : IKernVerifier
{
    private readonly LoadedVerifySpec _spec;

    public SpecKernVerifier(LoadedVerifySpec spec)
    {
        ArgumentNullException.ThrowIfNull(spec);
        _spec = spec;
    }

    public string Feature => _spec.Document.Feature;

    public string Name => _spec.Document.Name;

    public string Description => _spec.Document.Description;

    public VerifyCategory Category => VerifyCategory.Spec;

    public async Task<VerifyOutcome> VerifyAsync(KernVerifyContext context, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(context);

        context.Evidence.Add("specFile", Path.GetFileName(_spec.SourcePath));
        context.Evidence.Add("stepCount", _spec.Document.Steps.Count);

        AuthMatrixSessionMinter minter = new(context.VerifyOptions.AuthMatrix);
        List<string> failures = [];
        List<string> skippedReasons = [];

        for (int index = 0; index < _spec.Document.Steps.Count; index++)
        {
            VerifySpecStep step = _spec.Document.Steps[index];
            if (step.Type.Equals("browser", StringComparison.OrdinalIgnoreCase))
            {
                (string? browserError, string? skipReason) =
                    await ExecuteBrowserStepAsync(context, step, index, cancellationToken);
                if (browserError is not null)
                {
                    failures.Add(browserError);
                }
                else if (skipReason is not null)
                {
                    skippedReasons.Add(skipReason);
                }

                continue;
            }

            string? stepError = step.Type.ToUpperInvariant() switch
            {
                "HTTP" => await ExecuteHttpStepAsync(context, minter, step, isInertia: false, index, cancellationToken),
                "INERTIA" => await ExecuteHttpStepAsync(context, minter, step, isInertia: true, index, cancellationToken),
                "CLI" => await ExecuteCliStepAsync(context, step, index, cancellationToken),
                _ => $"Step[{index}]: Unsupported step type '{step.Type}'.",
            };

            if (stepError is not null)
            {
                failures.Add(stepError);
            }
        }

        if (failures.Count > 0)
        {
            return VerifyOutcome.Fail(string.Join(" | ", failures));
        }

        if (skippedReasons.Count == _spec.Document.Steps.Count)
        {
            return VerifyOutcome.Skip(skippedReasons[0]);
        }

        if (skippedReasons.Count > 0)
        {
            int passedSteps = _spec.Document.Steps.Count - skippedReasons.Count;
            context.Evidence.Add("skippedSteps", skippedReasons.Count);
            return VerifyOutcome.Pass(
                $"{passedSteps} of {_spec.Document.Steps.Count} declarative spec step(s) passed ({skippedReasons.Count} skipped: {skippedReasons[0]}).");
        }

        return VerifyOutcome.Pass($"All {_spec.Document.Steps.Count} declarative spec step(s) passed.");
    }

    private static async Task<(string? Error, string? SkipReason)> ExecuteBrowserStepAsync(
        KernVerifyContext context,
        VerifySpecStep step,
        int stepIndex,
        CancellationToken cancellationToken)
    {
        if (context.RunOptions.SkipBrowser)
        {
            return (null, "Browser step skipped because --no-browser was specified.");
        }

        string? cookieHeader = null;
        if (!string.IsNullOrWhiteSpace(step.Persona))
        {
            VerifyPersona? persona = ResolvePersona(context.VerifyOptions.AuthMatrix, step.Persona);
            if (persona is null)
            {
                return ($"Step[{stepIndex}] (browser {step.Path}): Unknown persona '{step.Persona}'.", null);
            }

            if (!persona.IsAnonymous)
            {
                (_, IServiceProvider browserServices) = await context.ResolveBrowserTargetAsync(cancellationToken);
                AuthMatrixSessionMinter browserMinter = new(context.VerifyOptions.AuthMatrix);
                using HttpRequestMessage probe = new(HttpMethod.Get, step.Path!);
                await browserMinter.ApplyAuthenticationAsync(browserServices, persona, probe, cancellationToken);
                if (probe.Headers.TryGetValues("Cookie", out IEnumerable<string>? cookies))
                {
                    cookieHeader = string.Join("; ", cookies);
                }
            }
        }

        IReadOnlyList<Browser.BrowserViewportPreset> viewports = step.Viewports is { Count: > 0 }
            ? step.Viewports
            : [Browser.BrowserViewportPreset.Desktop];

        IReadOnlyList<Browser.BrowserColorScheme> colorSchemes = step.ColorSchemes is { Count: > 0 }
            ? step.ColorSchemes
            : [Browser.BrowserColorScheme.Light];

        List<string> stepFailures = [];
        foreach (Browser.BrowserViewportPreset viewport in viewports)
        {
            foreach (Browser.BrowserColorScheme scheme in colorSchemes)
            {
                Browser.BrowserCheckResult result = await context.CheckBrowserPageAsync(
                    new Browser.BrowserCheckRequest
                    {
                        Path = step.Path!,
                        Viewport = viewport,
                        ColorScheme = scheme,
                        ExpectText = step.ExpectText,
                        ExpectSelector = step.ExpectSelector,
                        ExpectNoConsoleErrors = step.ExpectNoConsoleErrors ?? true,
                        ExpectNoHorizontalOverflow = step.ExpectNoHorizontalOverflow ?? true,
                        ExpectNoFailedRequests = step.ExpectNoFailedRequests ?? true,
                        CookieHeader = cookieHeader,
                    },
                    cancellationToken);

                if (result.BrowserUnavailable)
                {
                    return context.RunOptions.RequireBrowser
                        ? ($"Step[{stepIndex}] (browser {step.Path}): {result.Summary}", null)
                        : (null, result.Summary);
                }

                if (!result.Passed)
                {
                    stepFailures.Add($"Step[{stepIndex}] (browser {step.Path} {viewport}/{scheme}): {result.Summary}");
                }
            }
        }

        return stepFailures.Count == 0
            ? (null, null)
            : (string.Join(" | ", stepFailures), null);
    }

    private static async Task<string?> ExecuteHttpStepAsync(
        KernVerifyContext context,
        AuthMatrixSessionMinter minter,
        VerifySpecStep step,
        bool isInertia,
        int stepIndex,
        CancellationToken cancellationToken)
    {
        string method = string.IsNullOrWhiteSpace(step.Method) ? "GET" : step.Method.ToUpperInvariant();
        string path = step.Path!;

        using HttpRequestMessage request = new(new HttpMethod(method), path);

        if (isInertia)
        {
            request.Headers.TryAddWithoutValidation("X-Inertia", "true");
        }

        if (step.Headers is not null)
        {
            foreach ((string key, string value) in step.Headers)
            {
                request.Headers.TryAddWithoutValidation(key, value);
            }
        }

        if (step.Body is not null)
        {
            string contentType = string.IsNullOrWhiteSpace(step.ContentType) ? "application/json" : step.ContentType;
            request.Content = new StringContent(step.Body, Encoding.UTF8, contentType);
        }

        if (!string.IsNullOrWhiteSpace(step.Persona))
        {
            VerifyPersona? persona = ResolvePersona(context.VerifyOptions.AuthMatrix, step.Persona);
            if (persona is null)
            {
                return $"Step[{stepIndex}] ({method} {path}): Unknown persona '{step.Persona}'.";
            }

            await minter.ApplyAuthenticationAsync(context.Services, persona, request, cancellationToken);
        }

        using HttpResponseMessage response = await context.Http.SendAsync(request, cancellationToken);
        int statusCode = (int)response.StatusCode;

        int expectedStatus = step.ExpectStatus ?? 200;
        if (statusCode != expectedStatus)
        {
            return $"Step[{stepIndex}] ({method} {path}): Expected HTTP {expectedStatus}, got HTTP {statusCode}.";
        }

        if (!string.IsNullOrWhiteSpace(step.ExpectContentType))
        {
            string? actualContentType = response.Content.Headers.ContentType?.MediaType;
            if (actualContentType is null
                || !actualContentType.Contains(step.ExpectContentType, StringComparison.OrdinalIgnoreCase))
            {
                return $"Step[{stepIndex}] ({method} {path}): Expected Content-Type containing '{step.ExpectContentType}', got '{actualContentType ?? "(none)"}'.";
            }
        }

        if (step.ExpectHeaders is not null)
        {
            foreach ((string headerName, string expectedValue) in step.ExpectHeaders)
            {
                IEnumerable<string>? values = null;
                bool found = response.Headers.TryGetValues(headerName, out values)
                    || response.Content.Headers.TryGetValues(headerName, out values);

                if (!found || values is null || !values.Any(v => v.Contains(expectedValue, StringComparison.OrdinalIgnoreCase)))
                {
                    return $"Step[{stepIndex}] ({method} {path}): Expected header '{headerName}' containing '{expectedValue}'.";
                }
            }
        }

        string body = await response.Content.ReadAsStringAsync(cancellationToken);

        if (!string.IsNullOrWhiteSpace(step.ExpectBodyContains)
            && !body.Contains(step.ExpectBodyContains, StringComparison.Ordinal))
        {
            return $"Step[{stepIndex}] ({method} {path}): Response body did not contain '{step.ExpectBodyContains}'.";
        }

        if (isInertia && statusCode is >= 200 and <= 299)
        {
            string? inertiaError = ValidateInertiaResponse(response, body, step.ExpectInertiaComponent, stepIndex, method, path);
            if (inertiaError is not null)
            {
                return inertiaError;
            }
        }

        if (step.ExpectJsonEquals is { Count: > 0 })
        {
            string? jsonError = ValidateJsonAssertions(body, step.ExpectJsonEquals, stepIndex, method, path);
            if (jsonError is not null)
            {
                return jsonError;
            }
        }

        return null;
    }

    private static string? ValidateInertiaResponse(
        HttpResponseMessage response,
        string body,
        string? expectedComponent,
        int stepIndex,
        string method,
        string path)
    {
        bool hasInertiaHeader = response.Headers.TryGetValues("X-Inertia", out IEnumerable<string>? values)
            && values.Any(static v => string.Equals(v, "true", StringComparison.OrdinalIgnoreCase));

        if (!hasInertiaHeader)
        {
            return $"Step[{stepIndex}] ({method} {path}): Missing 'X-Inertia: true' response header.";
        }

        if (!response.Headers.Vary.Any(static v => string.Equals(v, "X-Inertia", StringComparison.OrdinalIgnoreCase)))
        {
            return $"Step[{stepIndex}] ({method} {path}): Missing 'Vary: X-Inertia' response header.";
        }

        if (string.IsNullOrWhiteSpace(expectedComponent))
        {
            return null;
        }

        try
        {
            using JsonDocument doc = JsonDocument.Parse(body);
            if (!doc.RootElement.TryGetProperty("component", out JsonElement compProp))
            {
                return $"Step[{stepIndex}] ({method} {path}): Inertia JSON payload missing 'component'.";
            }

            string? actual = compProp.GetString();
            if (!string.Equals(actual, expectedComponent, StringComparison.Ordinal))
            {
                return $"Step[{stepIndex}] ({method} {path}): Expected Inertia component '{expectedComponent}', got '{actual ?? "(null)"}'.";
            }
        }
        catch (JsonException ex)
        {
            return $"Step[{stepIndex}] ({method} {path}): Invalid Inertia JSON: {ex.Message}";
        }

        return null;
    }

    private static string? ValidateJsonAssertions(
        string body,
        IReadOnlyDictionary<string, string> assertions,
        int stepIndex,
        string method,
        string path)
    {
        try
        {
            using JsonDocument doc = JsonDocument.Parse(body);
            foreach ((string jsonPath, string expectedValue) in assertions)
            {
                if (!TryResolveJsonPath(doc.RootElement, jsonPath, out JsonElement element))
                {
                    return $"Step[{stepIndex}] ({method} {path}): JSON path '{jsonPath}' was not found.";
                }

                string actualValue = element.ValueKind switch
                {
                    JsonValueKind.String => element.GetString() ?? string.Empty,
                    JsonValueKind.True => "true",
                    JsonValueKind.False => "false",
                    JsonValueKind.Null => "null",
                    _ => element.GetRawText(),
                };

                if (!string.Equals(actualValue, expectedValue, StringComparison.Ordinal))
                {
                    return $"Step[{stepIndex}] ({method} {path}): JSON path '{jsonPath}' expected '{expectedValue}', got '{actualValue}'.";
                }
            }
        }
        catch (JsonException ex)
        {
            return $"Step[{stepIndex}] ({method} {path}): Response body is not valid JSON: {ex.Message}";
        }

        return null;
    }

    private static bool TryResolveJsonPath(JsonElement root, string path, out JsonElement value)
    {
        JsonElement current = root;
        foreach (string segment in path.Split('.', StringSplitOptions.RemoveEmptyEntries))
        {
            if (current.ValueKind == JsonValueKind.Object && current.TryGetProperty(segment, out JsonElement next))
            {
                current = next;
                continue;
            }

            if (current.ValueKind == JsonValueKind.Array
                && int.TryParse(segment, NumberStyles.Integer, CultureInfo.InvariantCulture, out int arrayIndex)
                && arrayIndex >= 0
                && arrayIndex < current.GetArrayLength())
            {
                current = current[arrayIndex];
                continue;
            }

            value = default;
            return false;
        }

        value = current;
        return true;
    }

    private static async Task<string?> ExecuteCliStepAsync(
        KernVerifyContext context,
        VerifySpecStep step,
        int stepIndex,
        CancellationToken cancellationToken)
    {
        if (context.App is null)
        {
            return $"Step[{stepIndex}] (cli '{step.Command}'): In-process WebApplication is unavailable for CLI step execution.";
        }

        IReadOnlyList<IKernCommand> allCommands = KernApp.GetAllCommands(context.AppOptions);
        IKernCommand? command = allCommands.FirstOrDefault(c =>
            string.Equals(c.Name, step.Command, StringComparison.OrdinalIgnoreCase));

        if (command is null)
        {
            return $"Step[{stepIndex}] (cli '{step.Command}'): Command '{step.Command}' is not registered.";
        }

        using StringWriter outputWriter = new();
        IAnsiConsole bufferConsole = AnsiConsole.Create(new AnsiConsoleSettings
        {
            Ansi = AnsiSupport.No,
            ColorSystem = ColorSystemSupport.NoColors,
            Interactive = InteractionSupport.No,
            Out = new AnsiConsoleOutput(outputWriter),
        });
        bufferConsole.Profile.Width = 1000;

        KernCommandContext commandContext = new(
            context.App,
            step.Args ?? [],
            bufferConsole,
            allCommands,
            context.TimeProvider,
            context.AppOptions);

        int exitCode = await command.ExecuteAsync(commandContext, cancellationToken);
        int expectedExitCode = step.ExpectExitCode ?? 0;

        if (exitCode != expectedExitCode)
        {
            return $"Step[{stepIndex}] (cli '{step.Command}'): Expected exit code {expectedExitCode}, got {exitCode}.";
        }

        if (!string.IsNullOrWhiteSpace(step.ExpectOutputContains))
        {
            string output = outputWriter.ToString();
            if (!output.Contains(step.ExpectOutputContains, StringComparison.Ordinal))
            {
                return $"Step[{stepIndex}] (cli '{step.Command}'): Output did not contain '{step.ExpectOutputContains}'.";
            }
        }

        return null;
    }

    private static VerifyPersona? ResolvePersona(KernAuthMatrixOptions matrix, string personaName)
    {
        if (string.Equals(personaName, VerifyPersona.AnonymousName, StringComparison.OrdinalIgnoreCase))
        {
            return new VerifyPersona { Name = VerifyPersona.AnonymousName, IsAnonymous = true };
        }

        return matrix.Personas.FirstOrDefault(p =>
            string.Equals(p.Name, personaName, StringComparison.OrdinalIgnoreCase));
    }
}
