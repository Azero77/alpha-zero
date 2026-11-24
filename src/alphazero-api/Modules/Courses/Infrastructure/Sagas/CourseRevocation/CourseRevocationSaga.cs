using AlphaZero.Modules.Courses.Application.Enrollments.Commands.RevokeCourseAccess;
using AlphaZero.Modules.Courses.IntegrationEvents;
using AlphaZero.Shared.Domain;
using MassTransit;
using Microsoft.Extensions.Logging;

namespace AlphaZero.Modules.Courses.Infrastructure.Sagas.CourseRevocation;

public class CourseRevocationSaga : MassTransitStateMachine<CourseRevocationState>
{
    private readonly ILogger<CourseRevocationSaga> _logger;

    public CourseRevocationSaga(ILogger<CourseRevocationSaga> logger)
    {
        _logger = logger;

        InstanceState(x => x.CurrentState);

        // design.md §8 / requirement.md §6.2: Payments never sends Courses commands directly;
        // both origins' events are mapped by thin Courses consumers onto this one command.
        // Keeping it as the saga's single start seam avoids two independent revocation flows
        // and a new Courses-owned bus event. Correlating on the cause's audit reference makes
        // redelivery of the same cause a successful no-op.
        Event(() => RevocationRequested, x => x.CorrelateById(context => context.Message.Cause.AuditReference));
        Event(() => EnrollmentRevoked, x => x.CorrelateById(context => context.Message.CorrelationId));
        Event(() => RoleRemoved, x => x.CorrelateById(context => context.Message.CorrelationId));

        Initially(
            When(RevocationRequested)
                .Then(context =>
                {
                    var msg = context.Message;
                    context.Saga.TenantId = msg.TenantId;
                    context.Saga.SourceType = msg.SourceType;
                    context.Saga.SourceId = msg.SourceId;
                    context.Saga.UserId = msg.UserId;
                    context.Saga.ResourceArn = msg.TargetResourceArn;
                    context.Saga.CauseType = msg.Cause.CauseType;
                    context.Saga.CauseId = msg.Cause.CauseId;
                    context.Saga.AuditReference = msg.Cause.AuditReference;
                    context.Saga.CreatedAt = DateTime.UtcNow;

                    _logger.LogWarning(
                        "Course Revocation Saga Started for {SourceType} {SourceId}, User {UserId}, Cause {CauseType}",
                        msg.SourceType, msg.SourceId, msg.UserId, msg.Cause.CauseType);
                })
                .TransitionTo(RevokingEnrollment)
                .Send(context => new RevokeStudentEnrollmentFromSagaCommand(
                    context.Saga.CorrelationId,
                    context.Saga.UserId,
                    ExtractCourseId(context.Saga.ResourceArn)))
        );

        During(RevokingEnrollment,
            When(EnrollmentRevoked)
                .Then(context =>
                {
                    context.Saga.RevokedAt = DateTime.UtcNow;
                    _logger.LogInformation("Enrollment for User {UserId} Revoked. Proceeding to remove Authorization.", context.Saga.UserId);
                })
                .TransitionTo(RemovingAuthorization)
                .Send(context => new RemoveStudentRoleFromSagaCommand(
                    context.Saga.CorrelationId,
                    context.Saga.UserId,
                    ResourceArn.Create(context.Saga.ResourceArn).Value))
        );

        During(RemovingAuthorization,
            When(RoleRemoved)
                .Then(context =>
                {
                    context.Saga.UnauthorizedAt = DateTime.UtcNow;
                    _logger.LogInformation("Authorization removal completed for User {UserId}. Revocation Saga Finalized.", context.Saga.UserId);
                })
                .Finalize(),

            When(StudentRoleRemovalFailed)
                .Then(context =>
                {
                    context.Saga.FailureReason = context.Message.Reason;
                    _logger.LogCritical("CRITICAL: Failed to remove Identity permissions for User {UserId} during revocation. Manual intervention required.", context.Saga.UserId);
                })
                .TransitionTo(Failed)
        );

        During(RevokingEnrollment,
            When(StudentEnrollmentRevocationFailed)
                .Then(context =>
                {
                    context.Saga.FailureReason = context.Message.Reason;
                    _logger.LogCritical("CRITICAL: Failed to deactivate enrollment for User {UserId} during revocation. Manual intervention required.", context.Saga.UserId);
                })
                .TransitionTo(Failed)
        );
    }

    private static Guid ExtractCourseId(string arnString)
    {
        if (string.IsNullOrWhiteSpace(arnString))
            return Guid.Empty;

        var arn = ResourceArn.Create(arnString);
        return arn.IsError ? Guid.Empty : arn.Value.ExtractCourseId() ?? Guid.Empty;
    }

    public State RevokingEnrollment { get; private set; } = null!;
    public State RemovingAuthorization { get; private set; } = null!;
    public State Failed { get; private set; } = null!;

    public Event<RevokeCourseAccessCommand> RevocationRequested { get; private set; } = null!;
    public Event<StudentEnrollmentRevokedFromSagaEvent> EnrollmentRevoked { get; private set; } = null!;
    public Event<StudentRoleRemovedFromSagaEvent> RoleRemoved { get; private set; } = null!;
    public Event<StudentEnrollmentRevocationFailedEvent> StudentEnrollmentRevocationFailed { get; private set; } = null!;
    public Event<StudentRoleRemovalFailedEvent> StudentRoleRemovalFailed { get; private set; } = null!;
}
