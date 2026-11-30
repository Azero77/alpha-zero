using System.Text.Json;
using AlphaZero.Modules.Payments.Application.Finance;
using AlphaZero.Modules.Payments.Application.Purchases;
using AlphaZero.Modules.Payments.Domain.Catalog;
using AlphaZero.Modules.Payments.Domain.Checkout;
using AlphaZero.Modules.Payments.Domain.Finance;
using AlphaZero.Modules.Payments.Domain.Ledger;
using AlphaZero.Modules.Payments.Domain.Providers;
using AlphaZero.Modules.Payments.Domain.Purchases;
using AlphaZero.Modules.Payments.Infrastructure.Persistence.Generated.Entities;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using Npgsql;
using CheckoutRow = AlphaZero.Modules.Payments.Infrastructure.Persistence.Generated.Entities.CheckoutSessionDataModel;

namespace AlphaZero.Modules.Payments.Infrastructure.Persistence;

public sealed class FinanceReviewStore(AppDbContext context) : IFinanceReviewStore
{
    public async Task<ProviderTransaction?> GetMovementByIdAsync(Guid movementId, CancellationToken cancellationToken)
    {
        var row = await context.ProviderTransactions.AsNoTracking()
            .SingleOrDefaultAsync(t => t.Id == movementId, cancellationToken);
        return row is null ? null : ToDomain(row);
    }

    public async Task<ProviderTransaction?> LockIncomingMovementAsync(Guid movementId, CancellationToken cancellationToken)
    {
        var row = await context.ProviderTransactions
            .FromSqlInterpolated($@"SELECT * FROM ""Payments"".""ProviderTransactions"" WHERE ""Id"" = {movementId} FOR NO KEY UPDATE")
            .AsNoTracking()
            .SingleOrDefaultAsync(cancellationToken);
        return row is null ? null : ToDomain(row);
    }

    public async Task<ProviderTransaction?> FindMovementByExternalIdAsync(
        Guid providerAccountId,
        string externalTransactionId,
        CancellationToken cancellationToken)
    {
        var row = await context.ProviderTransactions.AsNoTracking()
            .SingleOrDefaultAsync(t =>
                t.ProviderAccountId == providerAccountId
                && t.ExternalTransactionId == externalTransactionId, cancellationToken);
        return row is null ? null : ToDomain(row);
    }

    public async Task LockMovementIdentityAsync(
        Guid providerAccountId,
        string externalTransactionId,
        CancellationToken cancellationToken)
    {
        if (context.Database.CurrentTransaction is null)
            throw new InvalidOperationException("Provider movement identity lock requires an ambient transaction.");

        var connection = (NpgsqlConnection)context.Database.GetDbConnection();
        await using var command = connection.CreateCommand();
        command.Transaction = (NpgsqlTransaction)context.Database.CurrentTransaction.GetDbTransaction();
        command.CommandText = "SELECT pg_advisory_xact_lock(hashtextextended(@identity, 0));";
        command.Parameters.AddWithValue("identity", $"{providerAccountId:D}:{externalTransactionId}");
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    public async Task AddMovementAsync(ProviderTransaction movement, CancellationToken cancellationToken) =>
        await context.ProviderTransactions.AddAsync(new ProviderTransactionDataModel
        {
            Id = movement.Id,
            ProviderAccountId = movement.ProviderAccountId,
            WebhookEventId = movement.WebhookEventId,
            ExternalTransactionId = movement.ExternalTransactionId,
            ExternalPaymentId = movement.ExternalPaymentId,
            ExternalObjectId = movement.ExternalObjectId,
            Type = movement.Type.ToString(),
            Direction = movement.Direction.ToString(),
            Amount = movement.Amount.Amount,
            Currency = movement.Amount.Currency,
            FeeAmount = movement.Fee.Amount,
            OccurredAt = movement.OccurredAt,
            RecordedAt = movement.RecordedAt
        }, cancellationToken);

    public async Task<bool> IsOutgoingMovementLinkedAsync(Guid movementId, CancellationToken cancellationToken)
    {
        if (await context.PaymentReviewCases.AsNoTracking().AnyAsync(
                c => c.ProviderTransactionId == movementId || c.ResolutionProviderTransactionId == movementId,
                cancellationToken))
        {
            return true;
        }

        if (await context.Settlements.AsNoTracking().AnyAsync(s => s.ProviderTransactionId == movementId, cancellationToken))
            return true;

        return await context.Refunds.AsNoTracking().AnyAsync(r => r.ProviderTransactionId == movementId, cancellationToken);
    }

    public async Task<PaymentReviewCase?> GetReviewCaseAsync(Guid caseId, CancellationToken cancellationToken)
    {
        var row = await context.PaymentReviewCases.AsNoTracking()
            .SingleOrDefaultAsync(c => c.Id == caseId, cancellationToken);
        return row is null ? null : ToDomain(row);
    }

    public async Task<PaymentReviewCase?> LockReviewCaseAsync(Guid caseId, CancellationToken cancellationToken)
    {
        var row = await context.PaymentReviewCases
            .FromSqlInterpolated($@"SELECT * FROM ""Payments"".""PaymentReviewCases"" WHERE ""Id"" = {caseId} FOR NO KEY UPDATE")
            .SingleOrDefaultAsync(cancellationToken);
        return row is null ? null : ToDomain(row);
    }

    public Task<bool> HasOpenCaseForMovementAsync(Guid incomingMovementId, CancellationToken cancellationToken) =>
        context.PaymentReviewCases.AsNoTracking()
            .AnyAsync(c => c.ProviderTransactionId == incomingMovementId && c.Status == "Open", cancellationToken);

    public Task<bool> HasApprovedOrResolvedApplyCaseForMovementAsync(Guid incomingMovementId, CancellationToken cancellationToken) =>
        context.PaymentReviewCases.AsNoTracking()
            .AnyAsync(c => c.ProviderTransactionId == incomingMovementId
                && c.Type == "ApplyUnappliedFunds"
                && (c.Status == "Approved" || c.Status == "Resolved"), cancellationToken);

    public async Task AddReviewCaseAsync(PaymentReviewCase reviewCase, CancellationToken cancellationToken) =>
        await context.PaymentReviewCases.AddAsync(new PaymentReviewCaseDataModel
        {
            Id = reviewCase.Id,
            TenantId = reviewCase.TenantId,
            ProviderAccountId = reviewCase.ProviderAccountId,
            PayableAccountId = reviewCase.PayableAccountId,
            CheckoutSessionId = reviewCase.CheckoutSessionId,
            TargetUserId = reviewCase.TargetUserId,
            TargetProductId = reviewCase.TargetProductId,
            TargetPriceId = reviewCase.TargetPriceId,
            TargetProviderCurrencyRouteId = reviewCase.TargetProviderCurrencyRouteId,
            PurchaseId = reviewCase.PurchaseId,
            ProviderTransactionId = reviewCase.ProviderTransactionId,
            ResolutionProviderTransactionId = reviewCase.ResolutionProviderTransactionId,
            Amount = reviewCase.Amount.Amount,
            Currency = reviewCase.Amount.Currency,
            SourceAccountId = reviewCase.SourceAccountId,
            DestinationSnapshot = reviewCase.DestinationSnapshot,
            ReasonCode = reviewCase.ReasonCode,
            RevokeAccess = reviewCase.RevokeAccess,
            Type = reviewCase.Type.ToString(),
            Status = reviewCase.Status.ToString(),
            OpenedByUserId = reviewCase.OpenedByUserId,
            ApprovedByUserId = reviewCase.ApprovedByUserId,
            ProviderSupportReference = reviewCase.ProviderSupportReference,
            EvidenceReference = reviewCase.EvidenceReference,
            Resolution = reviewCase.Resolution,
            CreatedAt = reviewCase.CreatedAt,
            ResolvedAt = reviewCase.ResolvedAt
        }, cancellationToken);

    public Task UpdateReviewCaseAsync(PaymentReviewCase reviewCase, CancellationToken cancellationToken)
    {
        var row = context.PaymentReviewCases.Local.SingleOrDefault(c => c.Id == reviewCase.Id);
        if (row is null)
        {
            row = new PaymentReviewCaseDataModel { Id = reviewCase.Id };
            context.PaymentReviewCases.Attach(row);
        }

        if (reviewCase.ExpectedPreviousStatus is { } expectedPrev
            && !string.IsNullOrEmpty(row.Status)
            && !string.Equals(row.Status, expectedPrev.ToString(), StringComparison.Ordinal))
        {
            throw new InvalidOperationException(
                $"Expected PaymentReviewCase {reviewCase.Id} status '{expectedPrev}' but found '{row.Status}'.");
        }

        var entry = context.Entry(row);
        row.Status = reviewCase.Status.ToString();
        row.ApprovedByUserId = reviewCase.ApprovedByUserId;
        row.Resolution = reviewCase.Resolution;
        row.ResolvedAt = reviewCase.ResolvedAt;

        entry.Property(c => c.Status).IsModified = true;
        entry.Property(c => c.ApprovedByUserId).IsModified = true;
        entry.Property(c => c.Resolution).IsModified = true;
        entry.Property(c => c.ResolvedAt).IsModified = true;

        if (row.ProviderTransactionId != reviewCase.ProviderTransactionId)
        {
            row.ProviderTransactionId = reviewCase.ProviderTransactionId;
            entry.Property(c => c.ProviderTransactionId).IsModified = true;
        }

        if (row.ResolutionProviderTransactionId != reviewCase.ResolutionProviderTransactionId)
        {
            row.ResolutionProviderTransactionId = reviewCase.ResolutionProviderTransactionId;
            entry.Property(c => c.ResolutionProviderTransactionId).IsModified = true;
        }

        return Task.CompletedTask;
    }

    public async Task<UnappliedBalanceSnapshot> GetUnappliedBalanceSnapshotAsync(
        Guid incomingMovementId,
        Guid? excludeCaseId,
        CancellationToken cancellationToken)
    {
        var credited = await context.LedgerLines.AsNoTracking()
            .Where(l => l.Direction == "Credit"
                && l.Account.Role == "UnappliedFunds"
                && l.Entry.Type == "UnappliedReceipt"
                && l.Entry.ProviderTransactionId == incomingMovementId)
            .SumAsync(l => (decimal?)l.Amount, cancellationToken) ?? 0m;

        var appliedDebited = await context.LedgerLines.AsNoTracking()
            .Where(l => l.Direction == "Debit"
                && l.Account.Role == "UnappliedFunds"
                && l.Entry.Type == "ApplyUnappliedFunds"
                && l.Entry.ProviderTransactionId == incomingMovementId)
            .SumAsync(l => (decimal?)l.Amount, cancellationToken) ?? 0m;

        var caseIdsForMovement = context.PaymentReviewCases.AsNoTracking()
            .Where(c => c.ProviderTransactionId == incomingMovementId)
            .Select(c => c.Id);

        var returnedDebited = await context.LedgerLines.AsNoTracking()
            .Where(l => l.Direction == "Debit"
                && l.Account.Role == "UnappliedFunds"
                && l.Entry.Type == "ReturnUnappliedFunds"
                && l.Entry.PaymentReviewCaseId != null
                && caseIdsForMovement.Contains(l.Entry.PaymentReviewCaseId.Value))
            .SumAsync(l => (decimal?)l.Amount, cancellationToken) ?? 0m;

        var approvedUnresolved = await context.PaymentReviewCases.AsNoTracking()
            .Where(c => c.ProviderTransactionId == incomingMovementId
                && c.Status == "Approved"
                && (excludeCaseId == null || c.Id != excludeCaseId.Value))
            .SumAsync(c => (decimal?)c.Amount, cancellationToken) ?? 0m;

        return new UnappliedBalanceSnapshot(credited - appliedDebited - returnedDebited, approvedUnresolved);
    }

    public Task<bool> HasUnappliedReceiptLedgerEntryAsync(Guid incomingMovementId, CancellationToken cancellationToken) =>
        context.LedgerEntries.AsNoTracking()
            .AnyAsync(e => e.ProviderTransactionId == incomingMovementId && e.Type == "UnappliedReceipt", cancellationToken);

    public async Task<CheckoutSession?> GetCheckoutSessionAsync(Guid sessionId, CancellationToken cancellationToken)
    {
        var row = await context.CheckoutSessions.AsNoTracking()
            .SingleOrDefaultAsync(s => s.Id == sessionId, cancellationToken);
        return row is null ? null : ToDomain(row);
    }

    public async Task<CheckoutSession?> LockCheckoutSessionAsync(Guid sessionId, CancellationToken cancellationToken)
    {
        var row = await context.CheckoutSessions
            .FromSqlInterpolated($@"SELECT * FROM ""Payments"".""CheckoutSessions"" WHERE ""Id"" = {sessionId} FOR NO KEY UPDATE")
            .SingleOrDefaultAsync(cancellationToken);
        return row is null ? null : ToDomain(row);
    }

    public async Task<CheckoutSession?> LockPendingSessionForUserProductAsync(
        Guid userId,
        Guid productId,
        CancellationToken cancellationToken)
    {
        var row = await context.CheckoutSessions
            .FromSqlInterpolated($@"SELECT * FROM ""Payments"".""CheckoutSessions"" WHERE ""UserId"" = {userId} AND ""ProductId"" = {productId} AND ""Status"" = 'Pending' FOR NO KEY UPDATE")
            .SingleOrDefaultAsync(cancellationToken);
        return row is null ? null : ToDomain(row);
    }

    public Task<Guid?> FindSessionTenantByExternalCheckoutAsync(
        Guid providerAccountId,
        string externalCheckoutId,
        CancellationToken cancellationToken) =>
        context.CheckoutSessions.AsNoTracking()
            .Where(s => s.ExternalCheckoutId == externalCheckoutId
                && s.ProviderCurrencyRoute.ProviderAccountId == providerAccountId)
            .Select(s => (Guid?)s.TenantId)
            .FirstOrDefaultAsync(cancellationToken);

    public async Task AddCheckoutSessionAsync(CheckoutSession session, CancellationToken cancellationToken) =>
        await context.CheckoutSessions.AddAsync(new CheckoutRow
        {
            Id = session.Id,
            TenantId = session.TenantId,
            UserId = session.UserId,
            ProductId = session.ProductId,
            PriceId = session.PriceId,
            ProviderCurrencyRouteId = session.ProviderCurrencyRouteId,
            ExternalCheckoutId = session.ExternalCheckoutId,
            Status = session.Status.ToString(),
            CreatedAt = session.CreatedAt,
            CompletedAt = session.CompletedAt,
            ExpiredAt = session.ExpiredAt
        }, cancellationToken);

    public Task UpdateCheckoutSessionAsync(CheckoutSession session, CancellationToken cancellationToken)
    {
        var row = context.CheckoutSessions.Local.SingleOrDefault(candidate => candidate.Id == session.Id);
        if (row is null)
        {
            row = new CheckoutRow { Id = session.Id };
            context.CheckoutSessions.Attach(row);
        }

        row.Status = session.Status.ToString();
        row.CompletedAt = session.CompletedAt;
        row.ExpiredAt = session.ExpiredAt;
        context.Entry(row).Property(candidate => candidate.Status).IsModified = true;
        context.Entry(row).Property(candidate => candidate.CompletedAt).IsModified = true;
        context.Entry(row).Property(candidate => candidate.ExpiredAt).IsModified = true;
        return Task.CompletedTask;
    }

    public async Task<RouteAccountSnapshot?> GetRouteSnapshotAsync(Guid routeId, CancellationToken cancellationToken)
    {
        var row = await context.ProviderCurrencyRoutes.AsNoTracking()
            .SingleOrDefaultAsync(r => r.Id == routeId, cancellationToken);
        return row is null
            ? null
            : new RouteAccountSnapshot(
                row.Id,
                row.ProviderAccountId,
                row.IntegrationCurrency,
                row.SettlementCurrency,
                Enum.Parse<PresentmentMode>(row.PresentmentMode),
                row.IsEnabled);
    }

    public async Task<Price?> GetPriceAsync(Guid priceId, CancellationToken cancellationToken)
    {
        var row = await context.Prices.AsNoTracking().SingleOrDefaultAsync(p => p.Id == priceId, cancellationToken);
        return row is null
            ? null
            : Price.Reconstitute(row.Id, row.TenantId, row.ProductId,
                Money.Create(row.Amount, row.Currency).Value, row.CreatedByUserId, row.IsActive, row.CreatedAt, row.ArchivedAt);
    }

    public async Task<Product?> GetProductAsync(Guid productId, CancellationToken cancellationToken)
    {
        var row = await context.Products.AsNoTracking().SingleOrDefaultAsync(p => p.Id == productId, cancellationToken);
        return row is null
            ? null
            : Product.Reconstitute(row.Id, row.TenantId, row.ItemType, row.ItemId, row.ParentContainerId,
                row.TargetResourceArn, row.Title, Enum.Parse<SourceAvailability>(row.SourceAvailability),
                row.SourceVersion, row.CreatedAt, row.UpdatedAt);
    }

    public async Task<AcademyPaymentSettingsSnapshot?> GetSettingsAsync(Guid tenantId, CancellationToken cancellationToken)
    {
        var commission = await context.AcademyPaymentSettings.AsNoTracking()
            .Where(s => s.TenantId == tenantId)
            .Select(s => (decimal?)s.CommissionShare)
            .SingleOrDefaultAsync(cancellationToken);
        return commission is null ? null : new AcademyPaymentSettingsSnapshot(commission.Value);
    }

    public async Task<Purchase?> GetPurchaseByIdAsync(Guid purchaseId, CancellationToken cancellationToken)
    {
        var row = await context.Purchases.AsNoTracking().SingleOrDefaultAsync(p => p.Id == purchaseId, cancellationToken);
        return row is null ? null : ToDomain(row);
    }

    public async Task<Purchase?> FindPurchaseByMovementAsync(Guid movementId, CancellationToken cancellationToken)
    {
        var row = await context.Purchases.AsNoTracking()
            .SingleOrDefaultAsync(p => p.ProviderTransactionId == movementId, cancellationToken);
        return row is null ? null : ToDomain(row);
    }

    public Task<Guid?> FindLedgerEntryIdByReviewCaseAsync(Guid reviewCaseId, CancellationToken cancellationToken) =>
        context.LedgerEntries.AsNoTracking()
            .Where(e => e.PaymentReviewCaseId == reviewCaseId)
            .Select(e => (Guid?)e.Id)
            .FirstOrDefaultAsync(cancellationToken);

    public async Task AddPurchaseAsync(Purchase purchase, CancellationToken cancellationToken) =>
        await context.Purchases.AddAsync(new PurchaseDataModel
        {
            Id = purchase.Id,
            TenantId = purchase.TenantId,
            UserId = purchase.UserId,
            ProductId = purchase.ProductId,
            PriceId = purchase.PriceId,
            CheckoutSessionId = purchase.CheckoutSessionId,
            ProviderAccountId = purchase.ProviderAccountId,
            ProviderTransactionId = purchase.ProviderTransactionId,
            ItemTitle = purchase.ItemTitle,
            PresentmentAmount = purchase.PresentmentAmount.Amount,
            PresentmentCurrency = purchase.PresentmentAmount.Currency,
            SettlementAmount = purchase.SettlementAmount.Amount,
            SettlementCurrency = purchase.SettlementAmount.Currency,
            FxRate = purchase.FxRate,
            ProviderFee = purchase.ProviderFee.Amount,
            CommissionShare = purchase.CommissionShare,
            ExternalPaymentId = purchase.ExternalPaymentId,
            Status = purchase.Status.ToString(),
            PaidAt = purchase.PaidAt,
            RefundedAt = purchase.RefundedAt
        }, cancellationToken);

    public Task EnsureAcademyPayableAccountAsync(
        Guid tenantId,
        Guid providerAccountId,
        string currency,
        DateTime now,
        CancellationToken cancellationToken) =>
        context.Database.ExecuteSqlInterpolatedAsync($"""
            INSERT INTO "Payments"."LedgerAccounts"
                ("Id", "Name", "Role", "Type", "Currency", "TenantId", "ProviderAccountId", "IsActive", "CreatedAt")
            VALUES
                ({Guid.CreateVersion7()}, 'Academy Payable', 'AcademyPayable', 'Liability', {currency}, {tenantId}, {providerAccountId}, true, {now})
            ON CONFLICT ("TenantId", "ProviderAccountId", "Currency")
                WHERE "Role" = 'AcademyPayable'
            DO NOTHING;
            """, cancellationToken);

    public async Task<IReadOnlyDictionary<LedgerAccountRole, Guid>> GetApplyUnappliedAccountsAsync(
        Guid tenantId,
        Guid providerAccountId,
        string currency,
        CancellationToken cancellationToken)
    {
        var rows = await context.LedgerAccounts.AsNoTracking()
            .Where(a => a.Currency == currency
                && a.IsActive
                && a.ProviderAccountId == providerAccountId
                && ((a.TenantId == null && (a.Role == "UnappliedFunds" || a.Role == "PlatformRevenue"))
                    || (a.TenantId == tenantId && a.Role == "AcademyPayable")))
            .ToListAsync(cancellationToken);

        return rows.ToDictionary(r => Enum.Parse<LedgerAccountRole>(r.Role), r => r.Id);
    }

    public async Task<IReadOnlyDictionary<LedgerAccountRole, Guid>> GetReturnUnappliedAccountsAsync(
        Guid providerAccountId,
        string currency,
        CancellationToken cancellationToken)
    {
        var rows = await context.LedgerAccounts.AsNoTracking()
            .Where(a => a.Currency == currency
                && a.IsActive
                && a.ProviderAccountId == providerAccountId
                && a.TenantId == null
                && (a.Role == "UnappliedFunds" || a.Role == "ProviderAsset"))
            .ToListAsync(cancellationToken);

        return rows.ToDictionary(r => Enum.Parse<LedgerAccountRole>(r.Role), r => r.Id);
    }

    public async Task<Guid> AddAuditAsync(
        Guid? tenantId,
        Guid aggregateId,
        string action,
        string payloadJson,
        DateTime occurredAt,
        CancellationToken cancellationToken)
    {
        var auditId = Guid.NewGuid();
        await context.PaymentsAuditLogs.AddAsync(new PaymentsAuditLogDataModel
        {
            Id = auditId,
            EventId = Guid.NewGuid(),
            TenantId = tenantId,
            AggregateId = aggregateId,
            Action = action,
            Payload = payloadJson,
            OccurredAt = occurredAt
        }, cancellationToken);
        return auditId;
    }

    public Task FlushPendingRowsAsync(CancellationToken cancellationToken) =>
        context.SaveChangesAsync(cancellationToken);

    public async Task<UnappliedTransactionsPage> ListUnappliedTransactionsAsync(
        Guid? tenantId,
        Guid? providerAccountId,
        bool onlyWithRemainingBalance,
        int page,
        int pageSize,
        CancellationToken cancellationToken)
    {
        var baseTxQuery = context.ProviderTransactions.AsNoTracking()
            .Include(t => t.ProviderAccount)
            .Where(t => context.LedgerEntries.Any(e => e.ProviderTransactionId == t.Id && e.Type == "UnappliedReceipt"));

        if (providerAccountId is { } pid)
            baseTxQuery = baseTxQuery.Where(t => t.ProviderAccountId == pid);

        var candidateMovements = await baseTxQuery
            .OrderByDescending(t => t.OccurredAt)
            .ThenByDescending(t => t.Id)
            .ToListAsync(cancellationToken);

        if (candidateMovements.Count == 0)
            return new UnappliedTransactionsPage([], 0, page, pageSize);

        var txIds = candidateMovements.Select(t => t.Id).ToArray();

        var creditedByTx = (await context.LedgerLines.AsNoTracking()
                .Where(l => l.Direction == "Credit"
                    && l.Account.Role == "UnappliedFunds"
                    && l.Entry.Type == "UnappliedReceipt"
                    && l.Entry.ProviderTransactionId != null
                    && txIds.Contains(l.Entry.ProviderTransactionId.Value))
                .GroupBy(l => l.Entry.ProviderTransactionId!.Value)
                .Select(g => new { TxId = g.Key, Total = g.Sum(x => x.Amount) })
                .ToListAsync(cancellationToken))
            .ToDictionary(x => x.TxId, x => x.Total);

        var appliedByTx = (await context.LedgerLines.AsNoTracking()
                .Where(l => l.Direction == "Debit"
                    && l.Account.Role == "UnappliedFunds"
                    && l.Entry.Type == "ApplyUnappliedFunds"
                    && l.Entry.ProviderTransactionId != null
                    && txIds.Contains(l.Entry.ProviderTransactionId.Value))
                .GroupBy(l => l.Entry.ProviderTransactionId!.Value)
                .Select(g => new { TxId = g.Key, Total = g.Sum(x => x.Amount) })
                .ToListAsync(cancellationToken))
            .ToDictionary(x => x.TxId, x => x.Total);

        var casesForTxs = await context.PaymentReviewCases.AsNoTracking()
            .Where(c => c.ProviderTransactionId != null && txIds.Contains(c.ProviderTransactionId.Value))
            .Select(c => new
            {
                c.Id,
                IncomingTxId = c.ProviderTransactionId!.Value,
                c.Status,
                c.Amount,
                c.TenantId,
                c.CheckoutSessionId
            })
            .ToListAsync(cancellationToken);

        var caseIdToIncomingTx = casesForTxs.ToDictionary(c => c.Id, c => c.IncomingTxId);
        var allCaseIds = caseIdToIncomingTx.Keys.ToArray();

        var returnedLines = allCaseIds.Length == 0
            ? []
            : await context.LedgerLines.AsNoTracking()
                .Where(l => l.Direction == "Debit"
                    && l.Account.Role == "UnappliedFunds"
                    && l.Entry.Type == "ReturnUnappliedFunds"
                    && l.Entry.PaymentReviewCaseId != null
                    && allCaseIds.Contains(l.Entry.PaymentReviewCaseId.Value))
                .Select(l => new { CaseId = l.Entry.PaymentReviewCaseId!.Value, l.Amount })
                .ToListAsync(cancellationToken);

        var returnedByTx = returnedLines
            .GroupBy(x => caseIdToIncomingTx[x.CaseId])
            .ToDictionary(g => g.Key, g => g.Sum(x => x.Amount));

        var approvedByTx = casesForTxs
            .Where(c => c.Status == "Approved")
            .GroupBy(c => c.IncomingTxId)
            .ToDictionary(g => g.Key, g => g.Sum(x => x.Amount));

        var externalIds = candidateMovements
            .Where(t => !string.IsNullOrWhiteSpace(t.ExternalPaymentId))
            .Select(t => t.ExternalPaymentId!)
            .Distinct(StringComparer.Ordinal)
            .ToArray();

        var sessionsByProviderAndExternal = externalIds.Length == 0
            ? new Dictionary<(Guid ProviderAccountId, string ExternalCheckoutId), (Guid SessionId, Guid TenantId)>()
            : (await context.CheckoutSessions.AsNoTracking()
                    .Where(s => s.ExternalCheckoutId != null && externalIds.Contains(s.ExternalCheckoutId))
                    .Select(s => new
                    {
                        s.Id,
                        s.TenantId,
                        s.ProviderCurrencyRoute.ProviderAccountId,
                        ExternalCheckoutId = s.ExternalCheckoutId!
                    })
                    .ToListAsync(cancellationToken))
                .GroupBy(s => (s.ProviderAccountId, s.ExternalCheckoutId))
                .ToDictionary(g => g.Key, g => (SessionId: g.First().Id, TenantId: g.First().TenantId));

        var findingsByTx = (await context.ReconciliationFindings.AsNoTracking()
                .Where(f => f.AggregateId != null && txIds.Contains(f.AggregateId.Value))
                .Select(f => new { TxId = f.AggregateId!.Value, f.Kind })
                .ToListAsync(cancellationToken))
            .GroupBy(f => f.TxId)
            .ToDictionary(g => g.Key, g => g.First().Kind);

        var summaries = new List<UnappliedTransactionSummary>();
        foreach (var tx in candidateMovements)
        {
            var original = creditedByTx.GetValueOrDefault(tx.Id, tx.Amount);
            var applied = appliedByTx.GetValueOrDefault(tx.Id, 0m);
            var returned = returnedByTx.GetValueOrDefault(tx.Id, 0m);
            var remaining = original - applied - returned;
            var approved = approvedByTx.GetValueOrDefault(tx.Id, 0m);

            if (onlyWithRemainingBalance && remaining <= 0m)
                continue;

            Guid? linkedSessionId = null;
            Guid? attributableTenantId = null;
            if (!string.IsNullOrWhiteSpace(tx.ExternalPaymentId)
                && sessionsByProviderAndExternal.TryGetValue((tx.ProviderAccountId, tx.ExternalPaymentId), out var sessionInfo))
            {
                linkedSessionId = sessionInfo.SessionId;
                attributableTenantId = sessionInfo.TenantId;
            }
            else
            {
                var caseAttribution = casesForTxs.FirstOrDefault(c => c.IncomingTxId == tx.Id && c.TenantId.HasValue);
                if (caseAttribution is not null)
                {
                    attributableTenantId = caseAttribution.TenantId;
                    linkedSessionId = caseAttribution.CheckoutSessionId;
                }
            }

            if (tenantId is { } requiredTenant && attributableTenantId != requiredTenant)
                continue;

            summaries.Add(new UnappliedTransactionSummary(
                tx.Id,
                tx.ProviderAccountId,
                tx.ProviderAccount.ProviderName,
                tx.ExternalTransactionId,
                tx.ExternalPaymentId,
                tx.ExternalObjectId,
                tx.Type,
                tx.Direction,
                original,
                remaining,
                approved,
                tx.Currency,
                tx.OccurredAt,
                tx.RecordedAt,
                linkedSessionId,
                attributableTenantId,
                findingsByTx.GetValueOrDefault(tx.Id)));
        }

        var total = summaries.Count;
        var items = summaries
            .Skip((page - 1) * pageSize)
            .Take(pageSize)
            .ToArray();

        return new UnappliedTransactionsPage(items, total, page, pageSize);
    }

    public async Task<PaymentReviewCasesPage> ListReviewCasesAsync(
        Guid? tenantId,
        PaymentReviewCaseStatus? status,
        PaymentReviewCaseType? type,
        Guid? providerAccountId,
        int page,
        int pageSize,
        CancellationToken cancellationToken)
    {
        var query = context.PaymentReviewCases.AsNoTracking();

        if (tenantId is { } tid)
            query = query.Where(c => c.TenantId == tid);
        if (status is { } s)
            query = query.Where(c => c.Status == s.ToString());
        if (type is { } t)
            query = query.Where(c => c.Type == t.ToString());
        if (providerAccountId is { } pid)
            query = query.Where(c => c.ProviderAccountId == pid);

        var total = await query.CountAsync(cancellationToken);
        var items = await query
            .OrderByDescending(c => c.CreatedAt)
            .ThenByDescending(c => c.Id)
            .Skip((page - 1) * pageSize)
            .Take(pageSize)
            .Select(c => ToDto(c))
            .ToListAsync(cancellationToken);

        return new PaymentReviewCasesPage(items, total, page, pageSize);
    }

    public Task<PaymentReviewCaseDto?> GetReviewCaseDtoAsync(Guid caseId, CancellationToken cancellationToken) =>
        context.PaymentReviewCases.AsNoTracking()
            .Where(c => c.Id == caseId)
            .Select(c => ToDto(c))
            .SingleOrDefaultAsync(cancellationToken);

    private static PaymentReviewCaseDto ToDto(PaymentReviewCaseDataModel row) => new(
        row.Id,
        row.TenantId,
        row.ProviderAccountId,
        row.PayableAccountId,
        row.CheckoutSessionId,
        row.TargetUserId,
        row.TargetProductId,
        row.TargetPriceId,
        row.TargetProviderCurrencyRouteId,
        row.PurchaseId,
        row.ProviderTransactionId,
        row.ResolutionProviderTransactionId,
        row.Amount,
        row.Currency,
        row.Type,
        row.Status,
        row.OpenedByUserId,
        row.ApprovedByUserId,
        row.ProviderSupportReference,
        row.EvidenceReference,
        row.Resolution,
        row.CreatedAt,
        row.ResolvedAt);

    private static PaymentReviewCase ToDomain(PaymentReviewCaseDataModel row) =>
        PaymentReviewCase.Reconstitute(
            row.Id,
            row.TenantId,
            row.ProviderAccountId,
            row.PayableAccountId,
            row.CheckoutSessionId,
            row.TargetUserId,
            row.TargetProductId,
            row.TargetPriceId,
            row.TargetProviderCurrencyRouteId,
            row.PurchaseId,
            row.ProviderTransactionId,
            row.ResolutionProviderTransactionId,
            Money.Create(row.Amount, row.Currency).Value,
            row.SourceAccountId,
            row.DestinationSnapshot is null ? null : row.DestinationSnapshot,
            row.ReasonCode,
            row.RevokeAccess,
            Enum.Parse<PaymentReviewCaseType>(row.Type),
            Enum.Parse<PaymentReviewCaseStatus>(row.Status),
            row.OpenedByUserId,
            row.ApprovedByUserId,
            row.ProviderSupportReference,
            row.EvidenceReference,
            row.Resolution,
            row.CreatedAt,
            row.ResolvedAt);

    private static ProviderTransaction ToDomain(ProviderTransactionDataModel row) =>
        ProviderTransaction.Record(
            row.Id,
            row.ProviderAccountId,
            row.WebhookEventId,
            row.ExternalTransactionId,
            row.ExternalPaymentId,
            row.ExternalObjectId,
            Enum.Parse<ProviderTransactionType>(row.Type),
            Enum.Parse<ProviderTransactionDirection>(row.Direction),
            Money.Create(row.Amount, row.Currency).Value,
            Money.Create(row.FeeAmount, row.Currency, allowZero: true).Value,
            row.OccurredAt,
            row.RecordedAt).Value;

    private static CheckoutSession ToDomain(CheckoutRow row) =>
        CheckoutSession.Reconstitute(
            row.Id,
            row.TenantId,
            row.UserId,
            row.ProductId,
            row.PriceId,
            row.ProviderCurrencyRouteId,
            Enum.Parse<CheckoutSessionStatus>(row.Status),
            row.ExternalCheckoutId,
            row.CreatedAt,
            row.CompletedAt,
            row.ExpiredAt);

    private static Purchase ToDomain(PurchaseDataModel row) =>
        Purchase.Reconstitute(
            row.Id,
            row.TenantId,
            row.UserId,
            row.ProductId,
            row.PriceId,
            row.CheckoutSessionId,
            row.ProviderAccountId,
            row.ProviderTransactionId,
            row.ItemTitle,
            Money.Create(row.PresentmentAmount, row.PresentmentCurrency).Value,
            Money.Create(row.SettlementAmount, row.SettlementCurrency).Value,
            row.FxRate,
            Money.Create(row.ProviderFee, row.SettlementCurrency, allowZero: true).Value,
            row.CommissionShare,
            row.ExternalPaymentId,
            Enum.Parse<PurchaseStatus>(row.Status),
            row.PaidAt,
            row.RefundedAt);
}
