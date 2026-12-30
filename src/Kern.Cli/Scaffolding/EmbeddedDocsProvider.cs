using System.Reflection;
using System.Text;

namespace Kern.Cli.Scaffolding;

/// <summary>
/// Loads version-matched Kern framework documentation embedded in the CLI assembly.
/// </summary>
internal static class EmbeddedDocsProvider
{
    private const string _prefix = "Kern.Cli.EmbeddedDocs.";

    public static IReadOnlyDictionary<string, string> LoadAll()
    {
        Assembly assembly = typeof(EmbeddedDocsProvider).Assembly;
        Dictionary<string, string> docs = new(StringComparer.Ordinal);

        foreach (string resourceName in assembly.GetManifestResourceNames())
        {
            if (!resourceName.StartsWith(_prefix, StringComparison.Ordinal) ||
                !resourceName.EndsWith(".md", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            using Stream stream = assembly.GetManifestResourceStream(resourceName)
                ?? throw new InvalidOperationException($"Unable to open embedded documentation resource '{resourceName}'.");
            using StreamReader reader = new(stream, Encoding.UTF8);

            string fileName = resourceName[_prefix.Length..];
            string relativePath = $"docs/kern/{fileName}";
            if (!docs.TryAdd(relativePath, reader.ReadToEnd()))
            {
                throw new InvalidOperationException($"Duplicate embedded documentation path '{relativePath}'.");
            }
        }

        if (docs.Count == 0)
        {
            throw new InvalidOperationException(
                $"No embedded documentation guides were found under resource prefix '{_prefix}'.");
        }

        return docs;
    }
}
