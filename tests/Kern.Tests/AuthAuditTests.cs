using Kern.Auth;
using Kern.Core;
using Kern.Core.Audit;
using Kern.Data.Audit;
using Microsoft.AspNetCore.Builder;
using Microsoft.Extensions.DependencyInjection;

namespace Kern.Tests;

public sealed class AuthAuditTests
{
    [Fact]
    public async Task AuthManagers_AutomaticallyRecordRedactedSecurityAuditEvents_WithoutLeakingTokens()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        KernOptions options = new() { EnableStaticAssets = false };
        options.Packages.Add(new KernAuditPackage());
        options.Packages.Add(new KernAuthPackage());

        await using WebApplication app = KernApp.Build([], options);
        IKernApiTokenManager tokenManager = app.Services.GetRequiredService<IKernApiTokenManager>();
        IKernAuditLog auditLog = app.Services.GetRequiredService<IKernAuditLog>();

        IssuedApiToken issued = await tokenManager.CreateTokenAsync(
            userId: "user-42",
            name: "CI Deploy",
            scopes: ["tasks:read"],
            cancellationToken: ct);
        Assert.True(await tokenManager.RevokeTokenAsync(issued.Token.TokenId, ct));

        IReadOnlyList<AuditEvent> events = await auditLog.QueryAsync(new AuditQuery { Limit = 20 }, ct);
        Assert.Contains(events, static e => e.Action == "auth.api_token.create");
        Assert.Contains(events, static e => e.Action == "auth.api_token.revoke");

        // Plaintext API token MUST NEVER appear in any audit event metadata or resource field (Rule 14).
        foreach (AuditEvent ev in events)
        {
            foreach (KeyValuePair<string, string> meta in ev.Metadata)
            {
                Assert.DoesNotContain(issued.PlaintextToken, meta.Value, StringComparison.Ordinal);
            }

            Assert.DoesNotContain(issued.PlaintextToken, ev.ResourceIdHash ?? string.Empty, StringComparison.Ordinal);
        }
    }
}
