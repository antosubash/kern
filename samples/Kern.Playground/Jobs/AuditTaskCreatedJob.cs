using Kern.Jobs;

namespace Kern.Playground.Jobs;

public sealed record AuditTaskCreatedJob(int TaskId, string Title) : IKernJob;
