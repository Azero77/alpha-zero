using System.Security.Claims;
using AlphaZero.Modules.Payments.Application.Finance;
using AlphaZero.Modules.Payments.Application.Queries;
using AlphaZero.Modules.Payments.Domain.Finance;
using AlphaZero.Modules.Payments.Domain.Providers;
using AlphaZero.Shared.Authorization;
using AlphaZero.Shared.Infrastructure.Tenats;
using ErrorOr;

namespace AlphaZero.Modules.Payments.Presentation.Endpoints;

internal static class PaymentsEndpointContext
{
    public static ProviderAccountDto ToDto(this ProviderConfiguration account) => new(
        account.Id,
        account.Provider.Value,
        account.Environment.ToString(),
        account.ExternalAccountId,
        account.Status.ToString(),
        account.CredentialSecretName,
        account.WebhookSecretName,
        account.CreatedAt,
        account.UpdatedAt,
        account.Routes.Select(ToDto).ToArray());

    public static ProviderRouteDto ToDto(this ProviderCurrencyRoute route) => new(
        route.Id,
        route.ProviderAccountId,
        route.IntegrationCurrency,
        route.SettlementCurrency,
        route.PresentmentMode.ToString(),
        route.IsEnabled,
        route.ShortHoldDays,
        route.ReserveRate,
        route.DisputeHoldDays,
        route.RequiresDailyReconciliation);

    public static Guid? ResolveActorUserId(ClaimsPrincipal user) =>
        user.ToTenantUserDTO()?.UserId ?? user.ToPrincipalDTO()?.PrincipalId;

    public static ErrorOr<Guid> ResolveTenantId(ITenantProvider tenantProvider)
    {
        var tenantId = tenantProvider.GetTenant();
        return tenantId is { } id && id != Guid.Empty
            ? id
            : Error.Unauthorized("Tenant.NotFound", "Tenant context is required.");
    }

    public static ErrorOr<(Guid TenantId, Guid StudentId)> ResolveStudentAndTenant(
        ClaimsPrincipal user,
        ITenantProvider tenantProvider)
    {
        var tenantUser = user.ToTenantUserDTO();
        if (tenantUser is null || tenantUser.UserId == Guid.Empty)
            return Error.Unauthorized("Auth.Unauthorized", "Authenticated student identity is required.");

        var tenantId = tenantProvider.GetTenant();
        if (tenantId is null || tenantId == Guid.Empty)
            return Error.Unauthorized("Tenant.NotFound", "Tenant context is required.");

        if (tenantUser.TenantId is { } claimTenantId && claimTenantId != Guid.Empty && claimTenantId != tenantId.Value)
            return Error.Forbidden("Tenant.Mismatch", "Authenticated student does not belong to this tenant.");

        return (tenantId.Value, tenantUser.UserId);
    }

    public static ErrorOr<Guid?> ResolveOptionalStaffTenantScope(ClaimsPrincipal user, Guid? requestedTenantId)
    {
        var claimTenantId = user.ToTenantUserDTO()?.TenantId ?? user.ToPrincipalDTO()?.TenantId;
        if (claimTenantId is { } boundTenantId && boundTenantId != Guid.Empty)
        {
            if (requestedTenantId is null || requestedTenantId == Guid.Empty)
                return Error.Forbidden("Tenant.ScopeRequired", "Tenant-scoped actor must specify their tenant.");
            if (requestedTenantId.Value != boundTenantId)
                return Error.Forbidden("Tenant.Mismatch", "Requested tenant does not match caller tenant.");
            return boundTenantId;
        }

        return requestedTenantId is { } reqTenant && reqTenant != Guid.Empty
            ? ErrorOrFactory.From<Guid?>(reqTenant)
            : ErrorOrFactory.From<Guid?>(null);
    }

    public static PaymentReviewCaseDto ToDto(this PaymentReviewCase reviewCase) => new(
        reviewCase.Id,
        reviewCase.TenantId,
        reviewCase.ProviderAccountId,
        reviewCase.PayableAccountId,
        reviewCase.CheckoutSessionId,
        reviewCase.TargetUserId,
        reviewCase.TargetProductId,
        reviewCase.TargetPriceId,
        reviewCase.TargetProviderCurrencyRouteId,
        reviewCase.PurchaseId,
        reviewCase.ProviderTransactionId,
        reviewCase.ResolutionProviderTransactionId,
        reviewCase.Amount.Amount,
        reviewCase.Amount.Currency,
        reviewCase.Type.ToString(),
        reviewCase.Status.ToString(),
        reviewCase.OpenedByUserId,
        reviewCase.ApprovedByUserId,
        reviewCase.ProviderSupportReference,
        reviewCase.EvidenceReference,
        reviewCase.Resolution,
        reviewCase.CreatedAt,
        reviewCase.ResolvedAt);
}
