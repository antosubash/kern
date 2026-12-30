namespace Kern.Jobs.Scheduling;

public sealed class KernScheduleOptions
{
    public string TimeZone { get; set; } = "UTC";

    public string? Queue { get; set; }
}
