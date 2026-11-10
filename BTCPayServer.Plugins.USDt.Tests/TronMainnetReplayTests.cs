using System.Numerics;
using BTCPayServer.Abstractions.Contracts;
using BTCPayServer.Client.Models;
using BTCPayServer.Data;
using BTCPayServer.Payments;
using BTCPayServer.Plugins.USDt.Configuration;
using BTCPayServer.Plugins.USDt.Configuration.Tron;
using BTCPayServer.Plugins.USDt.Services;
using BTCPayServer.Plugins.USDt.Services.Payments;
using BTCPayServer.Services.Invoices;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using NBitcoin;
using NBXplorer;
using Xunit;

namespace BTCPayServer.Plugins.USDt.Tests;

// Opt-in: runs the ranged TRON query against real TronGrid (3 calls). Set USDT_TRON_REPLAY_KEY to a TronGrid key.
public class TronMainnetReplayTests
{
    private const string Destination = "TPRks3ggaa1a13K4odb1ckP9UtwSYruEfW";
    private const string StoredId = "66ba4b25213573df5ef8b676b5611454e9256750be04e599b2ecd8d0df0ef814-287-log-48";
    private const long TransferBlock = 87_835_187;

    [Fact]
    public async Task FindsTheNov8TransferWithItsStoredId()
    {
        var key = Environment.GetEnvironmentVariable("USDT_TRON_REPLAY_KEY");
        Assert.SkipWhen(string.IsNullOrEmpty(key), "set USDT_TRON_REPLAY_KEY to run the mainnet replay");
        var ct = TestContext.Current.CancellationToken;

        using var aggregator = new EventAggregator(new BTCPayServer.Logging.Logs());
        using var httpClient = new HttpClient();
        var network = new NBXplorerNetworkProvider(ChainName.Mainnet);
        var item = USDtConfigurationProvider.GetTronUSDtLikeDefaultConfigurationItem(network, new ConfigurationBuilder().Build())
            with { HttpHeaders = new() { ["TRON-PRO-API-KEY"] = key! } };
        var pmi = item.GetPaymentMethodId();
        var configuration = new USDtPluginConfiguration { TronUSDtLikeConfigurationItems = new() { [pmi] = item } };
        var rpcProvider = new TronUSDtRPCProvider(configuration, aggregator, null!, new RealHttpClientFactory(httpClient));
        var handler = new TronUSDtLikePaymentMethodHandler(item, rpcProvider, null!, null!);
        var source = new StoredInvoiceSource();
        var tracked = new USDtTrackedInvoiceProvider(source, TimeProvider.System);
        var listener = new ReplayListener(aggregator, rpcProvider, configuration, tracked,
            new PaymentMethodHandlerDictionary([handler]));

        var invoice = new InvoiceEntity
        {
            Id = "nov8-replay", Status = InvoiceStatus.Settled,
            InvoiceTime = DateTimeOffset.Parse("2026-11-08T23:06:43Z"),
            MonitoringExpiration = DateTimeOffset.UtcNow.AddYears(1),
            Currency = "USD", Price = 30m
        };
        invoice.SetPaymentPrompt(pmi, new PaymentPrompt
        {
            Destination = Destination, Currency = item.Currency, Divisibility = item.Divisibility
        });

        source.Stored[invoice.Id] = invoice;

        var matches = await listener.ReadRange(pmi, 87_835_137, 87_835_237,
            new Dictionary<string, InvoiceEntity> { [Destination.ToLowerInvariant()] = invoice }, ct);

        var match = Assert.Single(matches);
        Assert.Equal(StoredId, match.TransactionId);
        Assert.Equal(new BigInteger(30_000_000), match.TotalAmount);
        Assert.Equal(TransferBlock, match.BlockHeight);
        Assert.Equal(Destination, match.To);

        var blockTime = await listener.BlockTime(pmi, TransferBlock, ct);
        Assert.Equal(DateTimeOffset.Parse("2026-11-08T23:08:24Z"), blockTime);
        Assert.False(USDtRangeScanPolicy.PredatesInvoice(blockTime, invoice));
    }

    private sealed record ReplayMatch(string TransactionId, string To, BigInteger TotalAmount, long? BlockHeight, bool AlreadyStored);

    // A public method cannot expose the protected nested USDtTransferMatch, so matches are mapped to a test-owned record.
    private sealed class ReplayListener(EventAggregator aggregator, TronUSDtRPCProvider rpc, USDtPluginConfiguration config,
        USDtTrackedInvoiceProvider tracked, PaymentMethodHandlerDictionary handlers)
        : TronUSDtListener(null!, aggregator, rpc, config, null!, tracked, NullLogger<TronUSDtListener>.Instance, handlers, null!)
    {
        public async Task<ReplayMatch[]> ReadRange(PaymentMethodId pmi, long from, long to,
            Dictionary<string, InvoiceEntity> invoicesPerAddress, CancellationToken ct) =>
            (await GetRangeTransfersAsync(pmi, from, to, invoicesPerAddress, ct))
            .Select(m => new ReplayMatch(m.TransactionId, m.To, m.TotalAmount, m.BlockHeight, m.AlreadyStored))
            .ToArray();

        public Task<DateTimeOffset> BlockTime(PaymentMethodId pmi, long blockHeight, CancellationToken ct) =>
            GetBlockTimestampAsync(pmi, blockHeight, ct);
    }

    private sealed class RealHttpClientFactory(HttpClient client) : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => client;
    }

    private sealed class StoredInvoiceSource : IUSDtInvoiceSource
    {
        public Dictionary<string, InvoiceEntity> Stored { get; } = new();

        public Task<InvoiceEntity[]> GetMonitoredInvoices(PaymentMethodId pmi, CancellationToken ct) => Task.FromResult<InvoiceEntity[]>([]);
        public Task<InvoiceEntity[]> GetClosedInvoicesSince(DateTimeOffset since, CancellationToken ct) => Task.FromResult<InvoiceEntity[]>([]);
        public Task<InvoiceEntity[]> GetInvoices(string[] ids, CancellationToken ct) =>
            Task.FromResult(ids.Where(Stored.ContainsKey).Select(id => Stored[id]).ToArray());
    }
}
