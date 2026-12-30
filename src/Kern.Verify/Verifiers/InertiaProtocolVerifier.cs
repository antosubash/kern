using System.Text.Json;
using Microsoft.Extensions.Primitives;

namespace Kern.Verify.Verifiers;

public sealed class InertiaProtocolVerifier : IKernVerifier
{
    public string Feature => "framework";

    public string Name => "framework:inertia";

    public string Description => "Verifies Inertia v3 response headers and JSON page contract when root route serves Inertia";

    public VerifyCategory Category => VerifyCategory.Framework;

    public async Task<VerifyOutcome> VerifyAsync(KernVerifyContext context, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(context);

        using HttpRequestMessage request = new(HttpMethod.Get, "/");
        request.Headers.Add("X-Inertia", "true");

        using HttpResponseMessage response = await context.Http.SendAsync(request, cancellationToken);

        bool isInertia = response.Headers.TryGetValues("X-Inertia", out IEnumerable<string>? inertiaValues)
            && inertiaValues.Any(static value => string.Equals(value, "true", StringComparison.OrdinalIgnoreCase));

        if (!isInertia)
        {
            return VerifyOutcome.Skip("Root route '/' did not return an X-Inertia response; skipping Inertia protocol check.");
        }

        List<string> failures = [];
        context.Evidence.Add("statusCode", (int)response.StatusCode);

        bool hasVaryInertia = response.Headers.Vary.Any(static value =>
            string.Equals(value, "X-Inertia", StringComparison.OrdinalIgnoreCase));

        if (!hasVaryInertia)
        {
            failures.Add("Missing 'Vary: X-Inertia' response header.");
        }

        string body = await response.Content.ReadAsStringAsync(cancellationToken);
        try
        {
            using JsonDocument document = JsonDocument.Parse(body);
            JsonElement root = document.RootElement;

            string[] requiredProperties = ["component", "props", "url", "version"];
            foreach (string property in requiredProperties)
            {
                if (!root.TryGetProperty(property, out _))
                {
                    failures.Add($"Inertia JSON payload is missing required property '{property}'.");
                }
            }

            if (root.TryGetProperty("component", out JsonElement componentProp))
            {
                context.Evidence.Add("component", componentProp.GetString() ?? string.Empty);
            }
        }
        catch (JsonException ex)
        {
            failures.Add($"Inertia response body is not valid JSON: {ex.Message}");
        }

        return failures.Count == 0
            ? VerifyOutcome.Pass("Inertia v3 protocol headers and JSON page payload verified on '/'.")
            : VerifyOutcome.Fail(string.Join(" ", failures));
    }
}
