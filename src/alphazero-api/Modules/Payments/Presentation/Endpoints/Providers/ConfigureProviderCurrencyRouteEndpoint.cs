using AlphaZero.Modules.Payments.Application.Queries;
using AlphaZero.Modules.Payments.Application.Settings;
using AlphaZero.Modules.Payments.Domain.Providers;
using AlphaZero.Shared.Authorization;
using AlphaZero.Shared.Domain;
using AlphaZero.Shared.Presentation.Extensions;
using ErrorOr;
using FastEndpoints;
using Microsoft.AspNetCore.Http;

namespace AlphaZero.Modules.Payments.Presentation.Endpoints.Providers;

public sealed record ConfigureProviderCurrencyRouteRequest
{
    public Guid Id { get; init; }
    public Guid? RouteId { get; init; }
    public string IntegrationCurrency { get; init; } = string.Empty;
    public string SettlementCurrency { get; init; } = string.Empty;
    public string PresentmentMode { get; init; } = nameof(Domain.Providers.PresentmentMode.Exact);
    public bool Enabled { get; init; }
    public short ShortHoldDays { get; init; }
    public decimal ReserveRate { get; init; }
    public short DisputeHoldDays { get; init; }
    public bool RequiresDailyReconciliation { get; init; }
}

public sealed class ConfigureProviderCurrencyRouteEndpoint(PaymentsModule module)
    : Endpoint<ConfigureProviderCurrencyRouteRequest, ProviderRouteDto>
{
    public override void Configure()
    {
        Post("/payments/provider-accounts/{Id:guid}/routes");
        this.AccessControl("payments:ManageProviders", _ => ResourceArn.AppUrn);
        Description(d => d.WithTags("Payments - Providers"));
    }

    public override async Task HandleAsync(ConfigureProviderCurrencyRouteRequest req, CancellationToken ct)
    {
        if (!Enum.TryParse<PresentmentMode>(req.PresentmentMode, ignoreCase: true, out var presentmentMode))
        {
            await this.SendErrorResponseAsync(
                [Error.Validation("ProviderCurrencyRoute.PresentmentMode", "PresentmentMode must be Exact or Adaptive.")], ct);
            return;
        }

        var routeId = req.RouteId is { } provided && provided != Guid.Empty ? provided : Guid.CreateVersion7();
        var integrationCurrency = (req.IntegrationCurrency ?? string.Empty).Trim().ToUpperInvariant();
        var settlementCurrency = (req.SettlementCurrency ?? string.Empty).Trim().ToUpperInvariant();

        var result = await module.Send(new ConfigureProviderCurrencyRoute(
            req.Id,
            routeId,
            integrationCurrency,
            settlementCurrency,
            presentmentMode,
            req.Enabled,
            req.ShortHoldDays,
            req.ReserveRate,
            req.DisputeHoldDays,
            req.RequiresDailyReconciliation), ct);
        if (result.IsError)
        {
            await this.SendErrorResponseAsync(result.Errors, ct);
            return;
        }

        await Send.OkAsync(result.Value.ToDto(), ct);
    }
}
