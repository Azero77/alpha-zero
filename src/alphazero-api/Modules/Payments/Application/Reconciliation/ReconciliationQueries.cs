using AlphaZero.Modules.Payments.Domain.Reconciliation;
using AlphaZero.Shared.Application;
using ErrorOr;
using MediatR;

namespace AlphaZero.Modules.Payments.Application.Reconciliation;

public sealed record ListReconciliationRuns(
    Guid? ProviderAccountId = null,
    ReconciliationRunKind? Kind = null,
    int Page = 1,
    int PageSize = 25) : IQuery<ReconciliationRunPage>;

public sealed class ListReconciliationRunsHandler(IReconciliationStore store)
    : IRequestHandler<ListReconciliationRuns, ErrorOr<ReconciliationRunPage>>
{
    public async Task<ErrorOr<ReconciliationRunPage>> Handle(
        ListReconciliationRuns request,
        CancellationToken cancellationToken) =>
        await store.ListRunsAsync(
            request.ProviderAccountId,
            request.Kind,
            request.Page,
            request.PageSize,
            cancellationToken);
}

public sealed record ListReconciliationFindings(
    Guid? RunId = null,
    Guid? ProviderAccountId = null,
    ReconciliationFindingSeverity? Severity = null,
    bool? UnresolvedOnly = null,
    int Page = 1,
    int PageSize = 25) : IQuery<ReconciliationFindingPage>;

public sealed class ListReconciliationFindingsHandler(IReconciliationStore store)
    : IRequestHandler<ListReconciliationFindings, ErrorOr<ReconciliationFindingPage>>
{
    public async Task<ErrorOr<ReconciliationFindingPage>> Handle(
        ListReconciliationFindings request,
        CancellationToken cancellationToken) =>
        await store.ListFindingsAsync(
            request.RunId,
            request.ProviderAccountId,
            request.Severity,
            request.UnresolvedOnly,
            request.Page,
            request.PageSize,
            cancellationToken);
}
