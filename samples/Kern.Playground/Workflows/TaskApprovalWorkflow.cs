using System.ComponentModel.DataAnnotations;
using Kern.Jobs.Workflows;

namespace Kern.Playground.Workflows;

public sealed record TaskApprovalWorkflow(int TaskId, string TaskTitle) : IKernWorkflow;

public sealed record TaskApprovalSubmission(int TaskId, string TaskTitle, string Status);

public sealed record TaskApprovalDecision(
    [param: Required] bool Approved,
    [param: StringLength(200)] string? Note = null);
