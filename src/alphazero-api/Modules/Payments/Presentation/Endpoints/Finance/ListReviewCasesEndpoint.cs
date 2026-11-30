using AlphaZero.Modules.Payments.Application.Finance;
using AlphaZero.Modules.Payments.Domain.Finance;
using AlphaZero.Shared.Authorization;
using AlphaZero.Shared.Domain;
using AlphaZero.Shared.Presentation.Extensions;
using ErrorOr;
using FastEndpoints;
using Microsoft.AspNetCore.Http;

namespace AlphaZero.Modules.Payments.Presentation.Endpoints.Finance;

public sealed record ListReviewCasesRequest
{
    public Guid? TenantId { get; init; }
    public string? Status { get; init; }
    public string? Type { get; init; }
    public Guid? ProviderAccountId { get; init; }
    public int Page { get; init; } = 1;
    public int PageSize { get; init; } = 25;
}

public sealed class ListReviewCasesEndpoint(PaymentsModule module)
    : Endpoint<ListReviewCasesRequest, PaymentReviewCasesPage>
{
    public override void Configure()
    {
        Get("/payments/review-cases");
        this.AccessControl(
            "payments:OpenReview",
            req => req.TenantId is { } t && t != Guid.Empty ? ResourceArn.ForTenant(t) : ResourceArn.AppUrn);
        Description(d => d.WithTags("Payments - Finance Review"));
    }

    public override async Task HandleAsync(ListReviewCasesRequest req, CancellationToken ct)
    {
        var scope = PaymentsEndpointContext.ResolveOptionalStaffTenantScope(User, req.TenantId);
        if (scope.IsError)
        {
            await this.SendErrorResponseAsync(scope.Errors, ct);
            return;
        }

        PaymentReviewCaseStatus? status = null;
        if (!string.IsNullOrWhiteSpace(req.Status))
        {
            if (!Enum.TryParse<PaymentReviewCaseStatus>(req.Status.Trim(), ignoreCase: true, out var parsedStatus))
            {
                await this.SendErrorResponseAsync(
                    [Error.Validation("PaymentReviewCase.Status", "Invalid PaymentReviewCase status filter.")], ct);
                return;
            }
            status = parsedStatus;
        }

        PaymentReviewCaseType? type = null;
        if (!string.IsNullOrWhiteSpace(req.Type))
        {
            if (!Enum.TryParse<PaymentReviewCaseType>(req.Type.Trim(), ignoreCase: true, out var parsedType))
            {
                await this.SendErrorResponseAsync(
                    [Error.Validation("PaymentReviewCase.Type", "Invalid PaymentReviewCase type filter.")], ct);
                return;
            }
            type = parsedType;
        }

        var result = await module.Send(new ListReviewCases(
            scope.Value,
            status,
            type,
            req.ProviderAccountId,
            req.Page,
            req.PageSize), ct);

        if (result.IsError)
        {
            await this.SendErrorResponseAsync(result.Errors, ct);
            return;
        }

        await Send.OkAsync(result.Value, ct);
    }
}
