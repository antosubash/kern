namespace Kern.Data;

public sealed class KernPostgresOptions
{
    public string ConnectionString { get; set; } = string.Empty;

    public bool EnableDetailedErrors { get; set; }

    public bool EnableSensitiveDataLogging { get; set; }

    public int? CommandTimeoutSeconds { get; set; }

    public int MaxRetryCount { get; set; } = 3;

    public bool CheckPendingMigrations { get; set; } = true;
}
