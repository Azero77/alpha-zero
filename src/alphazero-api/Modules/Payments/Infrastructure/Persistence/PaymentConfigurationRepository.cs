using AlphaZero.Modules.Payments.Application.Settings;
using AlphaZero.Modules.Payments.Domain.Providers;
using AlphaZero.Modules.Payments.Domain.Settings;
using AlphaZero.Modules.Payments.Infrastructure.Persistence.Generated.Entities;
using Microsoft.EntityFrameworkCore;

namespace AlphaZero.Modules.Payments.Infrastructure.Persistence;

public sealed class PaymentConfigurationRepository(AppDbContext context) : IPaymentConfigurationRepository
{
    public async Task<AcademyPaymentSettings?> GetSettingsAsync(Guid tenantId, CancellationToken cancellationToken)
    {
        var row = await context.AcademyPaymentSettings.SingleOrDefaultAsync(settings => settings.TenantId == tenantId, cancellationToken);
        return row is null ? null : AcademyPaymentSettings.Reconstitute(row.Id, row.TenantId, row.OnlineSellingEnabled,
            row.CommissionShare, row.RefundWindowDays, row.UpdatedByUserId, row.CreatedAt, row.UpdatedAt);
    }

    public async Task AddSettingsAsync(AcademyPaymentSettings settings, CancellationToken cancellationToken) =>
        await context.AcademyPaymentSettings.AddAsync(new AcademyPaymentSettingDataModel
        {
            Id = settings.Id, TenantId = settings.TenantId, OnlineSellingEnabled = settings.OnlineSellingEnabled,
            CommissionShare = settings.CommissionShare, RefundWindowDays = settings.RefundWindowDays,
            UpdatedByUserId = settings.UpdatedByUserId, CreatedAt = settings.CreatedAt, UpdatedAt = settings.UpdatedAt
        }, cancellationToken);

    public Task UpdateSettingsAsync(AcademyPaymentSettings settings, CancellationToken cancellationToken)
    {
        var row = context.AcademyPaymentSettings.Local.SingleOrDefault(candidate => candidate.Id == settings.Id);
        if (row is null)
        {
            row = new AcademyPaymentSettingDataModel { Id = settings.Id };
            context.AcademyPaymentSettings.Attach(row);
        }
        row.OnlineSellingEnabled = settings.OnlineSellingEnabled;
        row.CommissionShare = settings.CommissionShare;
        row.RefundWindowDays = settings.RefundWindowDays;
        row.UpdatedByUserId = settings.UpdatedByUserId;
        row.UpdatedAt = settings.UpdatedAt;
        context.Entry(row).Property(candidate => candidate.OnlineSellingEnabled).IsModified = true;
        context.Entry(row).Property(candidate => candidate.CommissionShare).IsModified = true;
        context.Entry(row).Property(candidate => candidate.RefundWindowDays).IsModified = true;
        context.Entry(row).Property(candidate => candidate.UpdatedByUserId).IsModified = true;
        context.Entry(row).Property(candidate => candidate.UpdatedAt).IsModified = true;
        return Task.CompletedTask;
    }

    public Task<bool> ProviderExistsAsync(ProviderName provider, CancellationToken cancellationToken) =>
        context.PaymentProviders.AnyAsync(candidate => candidate.Name == provider.Value && candidate.IsEnabled, cancellationToken);

    public async Task<IReadOnlyList<string>> GetEnabledProviderNamesAsync(CancellationToken cancellationToken) =>
        await context.PaymentProviders.AsNoTracking()
            .Where(provider => provider.IsEnabled)
            .Select(provider => provider.Name)
            .ToListAsync(cancellationToken);

    public async Task EnsureAcademyPayableAccountsAsync(Guid tenantId, DateTime now, CancellationToken cancellationToken)
    {
        await context.Database.ExecuteSqlInterpolatedAsync($"""
            INSERT INTO "Payments"."LedgerAccounts"
                ("Id", "Name", "Role", "Type", "Currency", "TenantId", "ProviderAccountId", "IsActive", "CreatedAt")
            SELECT gen_random_uuid(), 'Academy Payable', 'AcademyPayable', 'Liability', r."SettlementCurrency", {tenantId}, r."ProviderAccountId", true, {now}
            FROM (
                SELECT DISTINCT "ProviderAccountId", "SettlementCurrency"
                FROM "Payments"."ProviderCurrencyRoutes"
                WHERE "IsEnabled" = true
            ) r
            ON CONFLICT ("TenantId", "ProviderAccountId", "Currency")
                WHERE "Role" = 'AcademyPayable'
            DO NOTHING;
            """, cancellationToken);
    }

    public async Task EnsureStructuralLedgerAccountsAsync(Guid providerAccountId, ProviderName provider, string currency,
        DateTime now, CancellationToken cancellationToken)
    {
        var assetName = provider.Value switch
        {
            "sham-cash" => "ShamCash Wallet",
            "stripe" => "Stripe Clearing",
            _ => $"{provider.Value} Asset"
        };

        await context.Database.ExecuteSqlInterpolatedAsync($"""
            INSERT INTO "Payments"."LedgerAccounts"
                ("Id", "Name", "Role", "Type", "Currency", "TenantId", "ProviderAccountId", "IsActive", "CreatedAt")
            VALUES
                ({Guid.CreateVersion7()}, {assetName}, 'ProviderAsset', 'Asset', {currency}, NULL, {providerAccountId}, true, {now}),
                ({Guid.CreateVersion7()}, 'Platform Revenue', 'PlatformRevenue', 'Income', {currency}, NULL, {providerAccountId}, true, {now}),
                ({Guid.CreateVersion7()}, 'Provider Fees', 'ProviderFees', 'Expense', {currency}, NULL, {providerAccountId}, true, {now}),
                ({Guid.CreateVersion7()}, 'Unapplied Funds', 'UnappliedFunds', 'Liability', {currency}, NULL, {providerAccountId}, true, {now})
            ON CONFLICT ("Role", "ProviderAccountId", "Currency")
                WHERE "TenantId" IS NULL AND "ProviderAccountId" IS NOT NULL
            DO NOTHING;
            """, cancellationToken);
    }

    public async Task<ProviderConfiguration?> GetProviderConfigurationAsync(Guid providerAccountId, CancellationToken cancellationToken)
    {
        var row = await context.ProviderAccounts.Include(account => account.ProviderCurrencyRoutes)
            .SingleOrDefaultAsync(account => account.Id == providerAccountId, cancellationToken);
        if (row is null) return null;
        var provider = ProviderName.Create(row.ProviderName).Value;
        var routes = row.ProviderCurrencyRoutes.Select(route => ProviderCurrencyRoute.Create(route.Id, route.ProviderAccountId,
            route.IntegrationCurrency, route.SettlementCurrency, Enum.Parse<PresentmentMode>(route.PresentmentMode),
            route.IsEnabled, route.ShortHoldDays, route.ReserveRate, route.DisputeHoldDays,
            route.RequiresDailyReconciliation, adapterSupportsRoute: true).Value);
        return ProviderConfiguration.Reconstitute(row.Id, provider, Enum.Parse<ProviderEnvironment>(row.Environment),
            row.ExternalAccountId, Enum.Parse<ProviderAccountStatus>(row.Status), row.CredentialSecretName,
            row.WebhookSecretName, routes, row.CreatedAt, row.UpdatedAt);
    }

    public async Task AddProviderConfigurationAsync(ProviderConfiguration configuration, CancellationToken cancellationToken) =>
        await context.ProviderAccounts.AddAsync(new ProviderAccountDataModel
        {
            Id = configuration.Id, ProviderName = configuration.Provider.Value, Environment = configuration.Environment.ToString(),
            ExternalAccountId = configuration.ExternalAccountId, Status = configuration.Status.ToString(),
            CredentialSecretName = configuration.CredentialSecretName, WebhookSecretName = configuration.WebhookSecretName,
            CreatedAt = configuration.CreatedAt, UpdatedAt = configuration.UpdatedAt
        }, cancellationToken);

    public Task UpdateProviderConfigurationAsync(ProviderConfiguration configuration, CancellationToken cancellationToken)
    {
        var account = context.ProviderAccounts.Local.SingleOrDefault(candidate => candidate.Id == configuration.Id);
        if (account is null)
        {
            account = new ProviderAccountDataModel { Id = configuration.Id };
            context.ProviderAccounts.Attach(account);
        }
        account.Status = configuration.Status.ToString();
        account.UpdatedAt = configuration.UpdatedAt;
        context.Entry(account).Property(candidate => candidate.Status).IsModified = true;
        context.Entry(account).Property(candidate => candidate.UpdatedAt).IsModified = true;
        foreach (var route in configuration.Routes)
        {
            var routeRow = context.ProviderCurrencyRoutes.Local.SingleOrDefault(candidate => candidate.Id == route.Id);
            if (routeRow is null)
            {
                routeRow = new ProviderCurrencyRouteDataModel
                {
                    Id = route.Id, ProviderAccountId = configuration.Id, IntegrationCurrency = route.IntegrationCurrency,
                    SettlementCurrency = route.SettlementCurrency, PresentmentMode = route.PresentmentMode.ToString(),
                    IsEnabled = route.IsEnabled, ShortHoldDays = route.ShortHoldDays, ReserveRate = route.ReserveRate,
                    DisputeHoldDays = route.DisputeHoldDays, RequiresDailyReconciliation = route.RequiresDailyReconciliation
                };
                context.ProviderCurrencyRoutes.Add(routeRow);
            }
            else
            {
                routeRow.SettlementCurrency = route.SettlementCurrency;
                routeRow.PresentmentMode = route.PresentmentMode.ToString();
                routeRow.IsEnabled = route.IsEnabled;
                routeRow.ShortHoldDays = route.ShortHoldDays;
                routeRow.ReserveRate = route.ReserveRate;
                routeRow.DisputeHoldDays = route.DisputeHoldDays;
                routeRow.RequiresDailyReconciliation = route.RequiresDailyReconciliation;
                context.Entry(routeRow).Property(candidate => candidate.SettlementCurrency).IsModified = true;
                context.Entry(routeRow).Property(candidate => candidate.PresentmentMode).IsModified = true;
                context.Entry(routeRow).Property(candidate => candidate.IsEnabled).IsModified = true;
                context.Entry(routeRow).Property(candidate => candidate.ShortHoldDays).IsModified = true;
                context.Entry(routeRow).Property(candidate => candidate.ReserveRate).IsModified = true;
                context.Entry(routeRow).Property(candidate => candidate.DisputeHoldDays).IsModified = true;
                context.Entry(routeRow).Property(candidate => candidate.RequiresDailyReconciliation).IsModified = true;
            }
        }
        return Task.CompletedTask;
    }
}
