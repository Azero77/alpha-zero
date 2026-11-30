using AlphaZero.Modules.Payments.Application.Aftercare;
using AlphaZero.Modules.Payments.Domain.Aftercare;
using AlphaZero.Modules.Payments.Domain.Ledger;
using AlphaZero.Modules.Payments.Domain.Purchases;
using AlphaZero.Modules.Payments.Infrastructure.Persistence.Generated.Entities;
using Microsoft.EntityFrameworkCore;

namespace AlphaZero.Modules.Payments.Infrastructure.Persistence;

public sealed class AftercareStore(AppDbContext context) : IAftercareStore
{
    public async Task<PurchaseProviderSnapshot?> GetStudentPurchaseWithProviderAsync(
        Guid tenantId,
        Guid userId,
        Guid purchaseId,
        CancellationToken cancellationToken)
    {
        var row = await (
            from p in context.Purchases.AsNoTracking()
            join a in context.ProviderAccounts.AsNoTracking() on p.ProviderAccountId equals a.Id
            where p.Id == purchaseId && p.TenantId == tenantId && p.UserId == userId
            select new { Purchase = p, a.ProviderName })
            .SingleOrDefaultAsync(cancellationToken);

        return row is null ? null : new PurchaseProviderSnapshot(ToDomain(row.Purchase), row.ProviderName);
    }

    public async Task<Purchase?> LockPurchaseAsync(Guid purchaseId, CancellationToken cancellationToken)
    {
        var row = await context.Purchases
            .FromSqlInterpolated($@"SELECT * FROM ""Payments"".""Purchases"" WHERE ""Id"" = {purchaseId} FOR NO KEY UPDATE")
            .SingleOrDefaultAsync(cancellationToken);
        return row is null ? null : ToDomain(row);
    }

    public Task UpdatePurchaseAsync(Purchase purchase, CancellationToken cancellationToken)
    {
        if (purchase.ExpectedPreviousStatus is null)
            return Task.CompletedTask;

        var row = context.Purchases.Local.SingleOrDefault(p => p.Id == purchase.Id);
        if (row is null)
        {
            row = new PurchaseDataModel { Id = purchase.Id };
            context.Purchases.Attach(row);
        }

        if (purchase.ExpectedPreviousStatus is { } expectedPrev
            && !string.IsNullOrEmpty(row.Status)
            && !string.Equals(row.Status, expectedPrev.ToString(), StringComparison.Ordinal))
        {
            throw new InvalidOperationException(
                $"Expected Purchase {purchase.Id} status '{expectedPrev}' but found '{row.Status}'.");
        }

        var entry = context.Entry(row);
        row.Status = purchase.Status.ToString();
        row.RefundedAt = purchase.RefundedAt;

        entry.Property(p => p.Status).IsModified = true;
        entry.Property(p => p.RefundedAt).IsModified = true;
        return Task.CompletedTask;
    }

    public async Task<RefundabilitySnapshot> GetRefundabilitySnapshotAsync(
        Guid purchaseId,
        Guid? excludeRefundId,
        CancellationToken cancellationToken)
    {
        var pendingAndSucceeded = await context.Refunds.AsNoTracking()
            .Where(r => r.PurchaseId == purchaseId && (r.Status == "Pending" || r.Status == "Succeeded"))
            .SumAsync(r => (decimal?)r.Amount, cancellationToken) ?? 0m;

        var succeededExcludingCurrent = await context.Refunds.AsNoTracking()
            .Where(r => r.PurchaseId == purchaseId
                && r.Status == "Succeeded"
                && (excludeRefundId == null || r.Id != excludeRefundId.Value))
            .SumAsync(r => (decimal?)r.Amount, cancellationToken) ?? 0m;

        var disputeExposure = await context.Disputes.AsNoTracking()
            .Where(d => d.PurchaseId == purchaseId
                && context.LedgerEntries.Any(le => le.DisputeId == d.Id && le.Type == "DisputeLoss")
                && !context.LedgerEntries.Any(le => le.DisputeId == d.Id && le.Type == "DisputeWon"))
            .SumAsync(d => (decimal?)d.Amount, cancellationToken) ?? 0m;

        return new RefundabilitySnapshot(pendingAndSucceeded, disputeExposure, succeededExcludingCurrent);
    }

    public async Task<Refund?> GetRefundByReviewCaseAsync(Guid reviewCaseId, CancellationToken cancellationToken)
    {
        var row = await context.Refunds.AsNoTracking()
            .SingleOrDefaultAsync(r => r.PaymentReviewCaseId == reviewCaseId, cancellationToken);
        return row is null ? null : ToDomain(row);
    }

    public async Task<Refund?> LockRefundByReviewCaseAsync(Guid reviewCaseId, CancellationToken cancellationToken)
    {
        var row = await context.Refunds
            .FromSqlInterpolated($@"SELECT * FROM ""Payments"".""Refunds"" WHERE ""PaymentReviewCaseId"" = {reviewCaseId} FOR NO KEY UPDATE")
            .SingleOrDefaultAsync(cancellationToken);
        return row is null ? null : ToDomain(row);
    }

    public async Task AddRefundAsync(Refund refund, CancellationToken cancellationToken) =>
        await context.Refunds.AddAsync(new RefundDataModel
        {
            Id = refund.Id,
            PurchaseId = refund.PurchaseId,
            TenantId = refund.TenantId,
            ProviderAccountId = refund.ProviderAccountId,
            ProviderTransactionId = refund.ProviderTransactionId,
            PaymentReviewCaseId = refund.PaymentReviewCaseId,
            Source = refund.Source.ToString(),
            RequestedByUserId = refund.RequestedByUserId,
            Reason = refund.Reason,
            ReasonCode = refund.ReasonCode.ToString(),
            RevokeAccess = refund.RevokeAccess,
            Amount = refund.Amount.Amount,
            Currency = refund.Amount.Currency,
            ExternalRefundId = refund.ExternalRefundId,
            ProviderFeeRefunded = refund.ProviderFeeRefunded.Amount,
            Status = refund.Status.ToString(),
            CreatedAt = refund.CreatedAt,
            CompletedAt = refund.CompletedAt
        }, cancellationToken);

    public Task UpdateRefundAsync(Refund refund, CancellationToken cancellationToken)
    {
        var row = context.Refunds.Local.SingleOrDefault(r => r.Id == refund.Id);
        if (row is null)
        {
            row = new RefundDataModel { Id = refund.Id };
            context.Refunds.Attach(row);
        }

        if (refund.ExpectedPreviousStatus is { } expectedPrev
            && !string.IsNullOrEmpty(row.Status)
            && !string.Equals(row.Status, expectedPrev.ToString(), StringComparison.Ordinal))
        {
            throw new InvalidOperationException(
                $"Expected Refund {refund.Id} status '{expectedPrev}' but found '{row.Status}'.");
        }

        var entry = context.Entry(row);
        row.Status = refund.Status.ToString();
        row.CompletedAt = refund.CompletedAt;
        entry.Property(r => r.Status).IsModified = true;
        entry.Property(r => r.CompletedAt).IsModified = true;

        if (row.ProviderTransactionId != refund.ProviderTransactionId)
        {
            row.ProviderTransactionId = refund.ProviderTransactionId;
            entry.Property(r => r.ProviderTransactionId).IsModified = true;
        }

        if (!string.Equals(row.ExternalRefundId, refund.ExternalRefundId, StringComparison.Ordinal))
        {
            row.ExternalRefundId = refund.ExternalRefundId;
            entry.Property(r => r.ExternalRefundId).IsModified = true;
        }

        if (row.ProviderFeeRefunded != refund.ProviderFeeRefunded.Amount)
        {
            row.ProviderFeeRefunded = refund.ProviderFeeRefunded.Amount;
            entry.Property(r => r.ProviderFeeRefunded).IsModified = true;
        }

        return Task.CompletedTask;
    }

    public async Task LockAcademyPayableAccountAsync(
        Guid tenantId,
        Guid providerAccountId,
        string currency,
        CancellationToken cancellationToken)
    {
        await context.LedgerAccounts
            .FromSqlInterpolated($@"
                SELECT * FROM ""Payments"".""LedgerAccounts""
                WHERE ""Role"" = 'AcademyPayable'
                  AND ""TenantId"" = {tenantId}
                  AND ""ProviderAccountId"" = {providerAccountId}
                  AND ""Currency"" = {currency}
                FOR NO KEY UPDATE")
            .AsNoTracking()
            .ToListAsync(cancellationToken);
    }

    public async Task<IReadOnlyDictionary<LedgerAccountRole, Guid>> GetReversalAccountsAsync(
        Guid tenantId,
        Guid providerAccountId,
        string currency,
        CancellationToken cancellationToken)
    {
        var rows = await context.LedgerAccounts.AsNoTracking()
            .Where(a => a.Currency == currency
                && a.IsActive
                && a.ProviderAccountId == providerAccountId
                && ((a.TenantId == null && (a.Role == "ProviderAsset" || a.Role == "PlatformRevenue" || a.Role == "ProviderFees"))
                    || (a.TenantId == tenantId && a.Role == "AcademyPayable")))
            .ToListAsync(cancellationToken);

        return rows.ToDictionary(r => Enum.Parse<LedgerAccountRole>(r.Role), r => r.Id);
    }

    public Task<Guid?> FindLedgerEntryIdByRefundAsync(Guid refundId, CancellationToken cancellationToken) =>
        context.LedgerEntries.AsNoTracking()
            .Where(e => e.RefundId == refundId && e.Type == "RefundReversal")
            .Select(e => (Guid?)e.Id)
            .FirstOrDefaultAsync(cancellationToken);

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

    private static Refund ToDomain(RefundDataModel row) =>
        Refund.Reconstitute(
            row.Id,
            row.PurchaseId,
            row.TenantId,
            row.ProviderAccountId,
            row.ProviderTransactionId,
            row.PaymentReviewCaseId,
            Enum.Parse<RefundSource>(row.Source),
            row.RequestedByUserId,
            row.Reason,
            Enum.Parse<RefundReasonCode>(row.ReasonCode),
            row.RevokeAccess,
            Money.Create(row.Amount, row.Currency).Value,
            row.ExternalRefundId,
            Money.Create(row.ProviderFeeRefunded, row.Currency, allowZero: true).Value,
            Enum.Parse<RefundStatus>(row.Status),
            row.CreatedAt,
            row.CompletedAt);
}
