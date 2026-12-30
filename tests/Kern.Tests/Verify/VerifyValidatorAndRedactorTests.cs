using Kern.Core;
using Kern.Verify;

namespace Kern.Tests.Verify;

public sealed class VerifyValidatorAndRedactorTests
{
    [Fact]
    public void ValidateAggregatesAllVerifierAndAuthMatrixErrorsAtOnce()
    {
        KernVerifyOptions options = new();
        options.AddCheck("INVALID FEATURE", "bad name", "", static (_, _) => Task.FromResult(VerifyOutcome.Pass("ok")));
        options.AddCheck("tasks", "dup-check", "First", static (_, _) => Task.FromResult(VerifyOutcome.Pass("ok")));
        options.AddCheck("tasks", "dup-check", "Second", static (_, _) => Task.FromResult(VerifyOutcome.Pass("ok")));

        options.ConfigureAuthMatrix(static matrix =>
        {
            matrix.LoginPath = "login-without-slash";
            matrix.ApiPrefix = "api-without-slash";
            matrix.AddPersona("member"); // missing UserId
            matrix.AddPersona("member", static p => p.UserId = "u1"); // duplicate name
            matrix.Rules.Add(new AuthMatrixRule
            {
                Method = "GET",
                Pattern = "missing-slash",
                AllowAnonymous = true,
                ExpectedAllowedStatus = 999,
            });
            matrix.Rules[^1].AllowedRoles.Add("Admin");
            matrix.Rules[^1].AllowedPersonas.Add("ghost");
        });

        KernStartupException ex = Assert.Throws<KernStartupException>(() => KernVerifyValidator.Validate(options));

        Assert.Contains(ex.Errors, static e => e.Contains("invalid feature", StringComparison.OrdinalIgnoreCase));
        Assert.Contains(ex.Errors, static e => e.Contains("Duplicate verifier name 'dup-check'", StringComparison.Ordinal));
        Assert.Contains(ex.Errors, static e => e.Contains("AuthMatrix.LoginPath", StringComparison.Ordinal));
        Assert.Contains(ex.Errors, static e => e.Contains("AuthMatrix.ApiPrefix", StringComparison.Ordinal));
        Assert.Contains(ex.Errors, static e => e.Contains("Duplicate AuthMatrix persona 'member'", StringComparison.Ordinal));
        Assert.Contains(ex.Errors, static e => e.Contains("unknown persona 'ghost'", StringComparison.Ordinal));
        Assert.Contains(ex.Errors, static e => e.Contains("cannot combine AllowAnonymous", StringComparison.Ordinal));
        Assert.Contains(ex.Errors, static e => e.Contains("ExpectedAllowedStatus", StringComparison.Ordinal));
    }

    [Fact]
    public void SecretRedactorRedactsSensitiveKeysConnectionStringsAndTokens()
    {
        Assert.Equal(VerifySecretRedactor.RedactedPlaceholder, VerifySecretRedactor.RedactValue("Authorization", "Bearer abc123"));
        Assert.Equal(VerifySecretRedactor.RedactedPlaceholder, VerifySecretRedactor.RedactValue("Set-Cookie", "kern_session=xyz"));
        Assert.Equal(VerifySecretRedactor.RedactedPlaceholder, VerifySecretRedactor.RedactValue("api_key", "sk-live-secret"));

        string connString = "Host=127.0.0.1;Username=kern;Password=super-secret-pass;Database=kern";
        string redactedConn = VerifySecretRedactor.RedactText(connString);
        Assert.DoesNotContain("super-secret-pass", redactedConn, StringComparison.Ordinal);
        Assert.Contains($"Password={VerifySecretRedactor.RedactedPlaceholder}", redactedConn, StringComparison.Ordinal);

        string bearerText = "Failed with Authorization: Bearer eyJhbGciOiJIUzI1NiJ9.payload.sig";
        string redactedBearer = VerifySecretRedactor.RedactText(bearerText);
        Assert.DoesNotContain("eyJhbGciOiJIUzI1NiJ9", redactedBearer, StringComparison.Ordinal);
        Assert.Contains($"Bearer {VerifySecretRedactor.RedactedPlaceholder}", redactedBearer, StringComparison.Ordinal);

        string uriText = "Connected to postgres://kern:my-secret@db.internal:5432/app";
        string redactedUri = VerifySecretRedactor.RedactText(uriText);
        Assert.DoesNotContain("my-secret", redactedUri, StringComparison.Ordinal);
        Assert.Contains($"postgres://kern:{VerifySecretRedactor.RedactedPlaceholder}@db.internal:5432/app", redactedUri, StringComparison.Ordinal);
    }
}
