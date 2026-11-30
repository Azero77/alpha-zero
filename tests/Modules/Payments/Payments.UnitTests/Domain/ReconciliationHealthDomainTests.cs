using AlphaZero.Modules.Payments.Domain.Providers;
using AlphaZero.Modules.Payments.Domain.Reconciliation;
using FluentAssertions;
using Xunit;

namespace Payments.UnitTests.Domain;

public sealed class ReconciliationHealthDomainTests
{
    [Fact]
    public void SetAccountStatus_blocks_degraded_to_active_when_unresolved_critical_findings_exist()
    {
        var account = ProviderConfiguration.ConfigureAccount(
            Guid.NewGuid(),
            ProviderName.Create("sham-cash").Value,
            ProviderEnvironment.Test,
            "acc_123",
            ProviderAccountStatus.Degraded,
            "cred-secret",
            "hook-secret",
            DateTime.UtcNow).Value;

        var result = account.SetAccountStatus(
            ProviderAccountStatus.Active,
            DateTime.UtcNow,
            hasUnresolvedCriticalHealthOrDriftFindings: true);

        result.IsError.Should().BeTrue();
        result.FirstError.Code.Should().Be("ProviderAccount.UnresolvedCriticalFindings");
        account.Status.Should().Be(ProviderAccountStatus.Degraded);
    }

    [Fact]
    public void SetAccountStatus_allows_degraded_to_active_when_zero_unresolved_critical_findings_remain()
    {
        var account = ProviderConfiguration.ConfigureAccount(
            Guid.NewGuid(),
            ProviderName.Create("sham-cash").Value,
            ProviderEnvironment.Test,
            "acc_123",
            ProviderAccountStatus.Degraded,
            "cred-secret",
            "hook-secret",
            DateTime.UtcNow).Value;

        var result = account.SetAccountStatus(
            ProviderAccountStatus.Active,
            DateTime.UtcNow,
            hasUnresolvedCriticalHealthOrDriftFindings: false);

        result.IsError.Should().BeFalse();
        account.Status.Should().Be(ProviderAccountStatus.Active);
    }

    [Theory]
    [InlineData("ShamCash.AuthenticationFailed", "AuthInvalid")]
    [InlineData("ShamCash.AUTH_INVALID", "AuthInvalid")]
    [InlineData("ShamCash.SHAMCASH_SESSION_EXPIRED", "ShamCashSessionExpired")]
    [InlineData("ShamCash.SUBSCRIPTION_UNAVAILABLE", "SubscriptionUnavailable")]
    [InlineData("ShamCash.PAID_SUBSCRIPTION_REQUIRED", "PaidSubscriptionRequired")]
    [InlineData("ShamCash.RECEIVER_ADDRESS_UNAVAILABLE", "ReceiverAddressUnavailable")]
    public void EvaluateUpstreamError_maps_known_shamcash_health_codes_to_critical_finding_kinds(
        string errorCode,
        string expectedFindingKind)
    {
        var finding = ShamCashHealthEvaluator.EvaluateUpstreamError(errorCode, "upstream error");

        finding.Should().NotBeNull();
        finding!.Severity.Should().Be(ReconciliationFindingSeverity.Critical);
        finding.Kind.Should().Be(expectedFindingKind);
    }

    [Fact]
    public void EvaluateAccountSnapshot_returns_healthy_when_active_valid_paid_and_address_present()
    {
        var now = new DateTime(2026, 11, 30, 12, 0, 0, DateTimeKind.Utc);
        var findings = ShamCashHealthEvaluator.EvaluateAccountSnapshot(
            status: "active",
            providerSessionStatus: "valid",
            subscriptionType: "paid",
            subscriptionExpiresAtUtc: now.AddDays(10),
            address: "0123456789abcdef",
            utcNow: now);

        findings.Should().BeEmpty();
    }

    [Fact]
    public void EvaluateAccountSnapshot_flags_expired_session_unpaid_subscription_and_missing_address()
    {
        var now = new DateTime(2026, 11, 30, 12, 0, 0, DateTimeKind.Utc);
        var findings = ShamCashHealthEvaluator.EvaluateAccountSnapshot(
            status: "active",
            providerSessionStatus: "expired",
            subscriptionType: "free_trial",
            subscriptionExpiresAtUtc: now.AddMinutes(-1),
            address: null,
            utcNow: now);

        findings.Select(f => f.Kind).Should().Contain([
            "ShamCashSessionExpired",
            "PaidSubscriptionRequired",
            "SubscriptionUnavailable",
            "ReceiverAddressUnavailable"
        ]);
        findings.Should().OnlyContain(f => f.Severity == ReconciliationFindingSeverity.Critical);
    }

    [Fact]
    public void EvaluateBalanceDrift_enforces_zero_tolerance_against_available_plus_blocked()
    {
        var exact = ShamCashHealthEvaluator.EvaluateBalanceDrift("SYP", ledgerBalance: 25000m, providerAvailable: 20000m, providerBlocked: 5000m);
        exact.Should().BeNull();

        var drift = ShamCashHealthEvaluator.EvaluateBalanceDrift("USD", ledgerBalance: 100.00m, providerAvailable: 99.99m, providerBlocked: 0m);
        drift.Should().NotBeNull();
        drift!.Severity.Should().Be(ReconciliationFindingSeverity.Critical);
        drift.Kind.Should().Be("BalanceDrift");
        drift.Detail.Should().Contain("USD");
    }

    [Fact]
    public void ComputeTransactionsStartAtUtc_uses_watermark_then_maxOccurredAt_then_lookback_minus_overlap()
    {
        var now = new DateTime(2026, 11, 30, 12, 0, 0, DateTimeKind.Utc);
        var overlap = TimeSpan.FromMinutes(5);
        var lookback = TimeSpan.FromHours(24);
        var syncedUntil = new DateTime(2026, 11, 30, 11, 30, 0, DateTimeKind.Utc);
        var maxOccurred = new DateTime(2026, 11, 30, 11, 0, 0, DateTimeKind.Utc);

        ShamCashHealthEvaluator.ComputeTransactionsStartAtUtc(syncedUntil, maxOccurred, now, overlap, lookback)
            .Should().Be(syncedUntil.Subtract(overlap));

        ShamCashHealthEvaluator.ComputeTransactionsStartAtUtc(null, maxOccurred, now, overlap, lookback)
            .Should().Be(maxOccurred.Subtract(overlap));

        ShamCashHealthEvaluator.ComputeTransactionsStartAtUtc(null, null, now, overlap, lookback)
            .Should().Be(now.Subtract(lookback).Subtract(overlap));
    }
}
