using AlphaZero.Modules.Payments.Application.Providers;
using AlphaZero.Modules.Payments.Application.Reconciliation;
using AlphaZero.Modules.Payments.Domain.Providers;
using AlphaZero.Modules.Payments.Domain.Settings;
using AlphaZero.Shared.Application;
using AlphaZero.Shared.Domain;
using ErrorOr;
using MediatR;

namespace AlphaZero.Modules.Payments.Application.Settings;

public interface IPaymentConfigurationRepository
{
    Task<AcademyPaymentSettings?> GetSettingsAsync(Guid tenantId, CancellationToken cancellationToken);
    Task AddSettingsAsync(AcademyPaymentSettings settings, CancellationToken cancellationToken);
    Task UpdateSettingsAsync(AcademyPaymentSettings settings, CancellationToken cancellationToken);
    Task EnsureAcademyPayableAccountsAsync(Guid tenantId, DateTime now, CancellationToken cancellationToken);
    Task<bool> ProviderExistsAsync(ProviderName provider, CancellationToken cancellationToken);
    Task<IReadOnlyList<string>> GetEnabledProviderNamesAsync(CancellationToken cancellationToken);
    Task<ProviderConfiguration?> GetProviderConfigurationAsync(Guid providerAccountId, CancellationToken cancellationToken);
    Task AddProviderConfigurationAsync(ProviderConfiguration configuration, CancellationToken cancellationToken);
    Task UpdateProviderConfigurationAsync(ProviderConfiguration configuration, CancellationToken cancellationToken);
    Task EnsureStructuralLedgerAccountsAsync(Guid providerAccountId, ProviderName provider, string currency,
        DateTime now, CancellationToken cancellationToken);
}

public sealed record UpdateAcademyPaymentSettings(Guid TenantId, bool OnlineSellingEnabled, decimal CommissionShare,
    short? RefundWindowDays, Guid ActorUserId) : ICommand<AcademyPaymentSettings>, ITransactionalCommand;

public sealed class UpdateAcademyPaymentSettingsHandler(IPaymentConfigurationRepository repository, IClock clock)
    : IRequestHandler<UpdateAcademyPaymentSettings, ErrorOr<AcademyPaymentSettings>>
{
    public async Task<ErrorOr<AcademyPaymentSettings>> Handle(UpdateAcademyPaymentSettings request, CancellationToken cancellationToken)
    {
        var settings = await repository.GetSettingsAsync(request.TenantId, cancellationToken);
        AcademyPaymentSettings result;
        if (settings is null)
        {
            var created = AcademyPaymentSettings.CreatePolicy(Guid.NewGuid(), request.TenantId,
                request.OnlineSellingEnabled, request.CommissionShare, request.RefundWindowDays,
                request.ActorUserId, clock.Now);
            if (created.IsError) return created.Errors;
            await repository.AddSettingsAsync(created.Value, cancellationToken);
            result = created.Value;
        }
        else
        {
            var update = settings.UpdatePolicy(request.OnlineSellingEnabled, request.CommissionShare,
                request.RefundWindowDays, request.ActorUserId, clock.Now);
            if (update.IsError) return update.Errors;
            await repository.UpdateSettingsAsync(settings, cancellationToken);
            result = settings;
        }

        if (request.OnlineSellingEnabled)
            await repository.EnsureAcademyPayableAccountsAsync(request.TenantId, clock.Now, cancellationToken);

        return result;
    }
}

public sealed record ConfigureProviderAccount(Guid Id, string ProviderName, ProviderEnvironment Environment,
    string ExternalAccountId, ProviderAccountStatus Status, string CredentialSecretName, string WebhookSecretName)
    : ICommand<ProviderConfiguration>, ITransactionalCommand;

public sealed class ConfigureProviderAccountHandler(IPaymentConfigurationRepository repository, IClock clock)
    : IRequestHandler<ConfigureProviderAccount, ErrorOr<ProviderConfiguration>>
{
    public async Task<ErrorOr<ProviderConfiguration>> Handle(ConfigureProviderAccount request, CancellationToken cancellationToken)
    {
        var provider = ProviderName.Create(request.ProviderName);
        if (provider.IsError) return provider.Errors;
        if (!await repository.ProviderExistsAsync(provider.Value, cancellationToken))
            return Error.Conflict("Provider.Disabled", "Provider is not registered and enabled in Payments.");
        var account = ProviderConfiguration.ConfigureAccount(request.Id, provider.Value, request.Environment,
            request.ExternalAccountId, request.Status, request.CredentialSecretName, request.WebhookSecretName, clock.Now);
        if (account.IsError) return account.Errors;
        await repository.AddProviderConfigurationAsync(account.Value, cancellationToken);
        return account.Value;
    }
}

public sealed record SetProviderAccountStatus(Guid ProviderAccountId, ProviderAccountStatus Status)
    : ICommand<ProviderConfiguration>, ITransactionalCommand;

public sealed class SetProviderAccountStatusHandler(
    IPaymentConfigurationRepository repository,
    IReconciliationStore reconciliationStore,
    IClock clock)
    : IRequestHandler<SetProviderAccountStatus, ErrorOr<ProviderConfiguration>>
{
    public async Task<ErrorOr<ProviderConfiguration>> Handle(SetProviderAccountStatus request,
        CancellationToken cancellationToken)
    {
        var configuration = await repository.GetProviderConfigurationAsync(request.ProviderAccountId, cancellationToken);
        if (configuration is null) return Error.NotFound("ProviderAccount.NotFound", "Provider Account was not found.");

        var hasUnresolvedCritical = request.Status == ProviderAccountStatus.Active
            && configuration.Status != ProviderAccountStatus.Active
            && await reconciliationStore.HasUnresolvedCriticalHealthOrDriftFindingsAsync(
                configuration.Id, cancellationToken);

        var result = configuration.SetAccountStatus(request.Status, clock.Now, hasUnresolvedCritical);
        if (result.IsError) return result.Errors;
        await repository.UpdateProviderConfigurationAsync(configuration, cancellationToken);
        return configuration;
    }
}

public sealed record ConfigureProviderCurrencyRoute(Guid ProviderAccountId, Guid RouteId, string IntegrationCurrency,
    string SettlementCurrency, PresentmentMode PresentmentMode, bool Enabled, short ShortHoldDays,
    decimal ReserveRate, short DisputeHoldDays, bool RequiresDailyReconciliation)
    : ICommand<ProviderCurrencyRoute>, ITransactionalCommand;

public sealed class ConfigureProviderCurrencyRouteHandler(
    IPaymentConfigurationRepository repository,
    IProviderCapabilityRegistry capabilities,
    IClock clock)
    : IRequestHandler<ConfigureProviderCurrencyRoute, ErrorOr<ProviderCurrencyRoute>>
{
    public async Task<ErrorOr<ProviderCurrencyRoute>> Handle(ConfigureProviderCurrencyRoute request, CancellationToken cancellationToken)
    {
        var configuration = await repository.GetProviderConfigurationAsync(request.ProviderAccountId, cancellationToken);
        if (configuration is null) return Error.NotFound("ProviderAccount.NotFound", "Provider Account was not found.");

        var adapterSupportsRoute = capabilities.SupportsCurrencyRoute(
            configuration.Provider,
            request.IntegrationCurrency,
            request.SettlementCurrency,
            request.PresentmentMode);

        var route = configuration.ConfigureCurrencyRoute(request.RouteId, request.IntegrationCurrency,
            request.SettlementCurrency, request.PresentmentMode, request.Enabled, request.ShortHoldDays,
            request.ReserveRate, request.DisputeHoldDays, request.RequiresDailyReconciliation,
            adapterSupportsRoute, clock.Now);
        if (route.IsError) return route.Errors;

        await repository.UpdateProviderConfigurationAsync(configuration, cancellationToken);

        if (route.Value.IsEnabled)
        {
            await repository.EnsureStructuralLedgerAccountsAsync(
                configuration.Id,
                configuration.Provider,
                route.Value.SettlementCurrency,
                clock.Now,
                cancellationToken);
        }

        return route.Value;
    }
}

public sealed record DisableProviderCurrencyRoute(Guid ProviderAccountId, Guid RouteId)
    : ICommand<Success>, ITransactionalCommand;

public sealed class DisableProviderCurrencyRouteHandler(IPaymentConfigurationRepository repository, IClock clock)
    : IRequestHandler<DisableProviderCurrencyRoute, ErrorOr<Success>>
{
    public async Task<ErrorOr<Success>> Handle(DisableProviderCurrencyRoute request,
        CancellationToken cancellationToken)
    {
        var configuration = await repository.GetProviderConfigurationAsync(request.ProviderAccountId, cancellationToken);
        if (configuration is null) return Error.NotFound("ProviderAccount.NotFound", "Provider Account was not found.");
        var disabled = configuration.DisableCurrencyRoute(request.RouteId, clock.Now);
        if (disabled.IsError) return disabled.Errors;
        await repository.UpdateProviderConfigurationAsync(configuration, cancellationToken);
        return disabled;
    }
}
