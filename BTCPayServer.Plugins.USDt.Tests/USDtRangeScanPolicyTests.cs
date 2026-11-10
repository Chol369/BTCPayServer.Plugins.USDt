using BTCPayServer.Client.Models;
using BTCPayServer.Data;
using BTCPayServer.Payments;
using BTCPayServer.Plugins.USDt.Services;
using BTCPayServer.Services.Invoices;
using Xunit;

namespace BTCPayServer.Plugins.USDt.Tests;

[Trait("Fast", "Fast")]
public class USDtRangeScanPolicyTests
{
    private static readonly PaymentMethodId Pmi = new("USDT-TRON");
    private static readonly DateTimeOffset Now = new(2026, 11, 10, 12, 0, 0, TimeSpan.Zero);

    private static InvoiceEntity Invoice(InvoiceStatus status, TimeSpan? holdFromNow = null,
        TimeSpan? expiredAgo = null, params PaymentStatus[] payments)
    {
        var invoice = new InvoiceEntity
        {
            Id = "inv", Status = status, Currency = "USD", Price = 10m,
            InvoiceTime = Now.AddHours(-1),
            ExpirationTime = expiredAgo is { } ago ? Now - ago : Now.AddHours(1),
            MonitoringExpiration = Now + (holdFromNow ?? TimeSpan.FromHours(12))
        };
        invoice.SetPaymentPrompt(Pmi, new PaymentPrompt { Destination = "TXYZ", Currency = "USDT", Divisibility = 6 });
#pragma warning disable CS0618
        invoice.Payments = payments.Select((s, i) => new PaymentEntity
        {
            Id = $"p{i}", Status = s, PaymentMethodId = Pmi, Currency = "USDT", Value = 1m
        }).ToList();
#pragma warning restore CS0618
        return invoice;
    }

    [Fact]
    public void NoTrackedInvoicesIsIdle() =>
        Assert.Equal(ScanLane.Idle, USDtRangeScanPolicy.ChooseLane([], Pmi, Now));

    [Theory]
    [InlineData(InvoiceStatus.New)]
    [InlineData(InvoiceStatus.Processing)]
    public void OpenInvoiceIsFast(InvoiceStatus status) =>
        Assert.Equal(ScanLane.Fast, USDtRangeScanPolicy.ChooseLane([Invoice(status)], Pmi, Now));

    [Fact]
    public void SettledInHoldIsSlow() =>
        Assert.Equal(ScanLane.Slow, USDtRangeScanPolicy.ChooseLane(
            [Invoice(InvoiceStatus.Settled, TimeSpan.FromHours(12))], Pmi, Now));

    [Fact]
    public void ConfirmingPaymentIsFast() =>
        Assert.Equal(ScanLane.Fast, USDtRangeScanPolicy.ChooseLane(
            [Invoice(InvoiceStatus.Settled, TimeSpan.FromHours(12), null, PaymentStatus.Processing)], Pmi, Now));

    [Theory]
    [InlineData(9, "Fast")]
    [InlineData(10, "Slow")]
    [InlineData(11, "Slow")]
    public void ExpiredTail(int minutesAgo, string expected) =>
        Assert.Equal(Enum.Parse<ScanLane>(expected), USDtRangeScanPolicy.ChooseLane(
            [Invoice(InvoiceStatus.Expired, TimeSpan.FromHours(20), TimeSpan.FromMinutes(minutesAgo))], Pmi, Now));

    [Theory]
    [InlineData(30, "Fast")]
    [InlineData(31, "Slow")]
    public void HoldEnding(int seconds, string expected) =>
        Assert.Equal(Enum.Parse<ScanLane>(expected), USDtRangeScanPolicy.ChooseLane(
            [Invoice(InvoiceStatus.Settled, TimeSpan.FromSeconds(seconds))], Pmi, Now));

    [Fact]
    public void MixedSetTakesTheFastestLane() =>
        Assert.Equal(ScanLane.Fast, USDtRangeScanPolicy.ChooseLane(
            [Invoice(InvoiceStatus.Settled, TimeSpan.FromHours(12)), Invoice(InvoiceStatus.New)], Pmi, Now));

    [Theory]
    [InlineData("Fast", null, true)]
    [InlineData("Fast", 0, true)]
    [InlineData("Slow", null, true)]
    [InlineData("Slow", 29, false)]
    [InlineData("Slow", 30, true)]
    [InlineData("Idle", 29, false)]
    [InlineData("Idle", 30, true)]
    public void PassDue(string laneName, int? secondsAgo, bool expected) =>
        Assert.Equal(expected, USDtRangeScanPolicy.PassDue(Enum.Parse<ScanLane>(laneName), Now,
            secondsAgo is { } s ? Now.AddSeconds(-s) : null));

    [Theory]
    [InlineData(100L, 100L, null, null)]
    [InlineData(100L, 90L, null, null)]
    [InlineData(100L, 101L, 101L, 101L)]
    [InlineData(100L, 1100L, 101L, 1100L)]
    [InlineData(100L, 5000L, 101L, 1100L)]
    public void NextChunk(long last, long safeHead, long? from, long? to)
    {
        var chunk = USDtRangeScanPolicy.NextChunk(last, safeHead);
        if (from is null) Assert.Null(chunk);
        else Assert.Equal((from.Value, to!.Value), chunk!.Value);
    }

    [Theory]
    [InlineData(-61, true)]
    [InlineData(-60, false)]
    [InlineData(-30, false)]
    [InlineData(10, false)]
    public void PredatesInvoice(int secondsFromInvoiceTime, bool expected)
    {
        var invoice = Invoice(InvoiceStatus.New);
        Assert.Equal(expected, USDtRangeScanPolicy.PredatesInvoice(
            invoice.InvoiceTime.AddSeconds(secondsFromInvoiceTime), invoice));
    }
}
