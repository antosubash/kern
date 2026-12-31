using Kern.Playground.Authorization;
using Kern.Playground.Models;
using Kern.Verify;

namespace Kern.Playground.Verify;

public static class TaskAuthMatrixVerification
{
    public static void Configure(KernAuthMatrixOptions matrix)
    {
        ArgumentNullException.ThrowIfNull(matrix);

        matrix.AddResourcePolicy(
            resource: "task:owned-by-member",
            action: "edit",
            policy: TaskPolicies.Edit,
            resourceFactory: static (_, _) => Task.FromResult<object?>(
                new TaskItem(1, "Owned task", string.Empty, false, DateTimeOffset.UnixEpoch, "verify-member")),
            expectations: static expect =>
            {
                expect[VerifyPersona.AnonymousName] = false;
                expect["member"] = true;
                expect["other-member"] = false;
                expect["admin"] = true;
            });

        matrix.AddResourcePolicy(
            resource: "task:owned-by-member",
            action: "delete",
            policy: TaskPolicies.Delete,
            resourceFactory: static (_, _) => Task.FromResult<object?>(
                new TaskItem(1, "Owned task", string.Empty, false, DateTimeOffset.UnixEpoch, "verify-member")),
            expectations: static expect =>
            {
                expect[VerifyPersona.AnonymousName] = false;
                expect["member"] = true;
                expect["other-member"] = false;
                expect["admin"] = true;
            });

        matrix.AddResourcePolicy(
            resource: "task:unowned",
            action: "edit",
            policy: TaskPolicies.Edit,
            resourceFactory: static (_, _) => Task.FromResult<object?>(
                new TaskItem(2, "Unowned task", string.Empty, false, DateTimeOffset.UnixEpoch, OwnerId: null)),
            expectations: static expect =>
            {
                expect[VerifyPersona.AnonymousName] = false;
                expect["member"] = false;
                expect["other-member"] = false;
                expect["admin"] = true;
            });

        matrix.AddResourcePolicy(
            resource: "task:unowned",
            action: "delete",
            policy: TaskPolicies.Delete,
            resourceFactory: static (_, _) => Task.FromResult<object?>(
                new TaskItem(2, "Unowned task", string.Empty, false, DateTimeOffset.UnixEpoch, OwnerId: null)),
            expectations: static expect =>
            {
                expect[VerifyPersona.AnonymousName] = false;
                expect["member"] = false;
                expect["other-member"] = false;
                expect["admin"] = true;
            });
    }
}
