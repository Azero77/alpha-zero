using System.Collections.Concurrent;
using AlphaZero.Modules.Payments.Application;
using AlphaZero.Modules.Payments.Application.Reconciliation;
using AlphaZero.Modules.Payments.Domain.Reconciliation;
using AlphaZero.Shared.Domain;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace AlphaZero.Modules.Payments.Infrastructure.Providers.ShamCash;

public sealed class ShamCashSyncWorker(
    IPaymentsModule paymentsModule,
    ShamCashOptions options,
    IClock clock,
    ILogger<ShamCashSyncWorker> logger) : BackgroundService
{
    private readonly ConcurrentDictionary<Guid, DateTime> _watermarks = new();
    private readonly ConcurrentDictionary<Guid, DateTime> _lastStaleCheckUtc = new();
    private readonly ConcurrentDictionary<Guid, DateTime> _lastHealthProbeUtc = new();
    private readonly ConcurrentDictionary<Guid, DateTime> _lastDailyRunUtc = new();

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (!options.EnableBackgroundSync)
            return;

        var tickInterval = options.TransactionsSyncInterval > TimeSpan.Zero
            ? options.TransactionsSyncInterval
            : TimeSpan.FromSeconds(30);

        using var timer = new PeriodicTimer(tickInterval);
        while (await timer.WaitForNextTickAsync(stoppingToken))
        {
            try
            {
                await RunPassAsync(stoppingToken);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                return;
            }
            catch (Exception ex)
            {
                logger.LogError(ex, "ShamCash sync worker pass failed; next pass will retry.");
            }
        }
    }

    public async Task RunPassAsync(CancellationToken cancellationToken)
    {
        var targetsResult = await paymentsModule.Send(new ListActiveShamCashSyncTargets(), cancellationToken);
        if (targetsResult.IsError)
        {
            logger.LogWarning("ShamCash sync worker could not list target accounts: {Errors}",
                string.Join("; ", targetsResult.Errors.Select(e => e.Description)));
            return;
        }

        var targets = targetsResult.Value;
        if (targets.Count == 0)
            return;

        var utcNow = EnsureUtc(clock.Now);

        foreach (var accountId in targets)
        {
            if (cancellationToken.IsCancellationRequested)
                return;

            var dueStale = !_lastStaleCheckUtc.TryGetValue(accountId, out var lastStale)
                           || utcNow - lastStale >= options.StaleInvoiceCheckInterval;

            var dueHealth = !_lastHealthProbeUtc.TryGetValue(accountId, out var lastHealth)
                            || utcNow - lastHealth >= options.HealthProbeInterval;

            var dueDaily = !_lastDailyRunUtc.TryGetValue(accountId, out var lastDaily)
                           || utcNow - lastDaily >= options.DailyReconciliationInterval;

            if (dueDaily)
            {
                var ledgerRun = await paymentsModule.Send(
                    new RunProviderReconciliation(accountId, ReconciliationRunKind.LedgerVsProvider, "ShamCashSyncWorker"),
                    cancellationToken);
                if (!ledgerRun.IsError)
                {
                    _lastDailyRunUtc[accountId] = utcNow;
                    _lastStaleCheckUtc[accountId] = utcNow;
                    _lastHealthProbeUtc[accountId] = utcNow;
                }

                await paymentsModule.Send(
                    new RunProviderReconciliation(accountId, ReconciliationRunKind.ProviderHealth, "ShamCashSyncWorker"),
                    cancellationToken);
                continue;
            }

            _watermarks.TryGetValue(accountId, out var currentWatermark);
            var tickResult = await paymentsModule.Send(new ExecuteShamCashSyncTick(
                accountId,
                currentWatermark == default ? null : currentWatermark,
                SyncTransactions: true,
                CheckStaleInvoices: dueStale,
                ProbeHealthAndBalances: dueHealth), cancellationToken);

            if (!tickResult.IsError && tickResult.Value is { } nextWatermark)
                _watermarks[accountId] = nextWatermark;

            if (dueStale)
                _lastStaleCheckUtc[accountId] = utcNow;
            if (dueHealth)
                _lastHealthProbeUtc[accountId] = utcNow;
        }
    }

    private static DateTime EnsureUtc(DateTime value) =>
        value.Kind == DateTimeKind.Unspecified
            ? DateTime.SpecifyKind(value, DateTimeKind.Utc)
            : value.ToUniversalTime();
}
