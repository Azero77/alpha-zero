using System.Text.Json;
using AlphaZero.Modules.Payments.Application.Checkout;
using AlphaZero.Modules.Payments.Application.Providers;
using AlphaZero.Modules.Payments.Application.Reconciliation;
using AlphaZero.Modules.Payments.Application.Webhooks;
using AlphaZero.Modules.Payments.Domain.Providers;
using AlphaZero.Modules.Payments.Domain.Reconciliation;
using AlphaZero.Shared.Domain;
using ErrorOr;
using MediatR;
using Microsoft.Extensions.Logging;

namespace AlphaZero.Modules.Payments.Infrastructure.Providers.ShamCash;

public sealed record ShamCashTransactionsSyncResult(
    DateTime SyncedUntilUtc,
    int TransactionsChecked,
    int AppliedCount,
    int DuplicateCount,
    IReadOnlyList<NewReconciliationFinding> Findings);

public sealed record ShamCashStaleInvoicesResult(
    int CheckedCount,
    int ExpiredCount,
    int CapturedCount,
    int UnappliedCount,
    IReadOnlyList<NewReconciliationFinding> Findings);

public sealed record ShamCashHealthProbeResult(
    IReadOnlyList<NewReconciliationFinding> Findings,
    bool AccountHealthy,
    bool BalancesChecked);

public sealed class ShamCashReconciler(
    ShamCashApiClient apiClient,
    ShamCashEventNormalizer normalizer,
    IShamCashSessionLookup sessionLookup,
    IReconciliationStore reconciliationStore,
    ISender sender,
    ShamCashOptions options,
    IClock clock,
    ILogger<ShamCashReconciler> logger) : IProviderReconciler, IProviderSyncRunner
{
    public string ProviderName => "sham-cash";

    public async Task<ErrorOr<DateTime?>> SyncTransactionsTickAsync(
        Guid providerAccountId,
        DateTime? inMemoryWatermarkUtc,
        CancellationToken cancellationToken)
    {
        var account = await ResolveActiveOrDegradedAccountAsync(providerAccountId, cancellationToken);
        if (account is null)
            return ErrorOrFactory.From<DateTime?>(inMemoryWatermarkUtc);

        var utcNow = EnsureUtc(clock.Now);
        var watermark = inMemoryWatermarkUtc ?? await reconciliationStore.GetLastSyncedUntilAsync(providerAccountId, cancellationToken);
        var startAtUtc = ShamCashHealthEvaluator.ComputeTransactionsStartAtUtc(
            watermark,
            maxOccurredAtUtc: null,
            utcNow,
            options.TransactionsOverlapWindow,
            options.InitialTransactionsLookback);

        var result = await SyncTransactionsAsync(account, startAtUtc, persistOnAnomaly: true, cancellationToken);
        if (result.IsError)
            return result.Errors;

        return result.Value.SyncedUntilUtc;
    }

    public async Task<ErrorOr<Success>> CheckStaleInvoicesTickAsync(
        Guid providerAccountId,
        CancellationToken cancellationToken)
    {
        var account = await ResolveActiveOrDegradedAccountAsync(providerAccountId, cancellationToken);
        if (account is null)
            return Result.Success;

        var result = await CheckStalePendingInvoicesAsync(account, cancellationToken);
        if (result.IsError)
            return result.Errors;

        if (result.Value.Findings.Count > 0)
        {
            await ApplyHealthTransitionAsync(
                account,
                result.Value.Findings,
                ReconciliationRunKind.StaleSessions,
                persistFindingsHere: true,
                "ShamCashSyncWorker",
                cancellationToken);
        }

        return Result.Success;
    }

    public async Task<ErrorOr<Success>> ProbeHealthAndBalancesTickAsync(
        Guid providerAccountId,
        CancellationToken cancellationToken)
    {
        var account = await ResolveActiveOrDegradedAccountAsync(providerAccountId, cancellationToken);
        if (account is null)
            return Result.Success;

        var result = await ProbeHealthAndBalancesAsync(
            account,
            checkBalances: true,
            persistOnAnomaly: true,
            cancellationToken);
        return result.IsError ? result.Errors : Result.Success;
    }

    private async Task<ShamCashAccountSnapshot?> ResolveActiveOrDegradedAccountAsync(
        Guid providerAccountId,
        CancellationToken cancellationToken)
    {
        var accounts = await sessionLookup.GetShamCashAccountsAsync(cancellationToken);
        var account = accounts.SingleOrDefault(a => a.ProviderAccountId == providerAccountId);
        return account is not null && account.Status != ProviderAccountStatus.Disabled
            ? account
            : null;
    }

    public async Task<ErrorOr<ProviderReconciliationOutcome>> ReconcileAsync(
        Guid providerAccountId,
        ReconciliationRunKind kind,
        CancellationToken cancellationToken)
    {
        var accounts = await sessionLookup.GetShamCashAccountsAsync(cancellationToken);
        var account = accounts.SingleOrDefault(a => a.ProviderAccountId == providerAccountId);
        if (account is null)
        {
            return Error.NotFound(
                "ProviderAccount.NotFound",
                $"ShamCash Provider Account '{providerAccountId}' was not found.");
        }

        if (account.Status == ProviderAccountStatus.Disabled)
        {
            return Error.Conflict(
                "ProviderAccount.Disabled",
                $"ShamCash Provider Account '{providerAccountId}' is Disabled.");
        }

        var utcNow = EnsureUtc(clock.Now);
        var findings = new List<NewReconciliationFinding>();

        if (kind == ReconciliationRunKind.ProviderHealth)
        {
            var probe = await ProbeHealthAndBalancesAsync(
                account,
                checkBalances: false,
                persistOnAnomaly: false,
                cancellationToken);
            if (probe.IsError)
                return probe.Errors;

            findings.AddRange(probe.Value.Findings);
            await ApplyHealthTransitionAsync(account, findings, kind, persistFindingsHere: false, "ReconciliationRun", cancellationToken);

            var countsJson = JsonSerializer.Serialize(new
            {
                accountHealthy = probe.Value.AccountHealthy,
                findingsCount = findings.Count
            });

            return new ProviderReconciliationOutcome(ReconciliationRunStatus.Completed, countsJson, findings);
        }

        var lastSyncedUntil = await reconciliationStore.GetLastSyncedUntilAsync(providerAccountId, cancellationToken);
        var startAtUtc = ShamCashHealthEvaluator.ComputeTransactionsStartAtUtc(
            lastSyncedUntil,
            maxOccurredAtUtc: null,
            utcNow,
            options.TransactionsOverlapWindow,
            options.InitialTransactionsLookback);

        var txSync = await SyncTransactionsAsync(
            account,
            startAtUtc,
            persistOnAnomaly: false,
            cancellationToken);
        if (txSync.IsError)
            return txSync.Errors;

        findings.AddRange(txSync.Value.Findings);

        var staleCheck = await CheckStalePendingInvoicesAsync(account, cancellationToken);
        if (staleCheck.IsError)
            return staleCheck.Errors;

        findings.AddRange(staleCheck.Value.Findings);

        var healthAndBalance = await ProbeHealthAndBalancesAsync(
            account,
            checkBalances: true,
            persistOnAnomaly: false,
            cancellationToken);
        if (healthAndBalance.IsError)
            return healthAndBalance.Errors;

        findings.AddRange(healthAndBalance.Value.Findings);
        await ApplyHealthTransitionAsync(account, findings, ReconciliationRunKind.LedgerVsProvider, persistFindingsHere: false, "ReconciliationRun", cancellationToken);

        var ledgerCountsJson = JsonSerializer.Serialize(new
        {
            syncedUntil = txSync.Value.SyncedUntilUtc.ToString("O"),
            transactionsChecked = txSync.Value.TransactionsChecked,
            appliedCount = txSync.Value.AppliedCount,
            duplicateCount = txSync.Value.DuplicateCount,
            staleInvoicesChecked = staleCheck.Value.CheckedCount,
            expiredSessions = staleCheck.Value.ExpiredCount,
            capturedPayments = staleCheck.Value.CapturedCount,
            unappliedPayments = staleCheck.Value.UnappliedCount,
            balancesChecked = healthAndBalance.Value.BalancesChecked,
            findingsCount = findings.Count
        });

        return new ProviderReconciliationOutcome(ReconciliationRunStatus.Completed, ledgerCountsJson, findings);
    }

    public async Task<ErrorOr<ShamCashTransactionsSyncResult>> SyncTransactionsAsync(
        ShamCashAccountSnapshot account,
        DateTime startAtUtc,
        bool persistOnAnomaly,
        CancellationToken cancellationToken)
    {
        var utcNow = EnsureUtc(clock.Now);
        var findings = new List<NewReconciliationFinding>();

        var txResult = await apiClient.GetTransactionsAsync(
            account.CredentialSecretName,
            account.ExternalAccountId,
            EnsureUtc(startAtUtc),
            endAtUtc: null,
            coinId: null,
            limit: options.TransactionsPageLimit,
            cancellationToken);

        if (txResult.IsError)
        {
            var err = txResult.FirstError;
            if (err.Code == "ShamCash.RateLimited")
            {
                logger.LogInformation(
                    "ShamCash /transactions sync deferred due to rate limit/cooldown for account {ExternalAccountId}.",
                    account.ExternalAccountId);
                return new ShamCashTransactionsSyncResult(EnsureUtc(startAtUtc), 0, 0, 0, findings);
            }

            var healthFinding = ShamCashHealthEvaluator.EvaluateUpstreamError(err.Code, err.Description);
            if (healthFinding is not null)
            {
                findings.Add(new NewReconciliationFinding(
                    healthFinding.Severity,
                    healthFinding.Kind,
                    account.ProviderAccountId,
                    healthFinding.Detail));

                if (persistOnAnomaly)
                {
                    await ApplyHealthTransitionAsync(
                        account, findings, ReconciliationRunKind.ProviderHealth, persistFindingsHere: true, "ShamCashSyncWorker", cancellationToken);
                }

                return new ShamCashTransactionsSyncResult(EnsureUtc(startAtUtc), 0, 0, 0, findings);
            }

            return txResult.Errors;
        }

        var transactions = txResult.Value.Transactions;
        var actions = new List<NormalizedWebhookAction>(transactions.Count);
        DateTime? maxOccurredAt = null;

        foreach (var tx in transactions)
        {
            var occurredAtUtc = EnsureUtc(tx.OccurredAt.UtcDateTime);
            if (maxOccurredAt is null || occurredAtUtc > maxOccurredAt.Value)
                maxOccurredAt = occurredAtUtc;

            var webhookTx = new ShamCashWebhookTransactionDto
            {
                TransactionId = tx.TransactionId,
                Direction = "incoming",
                Amount = tx.Amount,
                Currency = tx.Currency.Code,
                PaymentNote = tx.Note,
                PeerAddress = tx.SenderAddress,
                OccurredAt = tx.OccurredAt
            };

            var normalized = await normalizer.NormalizeIncomingTransactionAsync(
                account, webhookTx, utcNow, cancellationToken);
            if (normalized.IsError)
            {
                var normErr = normalized.FirstError;
                var healthFinding = ShamCashHealthEvaluator.EvaluateUpstreamError(normErr.Code, normErr.Description);
                if (healthFinding is not null)
                {
                    findings.Add(new NewReconciliationFinding(
                        healthFinding.Severity,
                        healthFinding.Kind,
                        account.ProviderAccountId,
                        healthFinding.Detail));
                    continue;
                }

                if (normErr.Code == "ShamCash.RateLimited")
                    break;

                findings.Add(new NewReconciliationFinding(
                    ReconciliationFindingSeverity.Warning,
                    "TransactionNormalizationFailed",
                    account.ProviderAccountId,
                    $"Failed to normalize ShamCash transaction '{tx.TransactionId}': {normErr.Description}"));
                continue;
            }

            if (normalized.Value is not NormalizedWebhookAction.Ignored)
                actions.Add(normalized.Value);
        }

        var appliedCount = 0;
        var duplicateCount = 0;
        if (actions.Count > 0)
        {
            var applyResult = await sender.Send(new ApplyNormalizedProviderActions(actions), cancellationToken);
            if (applyResult.IsError)
            {
                findings.Add(new NewReconciliationFinding(
                    ReconciliationFindingSeverity.Warning,
                    "TransactionIngestionFailed",
                    account.ProviderAccountId,
                    string.Join("; ", applyResult.Errors.Select(e => $"{e.Code}: {e.Description}"))));
            }
            else
            {
                appliedCount = applyResult.Value.AppliedCount;
                duplicateCount = applyResult.Value.DuplicateCount;
            }
        }

        if (persistOnAnomaly && findings.Count > 0)
        {
            await ApplyHealthTransitionAsync(
                account, findings, ReconciliationRunKind.LedgerVsProvider, persistFindingsHere: true, "ShamCashSyncWorker", cancellationToken);
        }

        var syncedUntil = maxOccurredAt ?? utcNow;
        return new ShamCashTransactionsSyncResult(syncedUntil, transactions.Count, appliedCount, duplicateCount, findings);
    }

    public async Task<ErrorOr<ShamCashStaleInvoicesResult>> CheckStalePendingInvoicesAsync(
        ShamCashAccountSnapshot account,
        CancellationToken cancellationToken)
    {
        var utcNow = EnsureUtc(clock.Now);
        var cutoff = utcNow.Subtract(options.StalePendingInvoiceAge);
        var staleSessions = await sessionLookup.FindStalePendingSessionsAsync(
            account.ProviderAccountId,
            cutoff,
            options.StaleInvoiceBatchLimit,
            cancellationToken);

        var checkedCount = 0;
        var expiredCount = 0;
        var capturedCount = 0;
        var unappliedCount = 0;
        var findings = new List<NewReconciliationFinding>();

        foreach (var session in staleSessions)
        {
            if (string.IsNullOrWhiteSpace(session.ExternalCheckoutId))
                continue;

            var invoiceResult = await apiClient.GetInvoiceAsync(
                account.CredentialSecretName,
                account.ExternalAccountId,
                session.ExternalCheckoutId,
                cancellationToken);

            if (invoiceResult.IsError)
            {
                var err = invoiceResult.FirstError;
                if (err.Code == "ShamCash.RateLimited")
                    break;

                var healthFinding = ShamCashHealthEvaluator.EvaluateUpstreamError(err.Code, err.Description);
                if (healthFinding is not null)
                {
                    findings.Add(new NewReconciliationFinding(
                        healthFinding.Severity,
                        healthFinding.Kind,
                        account.ProviderAccountId,
                        healthFinding.Detail));
                    break;
                }

                findings.Add(new NewReconciliationFinding(
                    ReconciliationFindingSeverity.Warning,
                    "StaleInvoiceLookupFailed",
                    session.SessionId,
                    $"Could not verify stale invoice '{session.ExternalCheckoutId}': {err.Description}"));
                continue;
            }

            checkedCount++;
            var invoice = invoiceResult.Value;
            var action = await normalizer.NormalizeSingleInvoiceAsync(account, invoice, utcNow, cancellationToken);

            switch (action)
            {
                case NormalizedWebhookAction.CheckoutExpired:
                    var expireResult = await sender.Send(new ExpireCheckoutSession(session.SessionId), cancellationToken);
                    if (expireResult.IsError)
                    {
                        findings.Add(new NewReconciliationFinding(
                            ReconciliationFindingSeverity.Warning,
                            "StaleSessionExpireFailed",
                            session.SessionId,
                            string.Join("; ", expireResult.Errors.Select(e => e.Description))));
                    }
                    else
                    {
                        expiredCount++;
                    }
                    break;

                case NormalizedWebhookAction.ExactCapture:
                    var captureResult = await sender.Send(new ApplyNormalizedProviderActions([action]), cancellationToken);
                    if (captureResult.IsError)
                    {
                        findings.Add(new NewReconciliationFinding(
                            ReconciliationFindingSeverity.Warning,
                            "StaleSessionCaptureFailed",
                            session.SessionId,
                            string.Join("; ", captureResult.Errors.Select(e => e.Description))));
                    }
                    else if (captureResult.Value.AppliedCount > 0)
                    {
                        capturedCount++;
                    }
                    break;

                case NormalizedWebhookAction.UnappliedReceipt:
                    var unappliedResult = await sender.Send(new ApplyNormalizedProviderActions([action]), cancellationToken);
                    if (unappliedResult.IsError)
                    {
                        findings.Add(new NewReconciliationFinding(
                            ReconciliationFindingSeverity.Warning,
                            "StaleSessionUnappliedFailed",
                            session.SessionId,
                            string.Join("; ", unappliedResult.Errors.Select(e => e.Description))));
                    }
                    else if (unappliedResult.Value.AppliedCount > 0)
                    {
                        unappliedCount++;
                    }
                    break;
            }
        }

        return new ShamCashStaleInvoicesResult(checkedCount, expiredCount, capturedCount, unappliedCount, findings);
    }

    public async Task<ErrorOr<ShamCashHealthProbeResult>> ProbeHealthAndBalancesAsync(
        ShamCashAccountSnapshot account,
        bool checkBalances,
        bool persistOnAnomaly,
        CancellationToken cancellationToken)
    {
        var utcNow = EnsureUtc(clock.Now);
        var findings = new List<NewReconciliationFinding>();
        var accountHealthy = true;
        var balancesChecked = false;
        var rateLimited = false;

        var accountResult = await apiClient.GetAccountAsync(
            account.CredentialSecretName,
            account.ExternalAccountId,
            cancellationToken);

        if (accountResult.IsError)
        {
            var err = accountResult.FirstError;
            if (err.Code == "ShamCash.RateLimited")
            {
                rateLimited = true;
            }
            else
            {
                accountHealthy = false;
                var healthFinding = ShamCashHealthEvaluator.EvaluateUpstreamError(err.Code, err.Description);
                findings.Add(healthFinding is not null
                    ? new NewReconciliationFinding(healthFinding.Severity, healthFinding.Kind, account.ProviderAccountId, healthFinding.Detail)
                    : new NewReconciliationFinding(ReconciliationFindingSeverity.Warning, "ProviderAccountProbeFailed", account.ProviderAccountId, err.Description));
            }
        }
        else
        {
            var dto = accountResult.Value;
            var snapshotFindings = ShamCashHealthEvaluator.EvaluateAccountSnapshot(
                dto.Status,
                dto.ProviderSessionStatus,
                dto.SubscriptionType,
                dto.SubscriptionExpiresAt?.UtcDateTime,
                dto.Address,
                utcNow);

            if (snapshotFindings.Count > 0)
            {
                accountHealthy = false;
                findings.AddRange(snapshotFindings.Select(f =>
                    new NewReconciliationFinding(f.Severity, f.Kind, account.ProviderAccountId, f.Detail)));
            }
        }

        if (checkBalances && !rateLimited && accountHealthy)
        {
            var balancesResult = await apiClient.GetBalancesAsync(
                account.CredentialSecretName,
                account.ExternalAccountId,
                cancellationToken);

            if (balancesResult.IsError)
            {
                var err = balancesResult.FirstError;
                if (err.Code != "ShamCash.RateLimited")
                {
                    var healthFinding = ShamCashHealthEvaluator.EvaluateUpstreamError(err.Code, err.Description);
                    findings.Add(healthFinding is not null
                        ? new NewReconciliationFinding(healthFinding.Severity, healthFinding.Kind, account.ProviderAccountId, healthFinding.Detail)
                        : new NewReconciliationFinding(ReconciliationFindingSeverity.Warning, "BalanceProbeFailed", account.ProviderAccountId, err.Description));
                }
            }
            else
            {
                balancesChecked = true;
                var ledgerBalances = await reconciliationStore.GetLedgerProviderAssetBalancesAsync(
                    account.ProviderAccountId, cancellationToken);

                var providerItems = balancesResult.Value.Balances
                    .Where(b => b.Currency is not null && !string.IsNullOrWhiteSpace(b.Currency.Code))
                    .ToDictionary(b => b.Currency.Code, StringComparer.OrdinalIgnoreCase);

                var currencies = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                if (account.EnabledCurrencies is not null)
                {
                    foreach (var c in account.EnabledCurrencies)
                        currencies.Add(c);
                }

                foreach (var c in ledgerBalances.Keys)
                    currencies.Add(c);
                foreach (var c in providerItems.Keys)
                    currencies.Add(c);

                foreach (var currency in currencies)
                {
                    var ledgerBalance = ledgerBalances.TryGetValue(currency.ToUpperInvariant(), out var lb) ? lb : 0m;
                    var hasProviderItem = providerItems.TryGetValue(currency, out var item);
                    var available = hasProviderItem ? item!.EffectiveAvailable : 0m;
                    var blocked = hasProviderItem ? (item!.Blocked ?? 0m) : 0m;

                    var drift = ShamCashHealthEvaluator.EvaluateBalanceDrift(
                        currency.ToUpperInvariant(),
                        ledgerBalance,
                        available,
                        blocked);

                    if (drift is not null)
                    {
                        findings.Add(new NewReconciliationFinding(
                            drift.Severity,
                            drift.Kind,
                            account.ProviderAccountId,
                            drift.Detail));
                    }
                }
            }
        }

        if (persistOnAnomaly && !rateLimited)
        {
            await ApplyHealthTransitionAsync(
                account,
                findings,
                checkBalances ? ReconciliationRunKind.LedgerVsProvider : ReconciliationRunKind.ProviderHealth,
                persistFindingsHere: true,
                "ShamCashSyncWorker",
                cancellationToken);
        }

        return new ShamCashHealthProbeResult(findings, accountHealthy && findings.All(f => f.Severity != ReconciliationFindingSeverity.Critical), balancesChecked);
    }

    private async Task ApplyHealthTransitionAsync(
        ShamCashAccountSnapshot account,
        IReadOnlyList<NewReconciliationFinding> findings,
        ReconciliationRunKind runKind,
        bool persistFindingsHere,
        string triggeredBy,
        CancellationToken cancellationToken)
    {
        if (account.Status == ProviderAccountStatus.Disabled)
            return;

        var hasCritical = findings.Any(f => f.Severity == ReconciliationFindingSeverity.Critical);
        if (hasCritical)
        {
            await sender.Send(new AutoDegradeProviderAccount(
                account.ProviderAccountId,
                persistFindingsHere ? findings : [],
                runKind,
                triggeredBy), cancellationToken);
            return;
        }

        if (persistFindingsHere && findings.Count > 0)
        {
            await sender.Send(new RecordReconciliationAnomaly(
                account.ProviderAccountId,
                runKind,
                triggeredBy,
                findings), cancellationToken);
            return;
        }

        if (account.Status == ProviderAccountStatus.Degraded)
        {
            await sender.Send(new TryRecoverProviderAccount(account.ProviderAccountId), cancellationToken);
        }
    }

    private static DateTime EnsureUtc(DateTime value) =>
        value.Kind == DateTimeKind.Unspecified
            ? DateTime.SpecifyKind(value, DateTimeKind.Utc)
            : value.ToUniversalTime();
}
