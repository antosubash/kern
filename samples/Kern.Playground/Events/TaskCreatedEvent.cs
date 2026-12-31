using Kern.Core.Events;

namespace Kern.Playground.Events;

public sealed record TaskCreatedEvent(int TaskId, string Title) : IKernEvent;
