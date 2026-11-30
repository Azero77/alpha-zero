using AlphaZero.Modules.Payments.Application.Reconciliation;
using AlphaZero.Modules.Payments.Domain.Reconciliation;
using AlphaZero.Shared.Authorization;
using AlphaZero.Shared.Domain;
using AlphaZero.Shared.Presentation.Extensions;
using ErrorOr;
using FastEndpoints;
using Microsoft.AspNetCore.Http;

namespace AlphaZero.Modules.Payments.Presentation.Endpoints.Reconciliation;

public sealed record ListReconciliationRunsRequest
{
    [QueryParam] public Guid? ProviderAccountId { get; init; }
    [QueryParam] public string? Kind { get; init; }
    [QueryParam] public int Page { get; init; } = 1;
    [QueryParam] public int PageSize { get; init; } = 25;
}

public sealed class ListReconciliationRunsEndpoint(PaymentsModule module)
    : Endpoint<ListReconciliationRunsRequest, ReconciliationRunPage>
{
    public override void Configure()
    {
        Get("/payments/reconciliation/runs");
        this.AccessControl("payments:RunReconciliation", _ => ResourceArn.AppUrn);
        Description(d => d.WithTags("Payments - Reconciliation"));
    }

    public override async Task HandleAsync(ListReconciliationRunsRequest req, CancellationToken ct)
    {
        ReconciliationRunKind? parsedKind = null;
        if (!string.IsNullOrWhiteSpace(req.Kind))
        {
            if (!Enum.TryParse<ReconciliationRunKind>(req.Kind, ignoreCase: true, out var kind))
            {
                await this.SendErrorResponseAsync(
                    [Error.Validation("Reconciliation.Kind", "Unsupported reconciliation run kind.")], ct);
                return;
            }

            parsedKind = kind;
        }

        var result = await module.Send(
            new ListReconciliationRuns(req.ProviderAccountId, parsedKind, req.Page, req.PageSize), ct);
        if (result.IsError)
        {
            await this.SendErrorResponseAsync(result.Errors, ct);
            return;
        }

        await Send.OkAsync(result.Value, ct);
    }
}
