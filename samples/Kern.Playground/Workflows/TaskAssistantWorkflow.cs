using Kern.Jobs.Workflows;

namespace Kern.Playground.Workflows;

public sealed record TaskAssistantWorkflow(string Prompt) : IKernWorkflow;
