using AlphaZero.Modules.Payments.Application.Checkout;
using AlphaZero.Modules.Payments.Application.Reconciliation;
using AlphaZero.Modules.Payments.Application.Webhooks;
using AlphaZero.Modules.Payments.Domain.Providers;
using AlphaZero.Modules.Payments.Domain.Reconciliation;
using ErrorOr;

namespace AlphaZero.Modules.Payments.Application.Providers;

public sealed record ProviderReconciliationOutcome(
    ReconciliationRunStatus Status,
    string? CountsJson,
    IReadOnlyList<NewReconciliationFinding> Findings);

public interface IProviderReconciler
{
    string ProviderName { get; }
    Task<ErrorOr<ProviderReconciliationOutcome>> ReconcileAsync(
        Guid providerAccountId,
        ReconciliationRunKind kind,
        CancellationToken cancellationToken);
}

public interface IRefundProvider
{
    string ProviderName { get; }
}

public interface IProviderCapabilityRegistry
{
    bool IsProviderRegistered(string providerName);
    ErrorOr<ICheckoutProvider> ResolveCheckoutProvider(ProviderName providerName);
    ErrorOr<IProviderEventNormalizer> ResolveEventNormalizer(ProviderName providerName);
    ErrorOr<IProviderReconciler> ResolveReconciler(ProviderName providerName);
    ErrorOr<IRefundProvider> ResolveRefundProvider(ProviderName providerName);
    bool SupportsCurrencyRoute(
        ProviderName providerName,
        string integrationCurrency,
        string settlementCurrency,
        PresentmentMode presentmentMode);
}
