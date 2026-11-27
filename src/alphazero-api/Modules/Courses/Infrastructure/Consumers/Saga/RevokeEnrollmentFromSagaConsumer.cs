using AlphaZero.Modules.Courses.Application.Enrollments;
using AlphaZero.Modules.Courses.Application.Enrollments.Commands.Deactivate;
using AlphaZero.Modules.Courses.Application.Repositories;
using AlphaZero.Modules.Courses.Domain.Aggregates.Enrollments;
using AlphaZero.Modules.Courses.IntegrationEvents;
using AlphaZero.Shared.Authorization;
using MassTransit;
using Microsoft.Extensions.Logging;

namespace AlphaZero.Modules.Courses.Infrastructure.Consumers.Saga;

public class RevokeEnrollmentFromSagaConsumer(
    ICoursesModule coursesModule,
    IEnrollmentRepository enrollmentRepository,
    ICourseRepository courseRepository,
    ILogger<RevokeEnrollmentFromSagaConsumer> logger) : IConsumer<RevokeEnrollmentFromSagaCommand>
{
    public async Task Consume(ConsumeContext<RevokeEnrollmentFromSagaCommand> context)
    {
        var command = new DeactivateEnrollmentCommand(context.Message.UserId, context.Message.CourseId);

        // Story #10 (§3.5): the saga is an authorized system machine identity in IAM.
        // We pass the SystemServiceAuthorizationContext explicitly to the module dispatch,
        // seeding the child lifetime scope with honest actor credentials (no AsyncLocal).
        var systemContext = SystemServiceAuthorizationContext.Create(
            EnrollmentTransitionActor.RevocationSagaServiceName,
            EnrollmentPermissions.Deactivate);
        var result = await coursesModule.Send(command, systemContext, context.CancellationToken);

        // Source-aware revocation is idempotent: no enrollment (or an already-inactive one)
        // is a successful no-op, not a saga failure.
        if (result.IsError && result.FirstError.Code == "Enrollment.NotFound")
        {
            await context.Publish(new EnrollmentRevokedFromSagaEvent(context.Message.CorrelationId, PrincipalId: null));
            return;
        }

        if (result.IsError)
        {
            logger.LogError("Saga Enrollment Revocation Failed for User {UserId} in Course {CourseId}. Error: {Errors}",
                context.Message.UserId, context.Message.CourseId, string.Join(", ", result.Errors.Select(e => e.Description)));

            await context.Publish(new EnrollmentRevocationFailedEvent(context.Message.CorrelationId, "Enrollment revocation command failed."));
            return;
        }

        var principalId = await ResolvePlanPrincipalIdAsync(context.Message.UserId, context.Message.CourseId, context.CancellationToken);
        await context.Publish(new EnrollmentRevokedFromSagaEvent(context.Message.CorrelationId, principalId));
    }

    private async Task<Guid?> ResolvePlanPrincipalIdAsync(Guid userId, Guid courseId, CancellationToken cancellationToken)
    {
        var enrollment = await enrollmentRepository.GetByStudentAndCourseAsync(userId, courseId, cancellationToken);
        if (enrollment?.CoursePlanId is not Guid planId)
        {
            return null;
        }

        // Look up across ALL plans including soft-removed plans (ADR 0007) and soft-deleted courses.
        var course = await courseRepository.Query(courseId)
            .IgnoreQueryFilters()
            .WithPlans()
            .ExecuteAsync(cancellationToken);

        return course?.CatalogPlans.FirstOrDefault(p => p.Id == planId)?.PrincipalId;
    }
}
