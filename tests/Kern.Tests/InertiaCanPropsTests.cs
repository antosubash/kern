using System.Collections.Immutable;
using System.Globalization;
using System.Net;
using System.Security.Claims;
using System.Text.Json;
using Kern.Auth;
using Kern.Core;
using Kern.Core.Authorization;
using Kern.Inertia;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.TestHost;
using Microsoft.CodeAnalysis;
using Microsoft.Extensions.DependencyInjection;

namespace Kern.Tests;

public sealed class InertiaCanPropsTests
{
    [Fact]
    public async Task InertiaCan_EvaluatesSingleAndMapPoliciesWithoutLeakingPolicyNames()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        KernOptions options = new()
        {
            AppName = "Inertia Can Test",
            EnableRazorComponents = false,
            EnableStaticAssets = false,
            ConfigureBuilder = static builder => builder.WebHost.UseTestServer(),
            ConfigureServices = static services =>
            {
                services.AddKernResourcePolicy<DocResource>(
                    "secret.internal.edit-policy",
                    static (ctx, doc) => string.Equals(
                        ctx.User.FindFirstValue(ClaimTypes.NameIdentifier),
                        doc.OwnerId,
                        StringComparison.Ordinal));
                services.AddKernResourcePolicy<DocResource>(
                    "secret.internal.delete-policy",
                    static (ctx, doc) => ctx.User.IsInRole("Admin"));
            },
        };
        options.Packages.Add(new KernAuthPackage());
        options.Packages.Add(new KernInertiaPackage(static inertia => inertia.UseVite = false));
        options.Routes.Web = static web =>
        {
            web.MapGet("/doc", static () =>
            {
                DocResource doc = new("owner-1");
                return Kern.Inertia.Inertia.Render(
                    "Doc",
                    new InertiaProps
                    {
                        ["canEdit"] = Kern.Inertia.Inertia.Can("secret.internal.edit-policy", doc),
                        ["can"] = Kern.Inertia.Inertia.Can(doc, new Dictionary<string, string>(StringComparer.Ordinal)
                        {
                            ["edit"] = "secret.internal.edit-policy",
                            ["delete"] = "secret.internal.delete-policy",
                        }),
                        ["nullResourceCan"] = Kern.Inertia.Inertia.Can(static _ => null, new Dictionary<string, string>(StringComparer.Ordinal)
                        {
                            ["edit"] = "secret.internal.edit-policy",
                        }),
                        ["nullSingleCan"] = Kern.Inertia.Inertia.Can("secret.internal.edit-policy", static _ => null),
                    });
            });
        };

        await using WebApplication app = KernApp.Build([], options);
        await app.StartAsync(ct);

        using HttpClient client = app.GetTestClient();
        using HttpRequestMessage req = new(HttpMethod.Get, new Uri("/doc", UriKind.Relative));
        req.Headers.TryAddWithoutValidation("X-Inertia", "true");

        using HttpResponseMessage response = await client.SendAsync(req, ct);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);

        string json = await response.Content.ReadAsStringAsync(ct);
        Assert.DoesNotContain("secret.internal", json, StringComparison.Ordinal);

        using JsonDocument payload = JsonDocument.Parse(json);
        JsonElement props = payload.RootElement.GetProperty("props");
        Assert.False(props.GetProperty("canEdit").GetBoolean());
        Assert.False(props.GetProperty("can").GetProperty("edit").GetBoolean());
        Assert.False(props.GetProperty("can").GetProperty("delete").GetBoolean());
        Assert.False(props.GetProperty("nullResourceCan").GetProperty("edit").GetBoolean());
        Assert.False(props.GetProperty("nullSingleCan").GetBoolean());

        await app.StopAsync(ct);
    }

    [Fact]
    public void InertiaCan_RejectsBadInputs()
    {
        Assert.Throws<ArgumentException>(() => Kern.Inertia.Inertia.Can("   "));
        Assert.Throws<ArgumentException>(() => Kern.Inertia.Inertia.Can("bad\npolicy"));
        Assert.Throws<ArgumentNullException>(() => Kern.Inertia.Inertia.Can((IDictionary<string, string>)null!));
        Assert.Throws<ArgumentException>(() => Kern.Inertia.Inertia.Can(new Dictionary<string, string>()));
        Assert.Throws<ArgumentNullException>(() => Kern.Inertia.Inertia.Can(resource: null!, new Dictionary<string, string> { ["edit"] = "doc.edit" }));
        Assert.Throws<ArgumentNullException>(() => Kern.Inertia.Inertia.Can("doc.edit", resourceFactory: null!));
        Assert.Throws<ArgumentNullException>(() => Kern.Inertia.Inertia.Can(resourceFactory: null!, new Dictionary<string, string> { ["edit"] = "doc.edit" }));
        Assert.Throws<ArgumentException>(() => Kern.Inertia.Inertia.Can(new Dictionary<string, string> { ["   "] = "doc.edit" }));
        Assert.Throws<ArgumentException>(() => Kern.Inertia.Inertia.Can(new Dictionary<string, string> { ["edit "] = "doc.edit" }));
        Assert.Throws<ArgumentException>(() => Kern.Inertia.Inertia.Can(new Dictionary<string, string> { ["edit\n"] = "doc.edit" }));
        Assert.Throws<ArgumentException>(() => Kern.Inertia.Inertia.Can(new Dictionary<string, string> { ["edit"] = "   " }));

        Dictionary<string, string> tooMany = new(StringComparer.Ordinal);
        for (int i = 0; i < 65; i++)
        {
            tooMany[$"action{i}"] = "doc.edit";
        }

        Assert.Throws<ArgumentException>(() => Kern.Inertia.Inertia.Can(tooMany));
    }

    [Fact]
    public void Generator_MapsKernCanAttributeToClosedStrictTypeScriptObject()
    {
        const string source = """
            using System.Collections.Generic;
            using Kern.Inertia;

            namespace SampleApp;

            [KernProps]
            public sealed record TaskCanPageProps(
                [property: KernCan("create", "edit", "manage-team")] IReadOnlyDictionary<string, bool> Can,
                [property: KernCan("delete")] Dictionary<string, bool>? RowCan,
                IReadOnlyDictionary<string, bool> OpenCan);
            """;

        (ImmutableArray<Diagnostic> diagnostics, _, string generatedSource) = SourceGeneratorTests.RunGenerator(source);

        Assert.Empty(diagnostics);
        Assert.DoesNotContain("any", SourceGeneratorTests.ExtractGeneratedContent(generatedSource), StringComparison.OrdinalIgnoreCase);

        Dictionary<string, string> interfaces = SourceGeneratorTests.ExtractGeneratedInterfaces(generatedSource);
        const string expected = """
            export interface TaskCanPageProps {
              readonly can: { readonly create: boolean; readonly edit: boolean; readonly "manage-team": boolean };
              readonly rowCan: { readonly delete: boolean } | null;
              readonly openCan: Readonly<Record<string, boolean>>;
            }
            """;

        Assert.Equal(
            SourceGeneratorTests.NormalizeLineEndings(expected),
            SourceGeneratorTests.NormalizeLineEndings(interfaces["TaskCanPageProps"]));
    }

    [Theory]
    [InlineData("[property: KernCan()] IReadOnlyDictionary<string, bool> Can", "at least one")]
    [InlineData("[property: KernCan(\"edit\", \"edit\")] IReadOnlyDictionary<string, bool> Can", "duplicate")]
    [InlineData("[property: KernCan(\"   \")] IReadOnlyDictionary<string, bool> Can", "non-blank")]
    [InlineData("[property: KernCan(\"edit\")] IReadOnlyDictionary<string, string> Can", "string-to-bool dictionary")]
    [InlineData("[property: KernCan(\"edit\")] string Can", "string-to-bool dictionary")]
    public void Generator_InvalidKernCanDeclaration_EmitsKern002(string propertyDeclaration, string expectedReason)
    {
        string source = $$"""
            using System.Collections.Generic;
            using Kern.Inertia;

            namespace SampleApp;

            [KernProps]
            public sealed record BrokenCanProps({{propertyDeclaration}});
            """;

        (ImmutableArray<Diagnostic> diagnostics, _, string generatedSource) = SourceGeneratorTests.RunGenerator(source);

        Diagnostic diagnostic = Assert.Single(diagnostics);
        Assert.Equal("KERN002", diagnostic.Id);
        Assert.Equal(DiagnosticSeverity.Error, diagnostic.Severity);
        Assert.Contains(expectedReason, diagnostic.GetMessage(CultureInfo.InvariantCulture), StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("any", SourceGeneratorTests.ExtractGeneratedContent(generatedSource), StringComparison.OrdinalIgnoreCase);
    }

    private sealed record DocResource(string OwnerId);
}
