using System.Collections.Frozen;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Kern.Verify.Specs;

public static class VerifySpecLoader
{
    public const string FilePattern = "*.verify.json";

    private static readonly FrozenSet<string> _supportedStepTypes = FrozenSet.ToFrozenSet(
        ["http", "inertia", "cli", "browser"],
        StringComparer.OrdinalIgnoreCase);

    private static readonly JsonSerializerOptions _serializerOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = false,
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
        ReadCommentHandling = JsonCommentHandling.Skip,
        AllowTrailingCommas = true,
    };

    public static (IReadOnlyList<LoadedVerifySpec> Specs, IReadOnlyList<string> Errors) LoadAll(
        IEnumerable<string> directories,
        IEnumerable<string> files)
    {
        ArgumentNullException.ThrowIfNull(directories);
        ArgumentNullException.ThrowIfNull(files);

        List<string> resolvedFiles = [];
        List<string> errors = [];
        HashSet<string> seenPaths = new(StringComparer.OrdinalIgnoreCase);

        foreach (string directory in directories)
        {
            if (string.IsNullOrWhiteSpace(directory))
            {
                errors.Add("KernVerifyOptions.SpecDirectories must not contain blank entries.");
                continue;
            }

            if (!Directory.Exists(directory))
            {
                errors.Add($"Verification spec directory '{directory}' does not exist.");
                continue;
            }

            string[] found = Directory.GetFiles(directory, FilePattern, SearchOption.AllDirectories);
            Array.Sort(found, StringComparer.OrdinalIgnoreCase);
            foreach (string path in found)
            {
                string fullPath = Path.GetFullPath(path);
                if (seenPaths.Add(fullPath))
                {
                    resolvedFiles.Add(fullPath);
                }
            }
        }

        foreach (string file in files)
        {
            if (string.IsNullOrWhiteSpace(file))
            {
                errors.Add("KernVerifyOptions.SpecFiles must not contain blank entries.");
                continue;
            }

            if (!File.Exists(file))
            {
                errors.Add($"Verification spec file '{file}' does not exist.");
                continue;
            }

            string fullPath = Path.GetFullPath(file);
            if (seenPaths.Add(fullPath))
            {
                resolvedFiles.Add(fullPath);
            }
        }

        List<LoadedVerifySpec> specs = [];
        foreach (string filePath in resolvedFiles)
        {
            (VerifySpecDocument? doc, IReadOnlyList<string> fileErrors) = LoadFile(filePath);
            errors.AddRange(fileErrors);
            if (doc is not null)
            {
                specs.Add(new LoadedVerifySpec(filePath, doc));
            }
        }

        return (specs, errors);
    }

    public static (VerifySpecDocument? Document, IReadOnlyList<string> Errors) LoadFile(string filePath)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(filePath);

        List<string> errors = [];
        string json;
        try
        {
            json = File.ReadAllText(filePath);
        }
        catch (IOException ex)
        {
            errors.Add($"Failed to read spec file '{filePath}': {ex.Message}");
            return (null, errors);
        }

        VerifySpecDocument? doc;
        try
        {
            doc = JsonSerializer.Deserialize<VerifySpecDocument>(json, _serializerOptions);
        }
        catch (JsonException ex)
        {
            errors.Add($"Invalid spec JSON in '{filePath}': {ex.Message}");
            return (null, errors);
        }

        if (doc is null)
        {
            errors.Add($"Spec file '{filePath}' deserialized to null.");
            return (null, errors);
        }

        ValidateDocument(filePath, doc, errors);
        return (errors.Count == 0 ? doc : null, errors);
    }

    private static void ValidateDocument(string filePath, VerifySpecDocument doc, List<string> errors)
    {
        if (string.IsNullOrWhiteSpace(doc.Feature))
        {
            errors.Add($"Spec '{filePath}' is missing required 'feature'.");
        }

        if (string.IsNullOrWhiteSpace(doc.Name))
        {
            errors.Add($"Spec '{filePath}' is missing required 'name'.");
        }

        if (string.IsNullOrWhiteSpace(doc.Description))
        {
            errors.Add($"Spec '{filePath}' is missing required 'description'.");
        }

        if (doc.Steps is null || doc.Steps.Count == 0)
        {
            errors.Add($"Spec '{filePath}' must define at least one step.");
            return;
        }

        for (int index = 0; index < doc.Steps.Count; index++)
        {
            VerifySpecStep? step = doc.Steps[index];
            if (step is null)
            {
                errors.Add($"Spec '{filePath}' step[{index}] must not be null.");
                continue;
            }

            if (string.IsNullOrWhiteSpace(step.Type) || !_supportedStepTypes.Contains(step.Type))
            {
                string supported = string.Join(", ", _supportedStepTypes.Order(StringComparer.Ordinal));
                errors.Add($"Spec '{filePath}' step[{index}] has unsupported type '{step.Type}'. Supported types: {supported}.");
                continue;
            }

            if (step.Type.Equals("http", StringComparison.OrdinalIgnoreCase)
                || step.Type.Equals("inertia", StringComparison.OrdinalIgnoreCase))
            {
                if (string.IsNullOrWhiteSpace(step.Path) || !step.Path.StartsWith('/', StringComparison.Ordinal))
                {
                    errors.Add($"Spec '{filePath}' step[{index}] requires 'path' starting with '/'.");
                }

                if (step.ExpectStatus is < 100 or > 599)
                {
                    errors.Add($"Spec '{filePath}' step[{index}] has invalid 'expectStatus' {step.ExpectStatus}.");
                }
            }
            else if (step.Type.Equals("cli", StringComparison.OrdinalIgnoreCase))
            {
                if (string.IsNullOrWhiteSpace(step.Command))
                {
                    errors.Add($"Spec '{filePath}' step[{index}] of type 'cli' requires 'command'.");
                }
            }
            else if (step.Type.Equals("browser", StringComparison.OrdinalIgnoreCase))
            {
                if (string.IsNullOrWhiteSpace(step.Path) || !step.Path.StartsWith('/', StringComparison.Ordinal))
                {
                    errors.Add($"Spec '{filePath}' step[{index}] of type 'browser' requires 'path' starting with '/'.");
                }
            }
        }
    }
}
