using AlphaZero.Modules.Payments.Application.Catalog;
using AlphaZero.Modules.Payments.Application.Checkout;
using AlphaZero.Modules.Payments.Application.Settings;
using FluentValidation;

namespace AlphaZero.Modules.Payments.Application.Validators;

public sealed class CreatePriceValidator : AbstractValidator<CreatePrice>
{
    public CreatePriceValidator()
    {
        RuleFor(x => x.TenantId).NotEmpty();
        RuleFor(x => x.ProductId).NotEmpty();
        RuleFor(x => x.Amount).GreaterThan(0);
        RuleFor(x => x.Currency).NotEmpty().Length(3);
        RuleFor(x => x.CreatedByUserId).NotEmpty();
    }
}

public sealed class ArchivePriceValidator : AbstractValidator<ArchivePrice>
{
    public ArchivePriceValidator()
    {
        RuleFor(x => x.TenantId).NotEmpty();
        RuleFor(x => x.PriceId).NotEmpty();
    }
}

public sealed class UpdateAcademyPaymentSettingsValidator : AbstractValidator<UpdateAcademyPaymentSettings>
{
    public UpdateAcademyPaymentSettingsValidator()
    {
        RuleFor(x => x.TenantId).NotEmpty();
        RuleFor(x => x.CommissionShare).InclusiveBetween(0m, 1m);
        RuleFor(x => x.RefundWindowDays).InclusiveBetween((short)0, (short)365).When(x => x.RefundWindowDays.HasValue);
        RuleFor(x => x.ActorUserId).NotEmpty();
    }
}

public sealed class ConfigureProviderAccountValidator : AbstractValidator<ConfigureProviderAccount>
{
    public ConfigureProviderAccountValidator()
    {
        RuleFor(x => x.Id).NotEmpty();
        RuleFor(x => x.ProviderName).NotEmpty().MaximumLength(32);
        RuleFor(x => x.ExternalAccountId).NotEmpty().MaximumLength(255);
        RuleFor(x => x.CredentialSecretName).NotEmpty().MaximumLength(255);
        RuleFor(x => x.WebhookSecretName).NotEmpty().MaximumLength(255);
    }
}

public sealed class SetProviderAccountStatusValidator : AbstractValidator<SetProviderAccountStatus>
{
    public SetProviderAccountStatusValidator()
    {
        RuleFor(x => x.ProviderAccountId).NotEmpty();
    }
}

public sealed class ConfigureProviderCurrencyRouteValidator : AbstractValidator<ConfigureProviderCurrencyRoute>
{
    public ConfigureProviderCurrencyRouteValidator()
    {
        RuleFor(x => x.ProviderAccountId).NotEmpty();
        RuleFor(x => x.RouteId).NotEmpty();
        RuleFor(x => x.IntegrationCurrency).NotEmpty().Length(3);
        RuleFor(x => x.SettlementCurrency).NotEmpty().Length(3);
        RuleFor(x => x.ShortHoldDays).GreaterThanOrEqualTo((short)0);
        RuleFor(x => x.DisputeHoldDays).GreaterThanOrEqualTo((short)0);
        RuleFor(x => x.ReserveRate).InclusiveBetween(0m, 1m);
    }
}

public sealed class DisableProviderCurrencyRouteValidator : AbstractValidator<DisableProviderCurrencyRoute>
{
    public DisableProviderCurrencyRouteValidator()
    {
        RuleFor(x => x.ProviderAccountId).NotEmpty();
        RuleFor(x => x.RouteId).NotEmpty();
    }
}

public sealed class GetAvailableCheckoutMethodsValidator : AbstractValidator<GetAvailableCheckoutMethods>
{
    public GetAvailableCheckoutMethodsValidator()
    {
        RuleFor(x => x.TenantId).NotEmpty();
        RuleFor(x => x.UserId).NotEmpty();
        RuleFor(x => x.ProductId).NotEmpty();
        RuleFor(x => x.PriceId).NotEmpty();
    }
}

public sealed class CreateCheckoutSessionValidator : AbstractValidator<CreateCheckoutSession>
{
    public CreateCheckoutSessionValidator()
    {
        RuleFor(x => x.TenantId).NotEmpty();
        RuleFor(x => x.UserId).NotEmpty();
        RuleFor(x => x.ProductId).NotEmpty();
        RuleFor(x => x.PriceId).NotEmpty();
        RuleFor(x => x.ProviderCurrencyRouteId).NotEmpty();
    }
}
