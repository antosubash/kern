using Kern.Jobs;

namespace Kern.Playground.Jobs;

public sealed record SummarizeTasksJob(string Reason) : IKernJob;
