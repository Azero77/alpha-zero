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

public sealed record SetProviderAccountStatusRequest
{
    public Guid Id { get; init; }
    public string Status { get; init; } = string.Empty;
}

public sealed class SetProviderAccountStatusEndpoint(PaymentsModule module)
    : Endpoint<SetProviderAccountStatusRequest, ProviderAccountDto>
{
    public override void Configure()
    {
        Patch("/payments/provider-accounts/{Id:guid}/status");
        this.AccessControl("payments:ManageProviders", _ => ResourceArn.AppUrn);
        Description(d => d.WithTags("Payments - Providers"));
    }

    public override async Task HandleAsync(SetProviderAccountStatusRequest req, CancellationToken ct)
    {
        if (!Enum.TryParse<ProviderAccountStatus>(req.Status, ignoreCase: true, out var status))
        {
            await this.SendErrorResponseAsync(
                [Error.Validation("ProviderAccount.Status", "Status must be Active, Degraded, or Disabled.")], ct);
            return;
        }

        var result = await module.Send(new SetProviderAccountStatus(req.Id, status), ct);
        if (result.IsError)
        {
            await this.SendErrorResponseAsync(result.Errors, ct);
            return;
        }

        await Send.OkAsync(result.Value.ToDto(), ct);
    }
}
