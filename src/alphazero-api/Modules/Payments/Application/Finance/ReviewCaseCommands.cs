using System.Text.Json;
using AlphaZero.Modules.Payments.Application.Aftercare;
using AlphaZero.Modules.Payments.Application.Checkout;
using AlphaZero.Modules.Payments.Application.Ledger;
using AlphaZero.Modules.Payments.Domain.Aftercare;
using AlphaZero.Modules.Payments.Domain.Catalog;
using AlphaZero.Modules.Payments.Domain.Checkout;
using AlphaZero.Modules.Payments.Domain.Finance;
using AlphaZero.Modules.Payments.Domain.Ledger;
using AlphaZero.Modules.Payments.Domain.Providers;
using AlphaZero.Modules.Payments.Domain.Purchases;
using AlphaZero.Modules.Payments.IntegrationEvents;
using AlphaZero.Shared.Application;
using AlphaZero.Shared.Domain;
using ErrorOr;
using MassTransit;
using MediatR;

namespace AlphaZero.Modules.Payments.Application.Finance;

public sealed record OpenPaymentReview(
    Guid? TenantId,
    PaymentReviewCaseType Type,
    Guid ProviderAccountId,
    Guid? ProviderTransactionId,
    Guid? CheckoutSessionId,
    Guid? TargetUserId,
    Guid? TargetProductId,
    Guid? TargetPriceId,
    Guid? TargetProviderCurrencyRouteId,
    Guid? PurchaseId,
    decimal Amount,
    string Currency,
    string? ReasonCode,
    bool? RevokeAccess,
    Guid OpenedByUserId,
    string? ProviderSupportReference,
    string EvidenceReference) : ICommand<PaymentReviewCase>;

internal sealed record PersistOpenPaymentReview(
    OpenPaymentReview Request,
    Guid? EffectiveTenantId,
    Money Amount) : ICommand<PaymentReviewCase>, ITransactionalCommand;

public sealed class OpenPaymentReviewHandler(
    IFinanceReviewStore store,
    ICourseAccessReader courseAccess,
    ISender sender) : IRequestHandler<OpenPaymentReview, ErrorOr<PaymentReviewCase>>
{
    public async Task<ErrorOr<PaymentReviewCase>> Handle(
        OpenPaymentReview request,
        CancellationToken cancellationToken)
    {
        var amountResult = Money.Create(request.Amount, request.Currency);
        if (amountResult.IsError) return amountResult.Errors;
        var amount = amountResult.Value;

        if (request.Type is PaymentReviewCaseType.ApplyUnappliedFunds or PaymentReviewCaseType.UnappliedReturn)
        {
            if (request.ProviderTransactionId is null || request.ProviderTransactionId == Guid.Empty)
                return Error.Validation("PaymentReview.Movement", "Incoming ProviderTransactionId is required.");

            var movement = await store.GetMovementByIdAsync(request.ProviderTransactionId.Value, cancellationToken);
            if (movement is null)
                return Error.NotFound("PaymentReview.MovementNotFound", "Incoming Provider Transaction was not found.");

            if (movement.ProviderAccountId != request.ProviderAccountId
                || movement.Direction != ProviderTransactionDirection.Incoming
                || movement.Type is not (ProviderTransactionType.Capture or ProviderTransactionType.Transfer))
                return Error.Conflict("PaymentReview.InvalidMovement",
                    "Only incoming Capture or Transfer movements on the same Provider Account can be reviewed.");

            if (movement.Amount.Currency != amount.Currency)
                return Error.Conflict("PaymentReview.CurrencyMismatch",
                    "Review amount currency must match the incoming Provider Transaction currency.");

            if (!await store.HasUnappliedReceiptLedgerEntryAsync(movement.Id, cancellationToken))
                return Error.Conflict("PaymentReview.NotUnappliedReceipt",
                    "Incoming Provider Transaction has no UnappliedReceipt Ledger entry.");

            if (await store.HasOpenCaseForMovementAsync(movement.Id, cancellationToken))
                return Error.Conflict("PaymentReview.OpenCaseAlreadyExists",
                    "An open Payment Review Case already exists for this incoming movement.");

            var balance = await store.GetUnappliedBalanceSnapshotAsync(movement.Id, null, cancellationToken);
            var available = balance.LedgerUnappliedBalance - balance.ApprovedUnresolvedTotal;
            if (amount.Amount > available)
                return Error.Conflict("PaymentReview.InsufficientUnappliedBalance",
                    $"Requested review amount ({amount.Amount}) exceeds available unapplied balance ({available}).");

            if (request.Type == PaymentReviewCaseType.ApplyUnappliedFunds)
            {
                if (await store.FindPurchaseByMovementAsync(movement.Id, cancellationToken) is not null)
                    return Error.Conflict("PaymentReview.MovementAlreadyPurchased",
                        "This incoming movement has already funded a Purchase.");

                if (await store.HasApprovedOrResolvedApplyCaseForMovementAsync(movement.Id, cancellationToken))
                    return Error.Conflict("PaymentReview.ApplyCaseAlreadyExists",
                        "An ApplyUnappliedFunds case is already approved or resolved for this movement.");

                var targetCheck = await ValidateApplyTargetAndEnrollmentAsync(request, amount, cancellationToken);
                if (targetCheck.IsError) return targetCheck.Errors;

                return await sender.Send(new PersistOpenPaymentReview(request, targetCheck.Value, amount), cancellationToken);
            }

            // UnappliedReturn tenant consistency when linked to a known session
            if (request.TenantId is { } returnTenantId && !string.IsNullOrWhiteSpace(movement.ExternalPaymentId))
            {
                var sessionTenant = await store.FindSessionTenantByExternalCheckoutAsync(
                    movement.ProviderAccountId, movement.ExternalPaymentId, cancellationToken);
                if (sessionTenant is { } st && st != returnTenantId)
                    return Error.Forbidden("PaymentReview.TenantMismatch",
                        "Incoming movement belongs to a different tenant.");
            }

            return await sender.Send(new PersistOpenPaymentReview(request, request.TenantId, amount), cancellationToken);
        }

        if (request.Type == PaymentReviewCaseType.ProviderReversal)
        {
            if (request.TenantId is null || request.TenantId == Guid.Empty || request.PurchaseId is null || request.PurchaseId == Guid.Empty)
                return Error.Validation("PaymentReview.Purchase", "TenantId and PurchaseId are required for ProviderReversal.");

            var purchase = await store.GetPurchaseByIdAsync(request.PurchaseId.Value, cancellationToken);
            if (purchase is null)
                return Error.NotFound("Purchase.NotFound", "Target Purchase was not found.");

            if (purchase.TenantId != request.TenantId.Value)
                return Error.Forbidden("PaymentReview.TenantMismatch", "Purchase does not belong to this tenant.");

            if (purchase.ProviderAccountId != request.ProviderAccountId || purchase.SettlementAmount.Currency != amount.Currency)
                return Error.Conflict("PaymentReview.PurchaseMismatch",
                    "ProviderReversal must match the Purchase Provider Account and settlement currency.");

            if (amount.Amount > purchase.SettlementAmount.Amount)
                return Error.Conflict("PaymentReview.AmountExceedsPurchase",
                    "ProviderReversal amount cannot exceed Purchase settlement gross.");

            return await sender.Send(new PersistOpenPaymentReview(request, purchase.TenantId, amount), cancellationToken);
        }

        return Error.Validation("PaymentReview.UnsupportedType",
            $"Opening PaymentReviewCase of type '{request.Type}' is not supported by this endpoint.");
    }

    private async Task<ErrorOr<Guid>> ValidateApplyTargetAndEnrollmentAsync(
        OpenPaymentReview request,
        Money amount,
        CancellationToken cancellationToken)
    {
        Guid effectiveTenantId;
        Guid effectiveUserId;
        Product? product;
        Price? price;
        RouteAccountSnapshot? route;

        if (request.CheckoutSessionId is { } sessionId)
        {
            if (request.TargetUserId.HasValue || request.TargetProductId.HasValue
                || request.TargetPriceId.HasValue || request.TargetProviderCurrencyRouteId.HasValue)
            {
                return Error.Validation("PaymentReviewCase.TargetIntent",
                    "ApplyUnappliedFunds cannot specify both CheckoutSessionId and manual target intent fields.");
            }

            var session = await store.GetCheckoutSessionAsync(sessionId, cancellationToken);
            if (session is null)
                return Error.NotFound("CheckoutSession.NotFound", "Target Checkout Session was not found.");

            if (session.Status == CheckoutSessionStatus.Completed)
                return Error.Conflict("CheckoutSession.AlreadyCompleted",
                    "Target Checkout Session is already completed.");

            if (request.TenantId is { } reqTenant && reqTenant != session.TenantId)
                return Error.Forbidden("PaymentReview.TenantMismatch",
                    "Target Checkout Session belongs to a different tenant.");

            route = await store.GetRouteSnapshotAsync(session.ProviderCurrencyRouteId, cancellationToken);
            price = await store.GetPriceAsync(session.PriceId, cancellationToken);
            product = await store.GetProductAsync(session.ProductId, cancellationToken);
            effectiveTenantId = session.TenantId;
            effectiveUserId = session.UserId;
        }
        else
        {
            if (request.TenantId is null || request.TenantId == Guid.Empty
                || request.TargetUserId is null || request.TargetUserId == Guid.Empty
                || request.TargetProductId is null || request.TargetProductId == Guid.Empty
                || request.TargetPriceId is null || request.TargetPriceId == Guid.Empty
                || request.TargetProviderCurrencyRouteId is null || request.TargetProviderCurrencyRouteId == Guid.Empty)
            {
                return Error.Validation("PaymentReviewCase.TargetIntent",
                    "Wholly unmatched ApplyUnappliedFunds requires TenantId, TargetUserId, TargetProductId, TargetPriceId, and TargetProviderCurrencyRouteId.");
            }

            effectiveTenantId = request.TenantId.Value;
            effectiveUserId = request.TargetUserId.Value;
            route = await store.GetRouteSnapshotAsync(request.TargetProviderCurrencyRouteId.Value, cancellationToken);
            price = await store.GetPriceAsync(request.TargetPriceId.Value, cancellationToken);
            product = await store.GetProductAsync(request.TargetProductId.Value, cancellationToken);

            if (price is not null && !price.IsActive)
                return Error.Conflict("PaymentReview.PriceInactive", "Target Price for unmatched receipt must be active.");
            if (route is not null && !route.IsEnabled)
                return Error.Conflict("PaymentReview.RouteDisabled", "Target Provider Currency Route must be enabled.");
        }

        if (route is null || price is null || product is null)
            return Error.NotFound("PaymentReview.TargetNotFound", "Target Product, Price, or Provider Currency Route was not found.");

        if (route.ProviderAccountId != request.ProviderAccountId)
            return Error.Conflict("PaymentReview.ProviderAccountMismatch",
                "Target route belongs to a different Provider Account.");

        if (product.TenantId != effectiveTenantId || price.TenantId != effectiveTenantId || price.ProductId != product.Id)
            return Error.Conflict("PaymentReview.TargetSnapshotMismatch",
                "Target Product, Price, and Tenant do not align.");

        if (price.Amount != amount
            || route.IntegrationCurrency != amount.Currency
            || route.SettlementCurrency != amount.Currency)
            return Error.Conflict("PaymentReview.PriceMismatch",
                "Review amount and currency must exactly match the target Price and route.");

        if (await store.GetSettingsAsync(effectiveTenantId, cancellationToken) is null)
            return Error.Conflict("PaymentReview.SettingsMissing",
                "Academy payment settings must be configured before applying unapplied funds.");

        var enrollment = await courseAccess.HasActiveEnrollmentAsync(
            effectiveTenantId, effectiveUserId, product.TargetResourceArn, cancellationToken);
        if (enrollment.IsError) return enrollment.Errors;
        if (enrollment.Value)
            return Error.Conflict("PaymentReview.ActiveEnrollmentExists",
                "Target Student already has active access to this Course Plan.");

        return effectiveTenantId;
    }
}

internal sealed class PersistOpenPaymentReviewHandler(
    IFinanceReviewStore store,
    IClock clock) : IRequestHandler<PersistOpenPaymentReview, ErrorOr<PaymentReviewCase>>
{
    public async Task<ErrorOr<PaymentReviewCase>> Handle(
        PersistOpenPaymentReview command,
        CancellationToken cancellationToken)
    {
        var request = command.Request;
        if (request.Type is PaymentReviewCaseType.ApplyUnappliedFunds or PaymentReviewCaseType.UnappliedReturn)
        {
            var movement = await store.LockIncomingMovementAsync(request.ProviderTransactionId!.Value, cancellationToken);
            if (movement is null)
                return Error.NotFound("PaymentReview.MovementNotFound", "Incoming Provider Transaction was not found.");

            if (await store.HasOpenCaseForMovementAsync(movement.Id, cancellationToken))
                return Error.Conflict("PaymentReview.OpenCaseAlreadyExists",
                    "An open Payment Review Case already exists for this incoming movement.");

            var balance = await store.GetUnappliedBalanceSnapshotAsync(movement.Id, null, cancellationToken);
            var available = balance.LedgerUnappliedBalance - balance.ApprovedUnresolvedTotal;
            if (command.Amount.Amount > available)
                return Error.Conflict("PaymentReview.InsufficientUnappliedBalance",
                    $"Requested review amount ({command.Amount.Amount}) exceeds available unapplied balance ({available}).");

            if (request.Type == PaymentReviewCaseType.ApplyUnappliedFunds)
            {
                if (await store.FindPurchaseByMovementAsync(movement.Id, cancellationToken) is not null)
                    return Error.Conflict("PaymentReview.MovementAlreadyPurchased",
                        "This incoming movement has already funded a Purchase.");
                if (await store.HasApprovedOrResolvedApplyCaseForMovementAsync(movement.Id, cancellationToken))
                    return Error.Conflict("PaymentReview.ApplyCaseAlreadyExists",
                        "An ApplyUnappliedFunds case is already approved or resolved for this movement.");
            }
        }

        var caseId = Guid.CreateVersion7();
        var now = clock.Now;

        ErrorOr<PaymentReviewCase> created = request.Type switch
        {
            PaymentReviewCaseType.ApplyUnappliedFunds => PaymentReviewCase.OpenApplyUnappliedFunds(
                caseId,
                command.EffectiveTenantId,
                request.ProviderAccountId,
                request.ProviderTransactionId!.Value,
                command.Amount,
                request.CheckoutSessionId,
                request.TargetUserId,
                request.TargetProductId,
                request.TargetPriceId,
                request.TargetProviderCurrencyRouteId,
                request.OpenedByUserId,
                request.ProviderSupportReference,
                request.EvidenceReference,
                now),
            PaymentReviewCaseType.UnappliedReturn => PaymentReviewCase.OpenUnappliedReturn(
                caseId,
                command.EffectiveTenantId,
                request.ProviderAccountId,
                request.ProviderTransactionId!.Value,
                command.Amount,
                request.OpenedByUserId,
                request.ProviderSupportReference,
                request.EvidenceReference,
                now),
            PaymentReviewCaseType.ProviderReversal => PaymentReviewCase.OpenProviderReversal(
                caseId,
                command.EffectiveTenantId!.Value,
                request.ProviderAccountId,
                request.PurchaseId!.Value,
                command.Amount,
                request.ReasonCode ?? string.Empty,
                request.RevokeAccess ?? false,
                request.OpenedByUserId,
                request.ProviderSupportReference,
                request.EvidenceReference,
                now),
            _ => Error.Validation("PaymentReview.UnsupportedType", "Unsupported PaymentReviewCase type.")
        };

        if (created.IsError) return created.Errors;

        await store.AddReviewCaseAsync(created.Value, cancellationToken);
        await store.AddAuditAsync(
            created.Value.TenantId,
            created.Value.Id,
            "PaymentReviewOpened",
            JsonSerializer.Serialize(new
            {
                type = created.Value.Type.ToString(),
                amount = created.Value.Amount.Amount,
                currency = created.Value.Amount.Currency,
                openedByUserId = created.Value.OpenedByUserId,
                providerTransactionId = created.Value.ProviderTransactionId,
                evidenceReference = created.Value.EvidenceReference
            }),
            now,
            cancellationToken);

        return created.Value;
    }
}

public sealed record DecidePaymentReview(
    Guid CaseId,
    bool Approve,
    Guid DecidedByUserId,
    string? Notes = null) : ICommand<PaymentReviewCase>, ITransactionalCommand;

public sealed class DecidePaymentReviewHandler(
    IFinanceReviewStore store,
    IAftercareStore aftercareStore,
    IClock clock) : IRequestHandler<DecidePaymentReview, ErrorOr<PaymentReviewCase>>
{
    public async Task<ErrorOr<PaymentReviewCase>> Handle(
        DecidePaymentReview request,
        CancellationToken cancellationToken)
    {
        var reviewCase = await store.LockReviewCaseAsync(request.CaseId, cancellationToken);
        if (reviewCase is null)
            return Error.NotFound("PaymentReviewCase.NotFound", "Payment Review Case was not found.");

        var now = clock.Now;
        var decision = request.Approve
            ? reviewCase.Approve(request.DecidedByUserId, now)
            : reviewCase.Reject(request.DecidedByUserId, request.Notes, now);
        if (decision.IsError) return decision.Errors;

        Guid? createdRefundId = null;

        if (request.Approve && reviewCase.Type is PaymentReviewCaseType.ApplyUnappliedFunds or PaymentReviewCaseType.UnappliedReturn)
        {
            if (reviewCase.ProviderTransactionId is null)
                return Error.Conflict("PaymentReview.MovementMissing", "Review case has no incoming movement.");

            var movement = await store.LockIncomingMovementAsync(reviewCase.ProviderTransactionId.Value, cancellationToken);
            if (movement is null)
                return Error.NotFound("PaymentReview.MovementNotFound", "Incoming Provider Transaction was not found.");

            if (reviewCase.Type == PaymentReviewCaseType.ApplyUnappliedFunds)
            {
                if (await store.FindPurchaseByMovementAsync(movement.Id, cancellationToken) is not null)
                    return Error.Conflict("PaymentReview.MovementAlreadyPurchased",
                        "This incoming movement has already funded a Purchase.");

                if (await store.HasApprovedOrResolvedApplyCaseForMovementAsync(movement.Id, cancellationToken))
                    return Error.Conflict("PaymentReview.ApplyCaseAlreadyExists",
                        "Another ApplyUnappliedFunds case is already approved or resolved for this movement.");
            }

            var balance = await store.GetUnappliedBalanceSnapshotAsync(
                movement.Id, excludeCaseId: reviewCase.Id, cancellationToken);
            var available = balance.LedgerUnappliedBalance - balance.ApprovedUnresolvedTotal;
            if (reviewCase.Amount.Amount > available)
                return Error.Conflict("PaymentReview.InsufficientUnappliedBalance",
                    $"Approved amount ({reviewCase.Amount.Amount}) exceeds remaining unapplied balance ({available}).");
        }
        else if (request.Approve && reviewCase.Type == PaymentReviewCaseType.ProviderReversal)
        {
            if (reviewCase.PurchaseId is null || reviewCase.TenantId is null
                || !Refund.TryParseReasonCode(reviewCase.ReasonCode, out var reasonCode)
                || reviewCase.RevokeAccess is not { } revokeAccess)
            {
                return Error.Conflict("PaymentReview.InvalidProviderReversal",
                    "ProviderReversal review case is missing required Purchase, ReasonCode, or RevokeAccess intent.");
            }

            var purchase = await aftercareStore.LockPurchaseAsync(reviewCase.PurchaseId.Value, cancellationToken);
            if (purchase is null)
                return Error.NotFound("Purchase.NotFound", "Target Purchase was not found.");

            if (purchase.TenantId != reviewCase.TenantId.Value)
                return Error.Forbidden("PaymentReview.TenantMismatch", "Purchase does not belong to this tenant.");

            if (purchase.ProviderAccountId != reviewCase.ProviderAccountId
                || purchase.SettlementAmount.Currency != reviewCase.Amount.Currency)
            {
                return Error.Conflict("PaymentReview.PurchaseMismatch",
                    "ProviderReversal must match the Purchase Provider Account and settlement currency.");
            }

            var refundability = await aftercareStore.GetRefundabilitySnapshotAsync(
                purchase.Id, excludeRefundId: null, cancellationToken);

            var pendingAndSucceeded = Money.Create(
                refundability.PendingAndSucceededRefunds, purchase.SettlementAmount.Currency, allowZero: true);
            if (pendingAndSucceeded.IsError) return pendingAndSucceeded.Errors;

            var disputeExposure = Money.Create(
                refundability.WithdrawnUnreinstatedDisputeExposure, purchase.SettlementAmount.Currency, allowZero: true);
            if (disputeExposure.IsError) return disputeExposure.Errors;

            var q41Decision = RefundabilityPolicy.Evaluate(
                purchase.SettlementAmount,
                pendingAndSucceeded.Value,
                disputeExposure.Value,
                reviewCase.Amount);
            if (q41Decision.IsError) return q41Decision.Errors;

            if (await aftercareStore.GetRefundByReviewCaseAsync(reviewCase.Id, cancellationToken) is not null)
            {
                return Error.Conflict("PaymentReview.RefundAlreadyReserved",
                    "A Refund reservation already exists for this ProviderReversal case.");
            }

            // Flush Approved case before inserting Pending Refund (TR_Refunds_InitialState requires Approved/Resolved).
            await store.UpdateReviewCaseAsync(reviewCase, cancellationToken);
            await store.FlushPendingRowsAsync(cancellationToken);

            var refundResult = Refund.CreateFromProviderSupport(
                Guid.CreateVersion7(),
                purchase.Id,
                purchase.TenantId,
                purchase.ProviderAccountId,
                reviewCase.Id,
                reviewCase.Amount,
                reasonCode,
                revokeAccess,
                reviewCase.ProviderSupportReference ?? reviewCase.EvidenceReference,
                now);
            if (refundResult.IsError) return refundResult.Errors;

            await aftercareStore.AddRefundAsync(refundResult.Value, cancellationToken);
            createdRefundId = refundResult.Value.Id;
        }

        if (createdRefundId is null)
            await store.UpdateReviewCaseAsync(reviewCase, cancellationToken);

        await store.AddAuditAsync(
            reviewCase.TenantId,
            reviewCase.Id,
            request.Approve ? "PaymentReviewApproved" : "PaymentReviewRejected",
            JsonSerializer.Serialize(new
            {
                decidedByUserId = request.DecidedByUserId,
                status = reviewCase.Status.ToString(),
                notes = reviewCase.Resolution,
                refundId = createdRefundId
            }),
            now,
            cancellationToken);

        return reviewCase;
    }
}

public sealed record ApplyUnappliedFundsResult(
    Guid CaseId,
    Guid PurchaseId,
    Guid LedgerEntryId,
    bool IsDuplicate);

public sealed record ApplyUnappliedFunds(
    Guid CaseId,
    Guid ActorUserId,
    string? Resolution = null) : ICommand<ApplyUnappliedFundsResult>;

internal sealed record PersistApplyUnappliedFunds(
    ApplyUnappliedFunds Request) : ICommand<ApplyUnappliedFundsResult>, ITransactionalCommand;

public sealed class ApplyUnappliedFundsHandler(
    IFinanceReviewStore store,
    ICourseAccessReader courseAccess,
    ISender sender) : IRequestHandler<ApplyUnappliedFunds, ErrorOr<ApplyUnappliedFundsResult>>
{
    public async Task<ErrorOr<ApplyUnappliedFundsResult>> Handle(
        ApplyUnappliedFunds request,
        CancellationToken cancellationToken)
    {
        var reviewCase = await store.GetReviewCaseAsync(request.CaseId, cancellationToken);
        if (reviewCase is null)
            return Error.NotFound("PaymentReviewCase.NotFound", "Payment Review Case was not found.");

        if (reviewCase.Type != PaymentReviewCaseType.ApplyUnappliedFunds)
            return Error.Conflict("PaymentReviewCase.InvalidType",
                "Only ApplyUnappliedFunds review cases can be resolved with resolve-apply.");

        if (reviewCase.Status == PaymentReviewCaseStatus.Resolved && reviewCase.ProviderTransactionId is { } txId)
        {
            var existingPurchase = await store.FindPurchaseByMovementAsync(txId, cancellationToken);
            var existingEntryId = await store.FindLedgerEntryIdByReviewCaseAsync(reviewCase.Id, cancellationToken);
            if (existingPurchase is not null && existingEntryId is { } entryId)
                return new ApplyUnappliedFundsResult(reviewCase.Id, existingPurchase.Id, entryId, IsDuplicate: true);
        }

        if (reviewCase.Status != PaymentReviewCaseStatus.Approved)
            return Error.Conflict("PaymentReviewCase.NotApproved",
                $"Payment Review Case must be Approved before resolution (current status: '{reviewCase.Status}').");

        Guid tenantId;
        Guid userId;
        Guid productId;
        if (reviewCase.CheckoutSessionId is { } sessionId)
        {
            var session = await store.GetCheckoutSessionAsync(sessionId, cancellationToken);
            if (session is null)
                return Error.NotFound("CheckoutSession.NotFound", "Target Checkout Session was not found.");
            tenantId = session.TenantId;
            userId = session.UserId;
            productId = session.ProductId;
        }
        else if (reviewCase.TenantId is { } t && reviewCase.TargetUserId is { } u && reviewCase.TargetProductId is { } p)
        {
            tenantId = t;
            userId = u;
            productId = p;
        }
        else
        {
            return Error.Conflict("PaymentReviewCase.TargetMissing", "ApplyUnappliedFunds target intent is missing.");
        }

        var product = await store.GetProductAsync(productId, cancellationToken);
        if (product is null)
            return Error.NotFound("Product.NotFound", "Target Product was not found.");

        var enrollment = await courseAccess.HasActiveEnrollmentAsync(
            tenantId, userId, product.TargetResourceArn, cancellationToken);
        if (enrollment.IsError) return enrollment.Errors;
        if (enrollment.Value)
            return Error.Conflict("ApplyUnappliedFunds.ActiveEnrollmentExists",
                "Target Student already has active access to this Course Plan.");

        return await sender.Send(new PersistApplyUnappliedFunds(request), cancellationToken);
    }
}

internal sealed class PersistApplyUnappliedFundsHandler(
    IFinanceReviewStore store,
    ILedgerWriter ledgerWriter,
    IPublishEndpoint publisher,
    IClock clock) : IRequestHandler<PersistApplyUnappliedFunds, ErrorOr<ApplyUnappliedFundsResult>>
{
    public async Task<ErrorOr<ApplyUnappliedFundsResult>> Handle(
        PersistApplyUnappliedFunds command,
        CancellationToken cancellationToken)
    {
        var request = command.Request;
        var reviewCase = await store.LockReviewCaseAsync(request.CaseId, cancellationToken);
        if (reviewCase is null)
            return Error.NotFound("PaymentReviewCase.NotFound", "Payment Review Case was not found.");

        if (reviewCase.Type != PaymentReviewCaseType.ApplyUnappliedFunds)
            return Error.Conflict("PaymentReviewCase.InvalidType",
                "Only ApplyUnappliedFunds review cases can be resolved with resolve-apply.");

        if (reviewCase.Status == PaymentReviewCaseStatus.Resolved && reviewCase.ProviderTransactionId is { } resolvedTxId)
        {
            var existingPurchase = await store.FindPurchaseByMovementAsync(resolvedTxId, cancellationToken);
            var existingEntryId = await store.FindLedgerEntryIdByReviewCaseAsync(reviewCase.Id, cancellationToken);
            if (existingPurchase is not null && existingEntryId is { } entryId)
                return new ApplyUnappliedFundsResult(reviewCase.Id, existingPurchase.Id, entryId, IsDuplicate: true);
        }

        if (reviewCase.Status != PaymentReviewCaseStatus.Approved)
            return Error.Conflict("PaymentReviewCase.NotApproved",
                $"Payment Review Case must be Approved before resolution (current status: '{reviewCase.Status}').");

        if (reviewCase.ProviderTransactionId is null)
            return Error.Conflict("PaymentReviewCase.MovementMissing", "Incoming Provider Transaction is required.");

        var movement = await store.LockIncomingMovementAsync(reviewCase.ProviderTransactionId.Value, cancellationToken);
        if (movement is null)
            return Error.NotFound("PaymentReviewCase.MovementNotFound", "Incoming Provider Transaction was not found.");

        if (await store.FindPurchaseByMovementAsync(movement.Id, cancellationToken) is not null)
            return Error.Conflict("ApplyUnappliedFunds.MovementAlreadyPurchased",
                "Incoming Provider Transaction has already funded a Purchase.");

        var balance = await store.GetUnappliedBalanceSnapshotAsync(movement.Id, excludeCaseId: reviewCase.Id, cancellationToken);
        var available = balance.LedgerUnappliedBalance - balance.ApprovedUnresolvedTotal;
        if (reviewCase.Amount.Amount > available)
            return Error.Conflict("ApplyUnappliedFunds.InsufficientUnappliedBalance",
                $"Approved amount ({reviewCase.Amount.Amount}) exceeds remaining unapplied balance ({available}).");

        var now = clock.Now;
        CheckoutSession session;
        var isNewSession = false;

        if (reviewCase.CheckoutSessionId is { } sessionId)
        {
            var lockedSession = await store.LockCheckoutSessionAsync(sessionId, cancellationToken);
            if (lockedSession is null)
                return Error.NotFound("CheckoutSession.NotFound", "Target Checkout Session was not found.");
            session = lockedSession;
        }
        else
        {
            if (reviewCase.TenantId is null || reviewCase.TargetUserId is null || reviewCase.TargetProductId is null
                || reviewCase.TargetPriceId is null || reviewCase.TargetProviderCurrencyRouteId is null)
            {
                return Error.Conflict("PaymentReviewCase.TargetMissing", "Wholly unmatched target intent is incomplete.");
            }

            var existingPending = await store.LockPendingSessionForUserProductAsync(
                reviewCase.TargetUserId.Value, reviewCase.TargetProductId.Value, cancellationToken);
            if (existingPending is not null)
            {
                var expired = existingPending.Expire(now);
                if (expired.IsError) return expired.Errors;
                await store.UpdateCheckoutSessionAsync(existingPending, cancellationToken);
                await store.FlushPendingRowsAsync(cancellationToken);
            }

            var createdSession = CheckoutSession.Create(
                Guid.CreateVersion7(),
                reviewCase.TenantId.Value,
                reviewCase.TargetUserId.Value,
                reviewCase.TargetProductId.Value,
                reviewCase.TargetPriceId.Value,
                reviewCase.TargetProviderCurrencyRouteId.Value,
                now);
            if (createdSession.IsError) return createdSession.Errors;

            session = createdSession.Value;
            await store.AddCheckoutSessionAsync(session, cancellationToken);
            await store.FlushPendingRowsAsync(cancellationToken);
            isNewSession = true;
        }

        var route = await store.GetRouteSnapshotAsync(session.ProviderCurrencyRouteId, cancellationToken);
        var price = await store.GetPriceAsync(session.PriceId, cancellationToken);
        var product = await store.GetProductAsync(session.ProductId, cancellationToken);
        var settings = await store.GetSettingsAsync(session.TenantId, cancellationToken);

        if (route is null || price is null || product is null || settings is null)
            return Error.Conflict("ApplyUnappliedFunds.SnapshotMissing",
                "Target route, Price, Product, and Academy settings must exist.");

        if (!isNewSession && route.ProviderAccountId != reviewCase.ProviderAccountId)
            return Error.Conflict("ApplyUnappliedFunds.ProviderAccountMismatch",
                "Target Checkout Session belongs to a different Provider Account.");

        if (price.Amount != reviewCase.Amount
            || route.IntegrationCurrency != reviewCase.Amount.Currency
            || route.SettlementCurrency != reviewCase.Amount.Currency)
            return Error.Conflict("ApplyUnappliedFunds.PriceMismatch",
                "Target Price and route no longer match the approved review case amount/currency.");

        var completed = session.CompleteFromAppliedReceipt(
            reviewCase.ProviderAccountId,
            route.ProviderAccountId,
            reviewCase.Amount,
            price.Amount,
            now);
        if (completed.IsError) return completed.Errors;

        var purchaseResult = Purchase.CreateFromAppliedReceipt(
            Guid.NewGuid(),
            session.TenantId,
            session.UserId,
            session.ProductId,
            session.PriceId,
            session.Id,
            reviewCase.ProviderAccountId,
            movement,
            product.Title,
            price.Amount,
            price.Amount,
            null,
            settings.CommissionShare,
            movement.OccurredAt);
        if (purchaseResult.IsError) return purchaseResult.Errors;

        var resolutionText = string.IsNullOrWhiteSpace(request.Resolution)
            ? $"Applied {price.Amount.Amount} {price.Amount.Currency} to Purchase {purchaseResult.Value.Id:D}"
            : request.Resolution.Trim();

        var resolved = reviewCase.ResolveApplyUnappliedFunds(resolutionText, now);
        if (resolved.IsError) return resolved.Errors;

        await store.AddPurchaseAsync(purchaseResult.Value, cancellationToken);
        await store.UpdateCheckoutSessionAsync(session, cancellationToken);
        await store.UpdateReviewCaseAsync(reviewCase, cancellationToken);
        // SQL post_ledger_entry validates both Purchase and Resolved PaymentReviewCase immediately.
        await store.FlushPendingRowsAsync(cancellationToken);

        await store.EnsureAcademyPayableAccountAsync(
            session.TenantId, reviewCase.ProviderAccountId, price.Amount.Currency, now, cancellationToken);
        var accounts = await store.GetApplyUnappliedAccountsAsync(
            session.TenantId, reviewCase.ProviderAccountId, price.Amount.Currency, cancellationToken);

        if (!accounts.ContainsKey(LedgerAccountRole.UnappliedFunds)
            || !accounts.ContainsKey(LedgerAccountRole.AcademyPayable)
            || !accounts.ContainsKey(LedgerAccountRole.PlatformRevenue))
        {
            return Error.Conflict("ApplyUnappliedFunds.StructuralAccountsMissing",
                "Required Ledger accounts for ApplyUnappliedFunds are not provisioned.");
        }

        var posting = LedgerPostingFactory.ApplyUnappliedFunds(
            Guid.CreateVersion7(),
            session.TenantId,
            reviewCase.ProviderAccountId,
            movement.Id,
            purchaseResult.Value.Id,
            reviewCase.Id,
            price.Amount,
            settings.CommissionShare,
            accounts[LedgerAccountRole.UnappliedFunds],
            accounts[LedgerAccountRole.AcademyPayable],
            accounts[LedgerAccountRole.PlatformRevenue],
            movement.OccurredAt,
            resolutionText);
        if (posting.IsError) return posting.Errors;

        var ledgerEntryId = await ledgerWriter.PostAsync(posting.Value, cancellationToken);

        await store.AddAuditAsync(
            session.TenantId,
            reviewCase.Id,
            "UnappliedFundsApplied",
            JsonSerializer.Serialize(new
            {
                caseId = reviewCase.Id,
                purchaseId = purchaseResult.Value.Id,
                checkoutSessionId = session.Id,
                incomingProviderTransactionId = movement.Id,
                ledgerEntryId,
                appliedAmount = price.Amount.Amount,
                currency = price.Amount.Currency,
                actorUserId = request.ActorUserId
            }),
            now,
            cancellationToken);

        var metadata = new PurchaseActivationMetadata(product.ItemId, product.ItemType, purchaseResult.Value.ItemTitle);
        await publisher.Publish(new PurchaseActivatedIntegrationEvent(
            Guid.NewGuid(),
            purchaseResult.Value.TenantId,
            purchaseResult.Value.Id,
            purchaseResult.Value.UserId,
            product.TargetResourceArn,
            metadata,
            ledgerEntryId), cancellationToken);

        return new ApplyUnappliedFundsResult(reviewCase.Id, purchaseResult.Value.Id, ledgerEntryId, IsDuplicate: false);
    }
}

public sealed record ReturnUnappliedFundsResult(
    Guid CaseId,
    Guid OutgoingProviderTransactionId,
    Guid LedgerEntryId,
    bool IsDuplicate);

public sealed record ReturnUnappliedFunds(
    Guid CaseId,
    string ExternalTransactionId,
    DateTime OccurredAt,
    string EvidenceReference,
    Guid ActorUserId,
    string? Resolution = null) : ICommand<ReturnUnappliedFundsResult>, ITransactionalCommand;

public sealed class ReturnUnappliedFundsHandler(
    IFinanceReviewStore store,
    ILedgerWriter ledgerWriter,
    IClock clock) : IRequestHandler<ReturnUnappliedFunds, ErrorOr<ReturnUnappliedFundsResult>>
{
    public async Task<ErrorOr<ReturnUnappliedFundsResult>> Handle(
        ReturnUnappliedFunds request,
        CancellationToken cancellationToken)
    {
        var reviewCase = await store.LockReviewCaseAsync(request.CaseId, cancellationToken);
        if (reviewCase is null)
            return Error.NotFound("PaymentReviewCase.NotFound", "Payment Review Case was not found.");

        if (reviewCase.Type != PaymentReviewCaseType.UnappliedReturn)
            return Error.Conflict("PaymentReviewCase.InvalidType",
                "Only UnappliedReturn review cases can be resolved with resolve-return.");

        var normalizedExternalTxId = request.ExternalTransactionId.Trim();

        if (reviewCase.Status == PaymentReviewCaseStatus.Resolved
            && reviewCase.ResolutionProviderTransactionId is { } existingResolutionTxId)
        {
            var existingOutgoing = await store.GetMovementByIdAsync(existingResolutionTxId, cancellationToken);
            var existingEntryId = await store.FindLedgerEntryIdByReviewCaseAsync(reviewCase.Id, cancellationToken);
            if (existingOutgoing is not null
                && string.Equals(existingOutgoing.ExternalTransactionId, normalizedExternalTxId, StringComparison.Ordinal)
                && existingEntryId is { } entryId)
            {
                return new ReturnUnappliedFundsResult(reviewCase.Id, existingResolutionTxId, entryId, IsDuplicate: true);
            }

            return Error.Conflict("PaymentReviewCase.AlreadyResolved",
                "Payment Review Case is already resolved with a different outgoing movement.");
        }

        if (reviewCase.Status != PaymentReviewCaseStatus.Approved)
            return Error.Conflict("PaymentReviewCase.NotApproved",
                $"Payment Review Case must be Approved before resolution (current status: '{reviewCase.Status}').");

        if (reviewCase.ProviderTransactionId is null)
            return Error.Conflict("PaymentReviewCase.MovementMissing", "Incoming Provider Transaction is required.");

        var incomingMovement = await store.LockIncomingMovementAsync(reviewCase.ProviderTransactionId.Value, cancellationToken);
        if (incomingMovement is null)
            return Error.NotFound("PaymentReviewCase.MovementNotFound", "Incoming Provider Transaction was not found.");

        var balance = await store.GetUnappliedBalanceSnapshotAsync(
            incomingMovement.Id, excludeCaseId: reviewCase.Id, cancellationToken);
        var available = balance.LedgerUnappliedBalance - balance.ApprovedUnresolvedTotal;
        if (reviewCase.Amount.Amount > available)
            return Error.Conflict("UnappliedReturn.InsufficientUnappliedBalance",
                $"Return amount ({reviewCase.Amount.Amount}) exceeds remaining unapplied balance ({available}).");

        await store.LockMovementIdentityAsync(reviewCase.ProviderAccountId, normalizedExternalTxId, cancellationToken);
        var existingMovement = await store.FindMovementByExternalIdAsync(
            reviewCase.ProviderAccountId, normalizedExternalTxId, cancellationToken);

        var now = clock.Now;
        ProviderTransaction outgoingMovement;

        if (existingMovement is not null)
        {
            if (existingMovement.Direction != ProviderTransactionDirection.Outgoing
                || existingMovement.Type is not (ProviderTransactionType.Refund or ProviderTransactionType.Transfer))
            {
                return Error.Conflict("UnappliedReturn.OutgoingMovementTypeMismatch",
                    "Existing Provider Transaction does not represent an outgoing return/transfer.");
            }

            if (existingMovement.Amount != reviewCase.Amount)
            {
                return Error.Conflict("UnappliedReturn.OutgoingMovementAmountMismatch",
                    "Existing outgoing Provider Transaction amount/currency does not match the approved return amount.");
            }

            if (await store.IsOutgoingMovementLinkedAsync(existingMovement.Id, cancellationToken))
            {
                return Error.Conflict("UnappliedReturn.OutgoingMovementAlreadyLinked",
                    "This outgoing Provider Transaction is already linked to another case, refund, or settlement.");
            }

            outgoingMovement = existingMovement;
        }
        else
        {
            var zeroFee = Money.Create(0m, reviewCase.Amount.Currency, allowZero: true);
            if (zeroFee.IsError) return zeroFee.Errors;

            var occurredAtUtc = NormalizeUtc(request.OccurredAt);
            var recorded = ProviderTransaction.Record(
                Guid.CreateVersion7(),
                reviewCase.ProviderAccountId,
                null,
                normalizedExternalTxId,
                null,
                null,
                ProviderTransactionType.Refund,
                ProviderTransactionDirection.Outgoing,
                reviewCase.Amount,
                zeroFee.Value,
                occurredAtUtc,
                now);
            if (recorded.IsError) return recorded.Errors;

            outgoingMovement = recorded.Value;
            await store.AddMovementAsync(outgoingMovement, cancellationToken);
        }

        var resolutionText = string.IsNullOrWhiteSpace(request.Resolution)
            ? $"Returned {reviewCase.Amount.Amount} {reviewCase.Amount.Currency} via {normalizedExternalTxId} (evidence: {request.EvidenceReference.Trim()})"
            : request.Resolution.Trim();

        var resolved = reviewCase.ResolveUnappliedReturn(outgoingMovement.Id, resolutionText, now);
        if (resolved.IsError) return resolved.Errors;

        await store.UpdateReviewCaseAsync(reviewCase, cancellationToken);
        // SQL post_ledger_entry validates both outgoing ProviderTransaction and Resolved PaymentReviewCase immediately.
        await store.FlushPendingRowsAsync(cancellationToken);

        var accounts = await store.GetReturnUnappliedAccountsAsync(
            reviewCase.ProviderAccountId, reviewCase.Amount.Currency, cancellationToken);
        if (!accounts.ContainsKey(LedgerAccountRole.UnappliedFunds)
            || !accounts.ContainsKey(LedgerAccountRole.ProviderAsset))
        {
            return Error.Conflict("UnappliedReturn.StructuralAccountsMissing",
                "Required Ledger accounts for ReturnUnappliedFunds are not provisioned.");
        }

        var posting = LedgerPostingFactory.ReturnUnappliedFunds(
            Guid.CreateVersion7(),
            reviewCase.ProviderAccountId,
            outgoingMovement.Id,
            reviewCase.Id,
            reviewCase.Amount,
            accounts[LedgerAccountRole.UnappliedFunds],
            accounts[LedgerAccountRole.ProviderAsset],
            outgoingMovement.OccurredAt,
            resolutionText);
        if (posting.IsError) return posting.Errors;

        var ledgerEntryId = await ledgerWriter.PostAsync(posting.Value, cancellationToken);

        await store.AddAuditAsync(
            reviewCase.TenantId,
            reviewCase.Id,
            "UnappliedFundsReturned",
            JsonSerializer.Serialize(new
            {
                caseId = reviewCase.Id,
                incomingProviderTransactionId = reviewCase.ProviderTransactionId,
                resolutionProviderTransactionId = outgoingMovement.Id,
                externalTransactionId = outgoingMovement.ExternalTransactionId,
                evidenceReference = request.EvidenceReference.Trim(),
                ledgerEntryId,
                returnedAmount = reviewCase.Amount.Amount,
                currency = reviewCase.Amount.Currency,
                actorUserId = request.ActorUserId
            }),
            now,
            cancellationToken);

        return new ReturnUnappliedFundsResult(reviewCase.Id, outgoingMovement.Id, ledgerEntryId, IsDuplicate: false);
    }

    private static DateTime NormalizeUtc(DateTime timestamp)
    {
        var utc = timestamp.Kind == DateTimeKind.Unspecified
            ? DateTime.SpecifyKind(timestamp, DateTimeKind.Utc)
            : timestamp.ToUniversalTime();
        return new DateTime(utc.Ticks - (utc.Ticks % TimeSpan.TicksPerMicrosecond), DateTimeKind.Utc);
    }
}
