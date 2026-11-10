using System;
using System.Collections.Generic;
using BTCPayServer.Client.Models;
using BTCPayServer.Data;
using BTCPayServer.Payments;
using BTCPayServer.Services.Invoices;

namespace BTCPayServer.Plugins.USDt.Services;

internal enum ScanLane
{
    Idle,
    Slow,
    Fast
}

internal sealed class RangeScanState
{
    public DateTimeOffset? LastPassAt { get; set; }
    public ScanLane? LastLane { get; set; }
}

/// <summary>
/// When a range-scanning listener runs a pass, and how large each pass is. Pure: no clock, no I/O.
/// </summary>
internal static class USDtRangeScanPolicy
{
    internal const int MaxChunkBlocks = 1_000;
    internal const int MaxRecipientsPerQuery = 500;
    // Each query re-reads this many blocks before its chunk (about 60 s of TRON blocks): a load-balanced backend
    // that has not indexed the newest blocks answers eth_getLogs with an empty success, not an error.
    internal const int RescanOverlapBlocks = 20;
    internal static readonly TimeSpan SlowLaneInterval = TimeSpan.FromSeconds(30);
    internal static readonly TimeSpan IdleHeadInterval = TimeSpan.FromSeconds(30);
    internal static readonly TimeSpan ExpiredFastTail = TimeSpan.FromMinutes(10);
    internal static readonly TimeSpan ReleaseFastWindow = TimeSpan.FromSeconds(30);
    internal static readonly TimeSpan OwnershipMargin = TimeSpan.FromMinutes(1);
    // Past TronGrid's daily cap the account may make 1 call per second until its counter resets at 00:00 UTC;
    // after a rate-limit error the range path spaces its calls this far apart (EVA's TronGrid client uses the same).
    internal static readonly TimeSpan RateLimitedCallSpacing = TimeSpan.FromMilliseconds(1_250);

    internal static ScanLane ChooseLane(IReadOnlyCollection<InvoiceEntity> invoices, PaymentMethodId paymentMethodId,
        DateTimeOffset now)
    {
        if (invoices.Count == 0)
            return ScanLane.Idle;

        foreach (var invoice in invoices)
        {
            if (invoice.Status is InvoiceStatus.New or InvoiceStatus.Processing)
                return ScanLane.Fast;
            if (invoice.Status == InvoiceStatus.Expired && now - invoice.ExpirationTime < ExpiredFastTail)
                return ScanLane.Fast;
            if (invoice.MonitoringExpiration - now <= ReleaseFastWindow)
                return ScanLane.Fast;
            foreach (var payment in invoice.GetPayments(false))
            {
                if (payment.PaymentMethodId == paymentMethodId && payment.Status == PaymentStatus.Processing)
                    return ScanLane.Fast;
            }
        }

        return ScanLane.Slow;
    }

    /// <summary>A fast pass is due every tick (the caller ticks once per block time); the others wait their interval.</summary>
    internal static bool PassDue(ScanLane lane, DateTimeOffset now, DateTimeOffset? lastPassAt)
    {
        if (lane == ScanLane.Fast || lastPassAt is null)
            return true;
        var interval = lane == ScanLane.Slow ? SlowLaneInterval : IdleHeadInterval;
        return now - lastPassAt.Value >= interval;
    }

    internal static (long From, long To)? NextChunk(long lastScannedHeight, long safeHeadHeight)
    {
        if (safeHeadHeight <= lastScannedHeight)
            return null;
        return (lastScannedHeight + 1, Math.Min(safeHeadHeight, lastScannedHeight + MaxChunkBlocks));
    }

    internal static bool PredatesInvoice(DateTimeOffset blockTime, InvoiceEntity invoice) =>
        blockTime + OwnershipMargin < invoice.InvoiceTime;

    /// <summary>TronGrid's daily counter resets at 00:00 UTC: the first midnight after <paramref name="now"/>.</summary>
    internal static DateTimeOffset NextDailyReset(DateTimeOffset now)
    {
        var utc = now.ToUniversalTime();
        return new DateTimeOffset(utc.Year, utc.Month, utc.Day, 0, 0, 0, TimeSpan.Zero).AddDays(1);
    }
}
