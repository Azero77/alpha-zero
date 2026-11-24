using AlphaZero.Modules.Courses.Domain.Aggregates.Courses;
using Courses.Tests.Integration.Abstractions;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Npgsql;

namespace Courses.Tests.Integration;

public sealed class CoursesMigrationTests(ApiFactory factory) : BaseIntegrationTest(factory)
{
    [Fact]
    public async Task Course_plan_catalog_migration_is_discovered_and_applied()
    {
        await using var connection = new NpgsqlConnection(Factory.DbConnectionString);
        await connection.OpenAsync();
        await using var command = new NpgsqlCommand("""
            SELECT count(*)
            FROM information_schema.columns
            WHERE table_schema = 'Courses'
              AND table_name = 'CoursePlans'
              AND column_name IN ('CatalogSourceVersion', 'IsRemoved');
            """, connection);

        ((long)(await command.ExecuteScalarAsync())!).Should().Be(2);

        DbContext.Database.GetMigrations().Should()
            .Contain("20261122120000_AddCoursePlanCatalogVersion");
    }

    [Fact]
    public async Task Source_aware_courses_access_migration_applies_backfill_ready_schema()
    {
        await using var connection = new NpgsqlConnection(Factory.DbConnectionString);
        await connection.OpenAsync();

        await using var columns = new NpgsqlCommand("""
            SELECT count(*) FROM information_schema.columns
            WHERE table_schema = 'Courses'
              AND ((table_name = 'FailedProvisioningRecords' AND column_name IN ('SourceType', 'SourceId'))
                OR (table_name = 'CourseRevocationStates' AND column_name IN ('TenantId', 'SourceType', 'SourceId', 'CauseType', 'CauseId', 'AuditReference')))
            """, connection);
        ((long)(await columns.ExecuteScalarAsync())!).Should().Be(8);

        await using var oldColumn = new NpgsqlCommand("""
            SELECT count(*) FROM information_schema.columns
            WHERE table_schema = 'Courses' AND column_name = 'AccessCodeId'
              AND table_name IN ('FailedProvisioningRecords', 'CourseRevocationStates')
            """, connection);
        ((long)(await oldColumn.ExecuteScalarAsync())!).Should().Be(0);

        await using var uniqueIndex = new NpgsqlCommand("""
            SELECT count(*) FROM pg_indexes
            WHERE schemaname = 'Courses'
              AND indexname = 'IX_FailedProvisioningRecords_TenantId_SourceType_SourceId'
            """, connection);
        ((long)(await uniqueIndex.ExecuteScalarAsync())!).Should().Be(1);

        DbContext.Database.GetMigrations().Should()
            .Contain("20261124085038_SourceAwareCoursesAccess");
    }

    [Fact]
    public async Task UniqueIndex_SameGuidAcrossSourcesIsAllowed_ButSameSourceCollides()
    {
        await using var connection = new NpgsqlConnection(Factory.DbConnectionString);
        await connection.OpenAsync();

        var tenantId = Guid.NewGuid();
        var sourceId = Guid.NewGuid();

        async Task Insert(string sourceType)
        {
            await using var command = new NpgsqlCommand("""
                INSERT INTO "Courses"."FailedProvisioningRecords"
                    ("Id", "TenantId", "SourceType", "SourceId", "UserId", "TargetResourceArn",
                     "FailureReason", "Status", "RetryCount", "CreatedAt", "LastAttemptedAt")
                VALUES (@id, @tenant, @sourceType, @sourceId, @user, 'arn', 'reason', 'Failed', 1, now(), now())
                """, connection);
            command.Parameters.AddWithValue("id", Guid.NewGuid());
            command.Parameters.AddWithValue("tenant", tenantId);
            command.Parameters.AddWithValue("sourceType", sourceType);
            command.Parameters.AddWithValue("sourceId", sourceId);
            command.Parameters.AddWithValue("user", Guid.NewGuid());
            await command.ExecuteNonQueryAsync();
        }

        await Insert("AccessCode");
        await Insert("Purchase");

        var act = async () => await Insert("Purchase");
        await act.Should().ThrowAsync<PostgresException>().Where(e => e.SqlState == "23505");
    }

    [Fact]
    public async Task Removed_plan_can_be_replaced_with_the_same_name()
    {
        var course = Course.Create(Guid.NewGuid(), Guid.NewGuid(), "Math 101", null, Guid.NewGuid()).Value;
        course.AddSection("Section");
        var firstPlan = course.AddPlan("Standard", Guid.NewGuid()).Value;
        DbContext.Courses.Add(course);
        await DbContext.SaveChangesAsync();

        course.RemovePlan(firstPlan.Id).IsError.Should().BeFalse();
        await DbContext.SaveChangesAsync();

        course.AddPlan("Standard", Guid.NewGuid()).IsError.Should().BeFalse();
        await DbContext.SaveChangesAsync();

        (await DbContext.Set<Course>().IgnoreQueryFilters().CountAsync(c => c.Id == course.Id)).Should().Be(1);
    }
}
