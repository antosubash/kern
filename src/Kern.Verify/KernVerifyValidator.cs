using System.Text.RegularExpressions;
using Kern.Core;

namespace Kern.Verify;

public static partial class KernVerifyValidator
{
    public static void Validate(KernVerifyOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);

        IReadOnlyList<string> errors = CollectErrors(options);
        if (errors.Count > 0)
        {
            throw new KernStartupException(errors);
        }
    }

    public static IReadOnlyList<string> CollectErrors(KernVerifyOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);

        List<string> errors = [];
        HashSet<string> verifierNames = new(StringComparer.OrdinalIgnoreCase);

        for (int index = 0; index < options.Verifiers.Count; index++)
        {
            IKernVerifier? verifier = options.Verifiers[index];
            if (verifier is null)
            {
                errors.Add($"KernVerifyOptions.Verifiers[{index}] must not be null.");
                continue;
            }

            if (string.IsNullOrWhiteSpace(verifier.Feature) || !IdentifierRegex().IsMatch(verifier.Feature))
            {
                errors.Add(
                    $"Verifier '{verifier.Name}' has invalid feature '{verifier.Feature}'. Expected lowercase letters, digits, '-', '_', or ':'.");
            }

            if (string.IsNullOrWhiteSpace(verifier.Name) || !IdentifierRegex().IsMatch(verifier.Name))
            {
                errors.Add(
                    $"Verifier at index {index} has invalid name '{verifier.Name}'. Expected lowercase letters, digits, '-', '_', or ':'.");
            }
            else if (!verifierNames.Add(verifier.Name))
            {
                errors.Add($"Duplicate verifier name '{verifier.Name}'.");
            }

            if (string.IsNullOrWhiteSpace(verifier.Description))
            {
                errors.Add($"Verifier '{verifier.Name}' must provide a non-empty Description.");
            }
        }

        if (options.SpecDirectories.Count > 0 || options.SpecFiles.Count > 0)
        {
            (IReadOnlyList<Specs.LoadedVerifySpec> specs, IReadOnlyList<string> specErrors) =
                Specs.VerifySpecLoader.LoadAll(options.SpecDirectories, options.SpecFiles);
            errors.AddRange(specErrors);

            foreach (Specs.LoadedVerifySpec spec in specs)
            {
                if (!IdentifierRegex().IsMatch(spec.Document.Feature))
                {
                    errors.Add(
                        $"Spec '{spec.SourcePath}' has invalid feature '{spec.Document.Feature}'. Expected lowercase letters, digits, '-', '_', or ':'.");
                }

                if (!IdentifierRegex().IsMatch(spec.Document.Name))
                {
                    errors.Add(
                        $"Spec '{spec.SourcePath}' has invalid name '{spec.Document.Name}'. Expected lowercase letters, digits, '-', '_', or ':'.");
                }
                else if (!verifierNames.Add(spec.Document.Name))
                {
                    errors.Add($"Duplicate verifier name '{spec.Document.Name}' (from spec '{spec.SourcePath}').");
                }
            }
        }

        ValidateAuthMatrix(options.AuthMatrix, errors);
        return errors;
    }

    private static void ValidateAuthMatrix(KernAuthMatrixOptions matrix, List<string> errors)
    {
        if (!matrix.Enabled)
        {
            return;
        }

        if (string.IsNullOrWhiteSpace(matrix.LoginPath) || !matrix.LoginPath.StartsWith('/', StringComparison.Ordinal))
        {
            errors.Add("AuthMatrix.LoginPath must start with '/'.");
        }

        if (string.IsNullOrWhiteSpace(matrix.ApiPrefix) || !matrix.ApiPrefix.StartsWith('/', StringComparison.Ordinal))
        {
            errors.Add("AuthMatrix.ApiPrefix must start with '/'.");
        }

        HashSet<string> personaNames = new(StringComparer.OrdinalIgnoreCase)
        {
            VerifyPersona.AnonymousName,
        };

        for (int index = 0; index < matrix.Personas.Count; index++)
        {
            VerifyPersona? persona = matrix.Personas[index];
            if (persona is null)
            {
                errors.Add($"AuthMatrix.Personas[{index}] must not be null.");
                continue;
            }

            if (string.IsNullOrWhiteSpace(persona.Name))
            {
                errors.Add($"AuthMatrix.Personas[{index}].Name must not be empty.");
                continue;
            }

            bool isAnonymousName = string.Equals(persona.Name, VerifyPersona.AnonymousName, StringComparison.OrdinalIgnoreCase);
            if (!isAnonymousName && !personaNames.Add(persona.Name))
            {
                errors.Add($"Duplicate AuthMatrix persona '{persona.Name}'.");
            }

            if (!persona.IsAnonymous && string.IsNullOrWhiteSpace(persona.UserId))
            {
                errors.Add($"AuthMatrix persona '{persona.Name}' must set UserId (or mark IsAnonymous = true).");
            }
        }

        HashSet<string> ruleKeys = new(StringComparer.OrdinalIgnoreCase);
        for (int index = 0; index < matrix.Rules.Count; index++)
        {
            AuthMatrixRule? rule = matrix.Rules[index];
            if (rule is null)
            {
                errors.Add($"AuthMatrix.Rules[{index}] must not be null.");
                continue;
            }

            if (string.IsNullOrWhiteSpace(rule.Method))
            {
                errors.Add($"AuthMatrix.Rules[{index}].Method must not be empty.");
            }

            if (string.IsNullOrWhiteSpace(rule.Pattern) || !rule.Pattern.StartsWith('/', StringComparison.Ordinal))
            {
                errors.Add($"AuthMatrix.Rules[{index}].Pattern ('{rule.Pattern}') must start with '/'.");
            }

            string key = $"{rule.Method.Trim().ToUpperInvariant()} {rule.Pattern.Trim()}";
            if (!ruleKeys.Add(key))
            {
                errors.Add($"Duplicate AuthMatrix rule for '{key}'.");
            }

            if (rule.AllowAnonymous && (rule.AllowedRoles.Count > 0 || rule.AllowedPersonas.Count > 0))
            {
                errors.Add($"AuthMatrix rule '{key}' cannot combine AllowAnonymous with AllowedRoles or AllowedPersonas.");
            }

            foreach (string personaName in rule.AllowedPersonas)
            {
                if (!personaNames.Contains(personaName))
                {
                    errors.Add($"AuthMatrix rule '{key}' references unknown persona '{personaName}'.");
                }
            }

            foreach ((string personaName, int statusCode) in rule.PersonaExpectedStatuses)
            {
                if (!personaNames.Contains(personaName))
                {
                    errors.Add($"AuthMatrix rule '{key}' status override references unknown persona '{personaName}'.");
                }

                if (statusCode < 100 || statusCode > 599)
                {
                    errors.Add($"AuthMatrix rule '{key}' has invalid HTTP status override {statusCode} for persona '{personaName}'.");
                }
            }

            if (rule.ExpectedAllowedStatus is < 100 or > 599)
            {
                errors.Add($"AuthMatrix rule '{key}' has invalid ExpectedAllowedStatus {rule.ExpectedAllowedStatus}.");
            }
        }

        ValidateResourceRules(matrix.ResourceRules, personaNames, errors);
    }

    private static void ValidateResourceRules(
        IList<ResourceAuthMatrixRule> resourceRules,
        HashSet<string> personaNames,
        List<string> errors)
    {
        HashSet<string> seen = new(StringComparer.OrdinalIgnoreCase);

        for (int index = 0; index < resourceRules.Count; index++)
        {
            ResourceAuthMatrixRule? rule = resourceRules[index];
            if (rule is null)
            {
                errors.Add($"AuthMatrix.ResourceRules[{index}] must not be null.");
                continue;
            }

            if (string.IsNullOrWhiteSpace(rule.Resource) || rule.Resource.Length > 128 || rule.Resource.Any(char.IsControl))
            {
                errors.Add($"AuthMatrix.ResourceRules[{index}].Resource must be non-blank, <= 128 characters, and contain no control characters.");
            }

            if (string.IsNullOrWhiteSpace(rule.Action) || rule.Action.Length > 128 || rule.Action.Any(char.IsControl))
            {
                errors.Add($"AuthMatrix.ResourceRules[{index}].Action must be non-blank, <= 128 characters, and contain no control characters.");
            }

            if (!Kern.Core.Authorization.KernAuthorizationValidation.TryValidatePolicyName(rule.Policy, out string? policyError))
            {
                errors.Add($"AuthMatrix.ResourceRules[{index}].Policy: {policyError}");
            }

            if (rule.ResourceFactory is null)
            {
                errors.Add($"AuthMatrix.ResourceRules[{index}].ResourceFactory must not be null.");
            }

            string pairKey = $"{rule.Resource.Trim()}|{rule.Action.Trim()}";
            if (!string.IsNullOrWhiteSpace(rule.Resource) && !string.IsNullOrWhiteSpace(rule.Action) && !seen.Add(pairKey))
            {
                errors.Add($"Duplicate AuthMatrix resource rule for '{rule.Resource}' action '{rule.Action}'.");
            }

            foreach (string personaName in rule.PersonaExpectations.Keys)
            {
                if (string.IsNullOrWhiteSpace(personaName) || !personaNames.Contains(personaName))
                {
                    errors.Add($"AuthMatrix resource rule '{rule.Resource}' [{rule.Action}] references unknown persona '{personaName}'.");
                }
            }
        }
    }

    [GeneratedRegex(@"^[a-z0-9][a-z0-9._:-]*\z", RegexOptions.CultureInvariant)]
    private static partial Regex IdentifierRegex();
}
