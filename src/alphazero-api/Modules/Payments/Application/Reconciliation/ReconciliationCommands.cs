using AlphaZero.Modules.Payments.Application.Providers;
using AlphaZero.Modules.Payments.Application.Settings;
using AlphaZero.Modules.Payments.Domain.Providers;
using AlphaZero.Modules.Payments.Domain.Reconciliation;
using AlphaZero.Shared.Application;
using AlphaZero.Shared.Domain;
using ErrorOr;
using MediatR;

namespace AlphaZero.Modules.Payments.Application.Reconciliation;

public sealed record RunProviderReconciliation(
    Guid? ProviderAccountId,
    ReconciliationRunKind Kind,
    string TriggeredBy) : ICommand<IReadOnlyList<ReconciliationRunDto>>;

public sealed class RunProviderReconciliationHandler(
    IReconciliationStore store,
    IProviderCapabilityRegistry capabilities,
    ISender sender)
    : IRequestHandler<RunProviderReconciliation, ErrorOr<IReadOnlyList<ReconciliationRunDto>>>
{
    public async Task<ErrorOr<IReadOnlyList<ReconciliationRunDto>>> Handle(
        RunProviderReconciliation request,
        CancellationToken cancellationToken)
    {
        var targets = await store.ListActiveOrDegradedAccountsAsync(
            providerName: null,
            request.ProviderAccountId,
            cancellationToken);

        if (request.ProviderAccountId is { } requestedId && targets.Count == 0)
        {
            return Error.NotFound(
                "ProviderAccount.NotFound",
                $"No Active or Degraded Provider Account '{requestedId}' was found for reconciliation.");
        }

        var runs = new List<ReconciliationRunDto>(targets.Count);
        foreach (var target in targets)
        {
            var providerName = ProviderName.Create(target.ProviderName);
            if (providerName.IsError)
                continue;

            var reconciler = capabilities.ResolveReconciler(providerName.Value);
            if (reconciler.IsError)
            {
                if (request.ProviderAccountId.HasValue)
                    return reconciler.Errors;
                continue;
            }

            var runId = Guid.CreateVersion7();
            var started = await sender.Send(
                new StartReconciliationRun(runId, target.ProviderAccountId, request.Kind, request.TriggeredBy),
                cancellationToken);
            if (started.IsError)
                return started.Errors;

            var outcome = await reconciler.Value.ReconcileAsync(
                target.ProviderAccountId,
                request.Kind,
                cancellationToken);

            if (outcome.IsError)
            {
                var failureFindings = new[]
                {
                    new NewReconciliationFinding(
                        ReconciliationFindingSeverity.Critical,
                        "ReconciliationExecutionFailed",
                        target.ProviderAccountId,
                        string.Join("; ", outcome.Errors.Select(e => $"{e.Code}: {e.Description}")))
                };

                var failedRun = await sender.Send(
                    new FinishReconciliationRun(
                        runId,
                        ReconciliationRunStatus.Failed,
                        null,
                        failureFindings),
                    cancellationToken);

                if (failedRun.IsError)
                    return failedRun.Errors;

                runs.Add(failedRun.Value);
                continue;
            }

            var completedRun = await sender.Send(
                new FinishReconciliationRun(
                    runId,
                    outcome.Value.Status,
                    outcome.Value.CountsJson,
                    outcome.Value.Findings),
                cancellationToken);
            if (completedRun.IsError)
                return completedRun.Errors;

            runs.Add(completedRun.Value);
        }

        return runs;
    }
}

internal sealed record StartReconciliationRun(
    Guid RunId,
    Guid? ProviderAccountId,
    ReconciliationRunKind Kind,
    string TriggeredBy) : ICommand<Success>, ITransactionalCommand;

internal sealed class StartReconciliationRunHandler(IReconciliationStore store, IClock clock)
    : IRequestHandler<StartReconciliationRun, ErrorOr<Success>>
{
    public async Task<ErrorOr<Success>> Handle(StartReconciliationRun request, CancellationToken cancellationToken)
    {
        await store.CreateRunAsync(
            request.RunId,
            request.ProviderAccountId,
            request.Kind,
            clock.Now,
            request.TriggeredBy,
            cancellationToken);
        return Result.Success;
    }
}

internal sealed record FinishReconciliationRun(
    Guid RunId,
    ReconciliationRunStatus Status,
    string? CountsJson,
    IReadOnlyList<NewReconciliationFinding> Findings) : ICommand<ReconciliationRunDto>, ITransactionalCommand;

internal sealed class FinishReconciliationRunHandler(IReconciliationStore store, IClock clock)
    : IRequestHandler<FinishReconciliationRun, ErrorOr<ReconciliationRunDto>>
{
    public async Task<ErrorOr<ReconciliationRunDto>> Handle(
        FinishReconciliationRun request,
        CancellationToken cancellationToken)
    {
        if (request.Findings.Count > 0)
            await store.AddFindingsAsync(request.RunId, request.Findings, cancellationToken);

        await store.CompleteRunAsync(
            request.RunId,
            request.Status,
            clock.Now,
            request.CountsJson,
            cancellationToken);

        var dto = await store.GetRunAsync(request.RunId, cancellationToken);
        return dto is not null
            ? dto
            : Error.NotFound("ReconciliationRun.NotFound", "Reconciliation run was not found after completion.");
    }
}

public sealed record ResolveReconciliationFinding(
    Guid FindingId,
    Guid ResolvedByUserId) : ICommand<ReconciliationFindingDto>, ITransactionalCommand;

public sealed class ResolveReconciliationFindingHandler(IReconciliationStore store, IClock clock)
    : IRequestHandler<ResolveReconciliationFinding, ErrorOr<ReconciliationFindingDto>>
{
    public async Task<ErrorOr<ReconciliationFindingDto>> Handle(
        ResolveReconciliationFinding request,
        CancellationToken cancellationToken)
    {
        var resolved = await store.ResolveFindingAsync(
            request.FindingId,
            request.ResolvedByUserId,
            clock.Now,
            cancellationToken);

        if (resolved is null)
            return Error.NotFound("ReconciliationFinding.NotFound", "Reconciliation finding was not found.");

        return resolved;
    }
}

public sealed record RecordReconciliationAnomaly(
    Guid ProviderAccountId,
    ReconciliationRunKind Kind,
    string TriggeredBy,
    IReadOnlyList<NewReconciliationFinding> Findings) : ICommand<Guid>, ITransactionalCommand;

public sealed class RecordReconciliationAnomalyHandler(IReconciliationStore store, IClock clock)
    : IRequestHandler<RecordReconciliationAnomaly, ErrorOr<Guid>>
{
    public async Task<ErrorOr<Guid>> Handle(RecordReconciliationAnomaly request, CancellationToken cancellationToken)
    {
        if (request.Findings.Count == 0)
            return Guid.Empty;

        return await store.RecordAnomalyRunAsync(
            request.ProviderAccountId,
            request.Kind,
            request.TriggeredBy,
            request.Findings,
            clock.Now,
            cancellationToken);
    }
}

public sealed record AutoDegradeProviderAccount(
    Guid ProviderAccountId,
    IReadOnlyList<NewReconciliationFinding> Findings,
    ReconciliationRunKind RunKind = ReconciliationRunKind.ProviderHealth,
    string TriggeredBy = "ProviderHealthProbe") : ICommand<ProviderAccountStatus>, ITransactionalCommand;

public sealed class AutoDegradeProviderAccountHandler(
    IPaymentConfigurationRepository configRepository,
    IReconciliationStore reconciliationStore,
    IClock clock)
    : IRequestHandler<AutoDegradeProviderAccount, ErrorOr<ProviderAccountStatus>>
{
    public async Task<ErrorOr<ProviderAccountStatus>> Handle(
        AutoDegradeProviderAccount request,
        CancellationToken cancellationToken)
    {
        var configuration = await configRepository.GetProviderConfigurationAsync(
            request.ProviderAccountId, cancellationToken);
        if (configuration is null)
            return Error.NotFound("ProviderAccount.NotFound", "Provider Account was not found.");

        if (request.Findings.Count > 0)
        {
            await reconciliationStore.RecordAnomalyRunAsync(
                request.ProviderAccountId,
                request.RunKind,
                request.TriggeredBy,
                request.Findings,
                clock.Now,
                cancellationToken);
        }

        if (configuration.Status == ProviderAccountStatus.Disabled)
            return ProviderAccountStatus.Disabled;

        if (configuration.Status == ProviderAccountStatus.Active)
        {
            var degraded = configuration.SetAccountStatus(ProviderAccountStatus.Degraded, clock.Now);
            if (degraded.IsError)
                return degraded.Errors;

            await configRepository.UpdateProviderConfigurationAsync(configuration, cancellationToken);
        }

        return configuration.Status;
    }
}

public sealed record TryRecoverProviderAccount(Guid ProviderAccountId)
    : ICommand<ProviderAccountStatus>, ITransactionalCommand;

public sealed class TryRecoverProviderAccountHandler(
    IPaymentConfigurationRepository configRepository,
    IReconciliationStore reconciliationStore,
    IClock clock)
    : IRequestHandler<TryRecoverProviderAccount, ErrorOr<ProviderAccountStatus>>
{
    public async Task<ErrorOr<ProviderAccountStatus>> Handle(
        TryRecoverProviderAccount request,
        CancellationToken cancellationToken)
    {
        var configuration = await configRepository.GetProviderConfigurationAsync(
            request.ProviderAccountId, cancellationToken);
        if (configuration is null)
            return Error.NotFound("ProviderAccount.NotFound", "Provider Account was not found.");

        if (configuration.Status == ProviderAccountStatus.Disabled)
            return ProviderAccountStatus.Disabled;

        if (configuration.Status != ProviderAccountStatus.Degraded)
            return configuration.Status;

        var hasUnresolvedCritical = await reconciliationStore.HasUnresolvedCriticalHealthOrDriftFindingsAsync(
            request.ProviderAccountId, cancellationToken);
        if (hasUnresolvedCritical)
            return ProviderAccountStatus.Degraded;

        var activated = configuration.SetAccountStatus(
            ProviderAccountStatus.Active,
            clock.Now,
            hasUnresolvedCriticalHealthOrDriftFindings: false);
        if (activated.IsError)
            return activated.Errors;

        await configRepository.UpdateProviderConfigurationAsync(configuration, cancellationToken);
        return configuration.Status;
    }
}

public interface IProviderSyncRunner
{
    string ProviderName { get; }
    Task<ErrorOr<DateTime?>> SyncTransactionsTickAsync(
        Guid providerAccountId,
        DateTime? inMemoryWatermarkUtc,
        CancellationToken cancellationToken);
    Task<ErrorOr<Success>> CheckStaleInvoicesTickAsync(
        Guid providerAccountId,
        CancellationToken cancellationToken);
    Task<ErrorOr<Success>> ProbeHealthAndBalancesTickAsync(
        Guid providerAccountId,
        CancellationToken cancellationToken);
}

public sealed record ExecuteShamCashSyncTick(
    Guid ProviderAccountId,
    DateTime? TransactionsWatermarkUtc,
    bool SyncTransactions,
    bool CheckStaleInvoices,
    bool ProbeHealthAndBalances) : ICommand<DateTime?>;

public sealed class ExecuteShamCashSyncTickHandler(IEnumerable<IProviderSyncRunner> runners)
    : IRequestHandler<ExecuteShamCashSyncTick, ErrorOr<DateTime?>>
{
    public async Task<ErrorOr<DateTime?>> Handle(
        ExecuteShamCashSyncTick request,
        CancellationToken cancellationToken)
    {
        var runner = runners.FirstOrDefault(r => string.Equals(r.ProviderName, "sham-cash", StringComparison.Ordinal));
        if (runner is null)
            return Error.NotFound("Payments.ProviderCapabilityUnavailable", "ShamCash sync runner is not registered.");

        var updatedWatermark = request.TransactionsWatermarkUtc;

        if (request.SyncTransactions)
        {
            var txResult = await runner.SyncTransactionsTickAsync(
                request.ProviderAccountId,
                updatedWatermark,
                cancellationToken);
            if (txResult.IsError)
                return txResult.Errors;
            if (txResult.Value is { } newWatermark)
                updatedWatermark = newWatermark;
        }

        if (request.CheckStaleInvoices)
        {
            var staleResult = await runner.CheckStaleInvoicesTickAsync(request.ProviderAccountId, cancellationToken);
            if (staleResult.IsError)
                return staleResult.Errors;
        }

        if (request.ProbeHealthAndBalances)
        {
            var probeResult = await runner.ProbeHealthAndBalancesTickAsync(request.ProviderAccountId, cancellationToken);
            if (probeResult.IsError)
                return probeResult.Errors;
        }

        return updatedWatermark;
    }
}

public sealed record ListActiveShamCashSyncTargets() : IQuery<IReadOnlyList<Guid>>;

public sealed class ListActiveShamCashSyncTargetsHandler(IReconciliationStore store)
    : IRequestHandler<ListActiveShamCashSyncTargets, ErrorOr<IReadOnlyList<Guid>>>
{
    public async Task<ErrorOr<IReadOnlyList<Guid>>> Handle(
        ListActiveShamCashSyncTargets request,
        CancellationToken cancellationToken)
    {
        var targets = await store.ListActiveOrDegradedAccountsAsync("sham-cash", null, cancellationToken);
        return targets.Select(t => t.ProviderAccountId).ToArray();
    }
}
