using System.Text.Json;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Diagnostics.HealthChecks;

namespace Kern.Core.Health;

/// <summary>
/// Writes a deterministic, redacted JSON payload for the readiness endpoint without exposing
/// raw exception instances, stack traces, connection strings, tokens, or emails (Rule 14).
/// </summary>
public static class KernReadinessResponseWriter
{
    public static async Task WriteAsync(HttpContext context, HealthReport report)
    {
        ArgumentNullException.ThrowIfNull(context);
        ArgumentNullException.ThrowIfNull(report);

        context.Response.ContentType = "application/json; charset=utf-8";
        context.Response.Headers.CacheControl = "no-store, no-cache";

        await using MemoryStream buffer = new();
        using (Utf8JsonWriter writer = new(buffer))
        {
            writer.WriteStartObject();
            writer.WriteString("status", report.Status.ToString());
            writer.WriteStartArray("checks");

            foreach (KeyValuePair<string, HealthReportEntry> entry in report.Entries
                .OrderBy(static pair => pair.Key, StringComparer.OrdinalIgnoreCase))
            {
                string redactedName = KernDoctorRedactor.Redact(entry.Key, maxLength: 120);
                string redactedDescription = KernDoctorRedactor.Redact(entry.Value.Description);

                writer.WriteStartObject();
                writer.WriteString("name", redactedName);
                writer.WriteString("status", entry.Value.Status.ToString());
                writer.WriteString("description", redactedDescription);
                writer.WriteNumber("durationMs", Math.Round(entry.Value.Duration.TotalMilliseconds, 2));
                writer.WriteEndObject();
            }

            writer.WriteEndArray();
            writer.WriteEndObject();
        }

        buffer.Position = 0;
        await buffer.CopyToAsync(context.Response.Body, context.RequestAborted);
    }
}
