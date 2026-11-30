using AlphaZero.Modules.Payments.Application.Reconciliation;
using AlphaZero.Modules.Payments.Domain.Reconciliation;
using AlphaZero.Shared.Authorization;
using AlphaZero.Shared.Domain;
using AlphaZero.Shared.Presentation.Extensions;
using ErrorOr;
using FastEndpoints;
using Microsoft.AspNetCore.Http;

namespace AlphaZero.Modules.Payments.Presentation.Endpoints.Reconciliation;

public sealed record ListReconciliationFindingsRequest
{
    [QueryParam] public Guid? RunId { get; init; }
    [QueryParam] public Guid? ProviderAccountId { get; init; }
    [QueryParam] public string? Severity { get; init; }
    [QueryParam] public bool? UnresolvedOnly { get; init; }
    [QueryParam] public int Page { get; init; } = 1;
    [QueryParam] public int PageSize { get; init; } = 25;
}

public sealed class ListReconciliationFindingsEndpoint(PaymentsModule module)
    : Endpoint<ListReconciliationFindingsRequest, ReconciliationFindingPage>
{
    public override void Configure()
    {
        Get("/payments/reconciliation/findings");
        this.AccessControl("payments:RunReconciliation", _ => ResourceArn.AppUrn);
        Description(d => d.WithTags("Payments - Reconciliation"));
    }

    public override async Task HandleAsync(ListReconciliationFindingsRequest req, CancellationToken ct)
    {
        ReconciliationFindingSeverity? parsedSeverity = null;
        if (!string.IsNullOrWhiteSpace(req.Severity))
        {
            if (!Enum.TryParse<ReconciliationFindingSeverity>(req.Severity, ignoreCase: true, out var severity))
            {
                await this.SendErrorResponseAsync(
                    [Error.Validation("Reconciliation.Severity", "Unsupported finding severity.")], ct);
                return;
            }

            parsedSeverity = severity;
        }

        var result = await module.Send(
            new ListReconciliationFindings(
                req.RunId,
                req.ProviderAccountId,
                parsedSeverity,
                req.UnresolvedOnly,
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
