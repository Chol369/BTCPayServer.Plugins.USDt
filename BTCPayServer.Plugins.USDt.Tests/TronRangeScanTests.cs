using System.Diagnostics;
using System.Net;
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
using Newtonsoft.Json.Linq;
using Xunit;

namespace BTCPayServer.Plugins.USDt.Tests;

public class TronRangeScanTests
{
    private const string TransferSignature = "0xddf252ad1be2c89b69c2b068fc378daa952ba7f163c4a11628f55a4df523b3ef";
    private static readonly string AddressA = HexAddress(0xa);
    private static readonly string AddressB = HexAddress(0xb);
    private static readonly string TxX = "0x" + new string('c', 64);
    private static readonly string TxY = "0x" + new string('d', 64);

    private static string HexAddress(int index) => "0x" + index.ToString("x").PadLeft(40, '0');
    private static string Topic(string hexAddress) => "0x" + hexAddress[2..].ToLowerInvariant().PadLeft(64, '0');

    private static JObject Filter(JObject request) => (JObject)request["params"]![0]!;
    private static JArray Topics(JObject request) => (JArray)Filter(request)["topics"]!;
    private static string[] RecipientTopics(JObject request) => ((JArray)Topics(request)[2]).Select(t => t.Value<string>()!).ToArray();
    private static string Hex(long value) => "0x" + value.ToString("x");

    [Fact]
    public async Task RangeQueryFiltersOnTrackedRecipients()
    {
        using var fixture = new RangeFixture();
        var invoices = fixture.Invoices(AddressA, AddressB);

        await fixture.ReadRange(101, 110, invoices);

        var request = Assert.Single(fixture.Rpc.Requests);
        Assert.Equal("eth_getLogs", request.Value<string>("method"));
        Assert.Equal("0x65", Filter(request).Value<string>("fromBlock"));
        Assert.Equal("0x6e", Filter(request).Value<string>("toBlock"));
        var topics = Topics(request);
        Assert.Equal(3, topics.Count);
        Assert.Equal(TransferSignature, topics[0].Value<string>());
        Assert.Equal(JTokenType.Null, topics[1].Type);
        Assert.Equal(new HashSet<string> { Topic(AddressA), Topic(AddressB) }, RecipientTopics(request).ToHashSet());
    }

    [Fact]
    public async Task RangeQueryReturnsBlockHeightPerTransfer()
    {
        using var fixture = new RangeFixture();
        fixture.Rpc.Logs.Add(fixture.Log(103, TxX, 4, AddressA, 5));
        fixture.Rpc.Logs.Add(fixture.Log(107, TxY, 6, AddressB, 7));

        var transfers = await fixture.ReadRange(101, 110, fixture.Invoices(AddressA, AddressB));

        Assert.Equal(2, transfers.Length);
        var x = Assert.Single(transfers, t => t.BlockHeight == 103);
        var y = Assert.Single(transfers, t => t.BlockHeight == 107);
        Assert.Equal($"{TxX[2..]}-3-log-4", x.Id);
        Assert.Equal($"{TxY[2..]}-3-log-6", y.Id);
        Assert.Equal(fixture.Units * 5, x.Amount);
        Assert.Equal(fixture.Units * 7, y.Amount);
        Assert.Equal(TronUSDtAddressHelper.HexToBase58(AddressA), x.To);
        Assert.Equal(TronUSDtAddressHelper.HexToBase58(AddressB), y.To);
    }

    [Fact]
    public async Task RecipientListsSplitAt500()
    {
        using var fixture = new RangeFixture();
        var count = USDtRangeScanPolicy.MaxRecipientsPerQuery + 1;
        var invoices = fixture.Invoices(Enumerable.Range(1, count).Select(HexAddress).ToArray());

        await fixture.ReadRange(101, 110, invoices);

        Assert.Equal(2, fixture.Rpc.Requests.Count);
        Assert.All(fixture.Rpc.Requests, request => Assert.Equal("eth_getLogs", request.Value<string>("method")));
        Assert.Equal([USDtRangeScanPolicy.MaxRecipientsPerQuery, 1],
            fixture.Rpc.Requests.Select(request => RecipientTopics(request).Length).OrderByDescending(length => length));
    }

    [Fact]
    public async Task InvalidTrackedDestinationIsLeftOut()
    {
        using var fixture = new RangeFixture();
        fixture.Rpc.Logs.Add(fixture.Log(103, TxX, 4, AddressA));
        var invoices = new[] { fixture.InvoiceTo("bad", "not-a-tron-address"), fixture.Invoices(AddressA)[0] };

        var transfers = await fixture.ReadRange(101, 110, invoices);

        var request = Assert.Single(fixture.Rpc.Requests);
        Assert.Equal([Topic(AddressA)], RecipientTopics(request));
        var transfer = Assert.Single(transfers);
        Assert.Equal(TronUSDtAddressHelper.HexToBase58(AddressA), transfer.To);
    }

    [Fact]
    public async Task LogWithoutBlockNumberStops()
    {
        using var fixture = new RangeFixture();
        var log = fixture.Log(103, TxX, 4, AddressA);
        log["blockNumber"] = null;
        fixture.Rpc.Logs.Add(log);

        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            fixture.ReadRange(101, 110, fixture.Invoices(AddressA)));
    }

    [Fact]
    public async Task RangeErrorIsReported()
    {
        using var fixture = new RangeFixture();
        fixture.Rpc.GetLogsFailures.Enqueue(new JObject { ["code"] = -32602, ["message"] = "exceed max block range: 5000" });

        var error = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            fixture.ReadRange(101, 110, fixture.Invoices(AddressA)));

        Assert.Contains("101-110", error.Message);
        Assert.Contains("recipients", error.Message);
    }

    [Fact]
    public async Task FastLaneCostsAtMostTwoCallsPerPass()
    {
        using var fixture = new RangeFixture();
        fixture.Invoices(AddressA);
        fixture.State.LastBlockHeight = 1000;
        fixture.Rpc.Head = 1001;

        for (var pass = 0; pass < 10; pass++)
        {
            fixture.Rpc.Head++;
            fixture.Clock.Advance(3);
            Assert.Equal(TimeSpan.FromSeconds(3), await fixture.Tick());
        }

        Assert.True(fixture.Rpc.Requests.Count <= 20, $"{fixture.Rpc.Requests.Count} calls for 10 passes");
        Assert.Subset(new HashSet<string> { "eth_blockNumber", "eth_getLogs" }, fixture.Methods().ToHashSet());
        Assert.Equal(fixture.Rpc.Head - 1, fixture.Cursor);
    }

    [Fact]
    public async Task SlowLaneScansEveryThirtySeconds()
    {
        using var fixture = new RangeFixture();
        fixture.HeldInvoice(AddressA);
        fixture.State.LastBlockHeight = 1000;
        fixture.Rpc.Head = 1010;
        var start = fixture.Clock.Now;

        await TickAt(0);
        var afterFirstPass = fixture.Cursor;
        await TickAt(3);
        await TickAt(27);
        await TickAt(30);

        Assert.Equal(2, fixture.RequestsFor("eth_blockNumber").Length);
        var last = fixture.RequestsFor("eth_getLogs").Last();
        Assert.Equal(Hex(afterFirstPass + 1 - USDtRangeScanPolicy.RescanOverlapBlocks), Filter(last).Value<string>("fromBlock"));
        Assert.Equal(Hex(fixture.Rpc.Head - 1), Filter(last).Value<string>("toBlock"));

        Task TickAt(int seconds)
        {
            fixture.Clock.Now = start.AddSeconds(seconds);
            fixture.Rpc.Head++;
            return fixture.Tick();
        }
    }

    [Fact]
    public async Task IdleJumpsToHeadAndWakesForANewCheckout()
    {
        using var fixture = new RangeFixture();
        fixture.State.LastBlockHeight = 1000;
        fixture.Rpc.Head = 1010;

        await fixture.Tick();
        Assert.Equal(new[] { "eth_blockNumber" }, fixture.Methods());
        Assert.Equal(1010L, fixture.Cursor);
        Assert.Equal(new[] { 1010L }, fixture.Saves());

        fixture.Clock.Advance(3);
        await fixture.Tick();
        Assert.Single(fixture.Rpc.Requests);

        fixture.Invoices(AddressA);
        fixture.Rpc.Head = 1012;
        fixture.Clock.Advance(3);
        await fixture.Tick();
        Assert.Equal(new[] { "eth_blockNumber", "eth_blockNumber", "eth_getLogs" }, fixture.Methods());
        Assert.Equal(new[] { (1011L - USDtRangeScanPolicy.RescanOverlapBlocks, 1011L) }, fixture.LogRanges());
    }

    [Fact]
    public async Task CatchUpRunsChunksAndSavesEachOne()
    {
        using var fixture = new RangeFixture();
        fixture.HeldInvoice(AddressA);
        fixture.State.LastBlockHeight = 10_000;
        fixture.Rpc.Head = 12_502;

        await fixture.Tick();

        // Each query also re-reads the overlap before its chunk; the chunk ends and the saves are unchanged.
        const long overlap = USDtRangeScanPolicy.RescanOverlapBlocks;
        Assert.Equal(new[] { (10_001L - overlap, 11_000L), (11_001L - overlap, 12_000L), (12_001L - overlap, 12_501L) },
            fixture.LogRanges());
        Assert.Equal(new[] { 11_000L, 12_000L, 12_501L }, fixture.Saves());
    }

    [Theory]
    [InlineData("-32602")]
    [InlineData("429")]
    public async Task FailureKeepsProgressAndRetriesTheSameRange(string failure)
    {
        using var fixture = new RangeFixture();
        fixture.HeldInvoice(AddressA);
        fixture.State.LastBlockHeight = 10_000;
        fixture.Rpc.Head = 12_502;
        fixture.Rpc.GetLogsFailures.Enqueue(null);
        fixture.Rpc.GetLogsFailures.Enqueue(failure == "429"
            ? (object)HttpStatusCode.TooManyRequests
            : new JObject { ["code"] = -32602, ["message"] = "exceed max block range: 5000" });

        await Assert.ThrowsAnyAsync<Exception>(() => fixture.Tick());
        Assert.Equal(new[] { 11_000L }, fixture.Saves());

        // LoopIndex re-enters its try after any exception and starts from a fresh RangeScanState.
        fixture.ResetScanState();
        var retryStart = fixture.Rpc.Requests.Count;
        await fixture.Tick();

        var retry = fixture.Rpc.Requests.Skip(retryStart).First(request => request.Value<string>("method") == "eth_getLogs");
        Assert.Equal(Hex(11_001 - USDtRangeScanPolicy.RescanOverlapBlocks), Filter(retry).Value<string>("fromBlock"));
        Assert.Equal(new[] { 11_000L, 12_000L, 12_501L }, fixture.Saves());
    }

    [Fact]
    public async Task PaymentStoredBeforeCursorMoves()
    {
        using var fixture = new RangeFixture();
        const long c = 1000;
        var blockTime = DateTimeOffset.FromUnixTimeSeconds(fixture.Rpc.BlockTimestamp(c + 5));
        fixture.Invoices(AddressA)[0].InvoiceTime = blockTime.AddHours(-1);
        fixture.Rpc.Logs.Add(fixture.Log(c + 5, TxX, 4, AddressA));
        fixture.State.LastBlockHeight = c;
        fixture.Rpc.Head = c + 10;

        await fixture.Tick();

        Assert.Equal(new[] { "add", "save" }, fixture.Events.Select(e => e.Kind));
        Assert.Equal(new[] { c + 9 }, fixture.Saves());
        var data = Assert.Single(fixture.Adds());
        Assert.Equal(1m, data.Amount);
        Assert.Equal(blockTime, data.Created);
        Assert.Equal(new BigInteger(c + 5), fixture.StoredDetails(data).BlockHeight);
        Assert.Equal(PaymentStatus.Processing, data.Status);
    }

    [Fact]
    public async Task TimestampFetchedOnlyForBlocksWithTransfers()
    {
        using var fixture = new RangeFixture();
        const long c = 1000;
        fixture.Invoices(AddressA);
        fixture.Rpc.Logs.Add(fixture.Log(c + 2, TxX, 4, AddressA));
        fixture.Rpc.Logs.Add(fixture.Log(c + 7, TxY, 6, AddressA));
        fixture.State.LastBlockHeight = c;
        fixture.Rpc.Head = c + 40;

        await fixture.Tick();

        Assert.Equal(new[] { $"[\"{Hex(c + 2)}\",false]", $"[\"{Hex(c + 7)}\",false]" },
            fixture.RequestsFor("eth_getBlockByNumber").Select(request => request["params"]!.ToString(Newtonsoft.Json.Formatting.None)));
        Assert.Equal(2, fixture.Adds().Length);

        // The next query starts at c + 40 - overlap = c + 20, past both transfers.
        fixture.Rpc.Head = c + 45;
        fixture.Clock.Advance(3);
        await fixture.Tick();

        Assert.Equal(c + 44, fixture.Cursor);
        Assert.Equal(2, fixture.RequestsFor("eth_getBlockByNumber").Length);
    }

    [Theory]
    [InlineData(1000, 981)]
    [InlineData(5, 0)]
    public async Task FastPassQueriesTheOverlapBeforeTheChunk(long cursor, long expectedFrom)
    {
        using var fixture = new RangeFixture();
        fixture.Invoices(AddressA);
        fixture.State.LastBlockHeight = cursor;
        fixture.Rpc.Head = cursor + 2;

        await fixture.Tick();

        var request = Assert.Single(fixture.RequestsFor("eth_getLogs"));
        Assert.Equal(Hex(expectedFrom), Filter(request).Value<string>("fromBlock"));
        Assert.Equal(Hex(cursor + 1), Filter(request).Value<string>("toBlock"));
        Assert.Equal(new[] { cursor + 1 }, fixture.Saves());
    }

    [Fact]
    public async Task LaggingBackendTransferIsFoundOnALaterPass()
    {
        using var fixture = new RangeFixture();
        const long c = 1000;
        fixture.Invoices(AddressA);
        fixture.Rpc.Logs.Add(fixture.Log(c + 5, TxX, 4, AddressA));
        fixture.State.LastBlockHeight = c;
        fixture.Rpc.Head = c + 7;
        // The backend that answers the first eth_getLogs has indexed only up to c + 4 and returns an empty success.
        fixture.Rpc.HideLogsAbove = c + 4;

        await fixture.Tick();
        Assert.Equal(c + 6, fixture.Cursor);
        Assert.Empty(fixture.Adds());

        fixture.Rpc.Head = c + 8;
        fixture.Clock.Advance(3);
        await fixture.Tick();

        var data = Assert.Single(fixture.Adds());
        Assert.Equal($"{TxX[2..]}-3-log-4", data.Id);
        Assert.Equal(new BigInteger(c + 5), fixture.StoredDetails(data).BlockHeight);
        Assert.Equal(DateTimeOffset.FromUnixTimeSeconds(fixture.Rpc.BlockTimestamp(c + 5)), data.Created);
    }

    [Fact]
    public async Task OverlapDoesNotReofferStoredPayments()
    {
        using var fixture = new RangeFixture();
        const long c = 1000;
        var invoice = fixture.Invoices(AddressA)[0];
        fixture.Rpc.Logs.Add(fixture.Log(c + 5, TxX, 4, AddressA));
        // An earlier pass stored this transfer; the invoice's stored history holds it.
        fixture.AttachProcessingPayment(invoice, $"{TxX[2..]}-3-log-4", c + 5);
        fixture.State.LastBlockHeight = c + 6;
        fixture.Rpc.Head = c + 8;

        await fixture.Tick();

        Assert.Equal(new[] { (c + 7 - USDtRangeScanPolicy.RescanOverlapBlocks, c + 7) }, fixture.LogRanges());
        Assert.Empty(fixture.Adds());
        Assert.Empty(fixture.RequestsFor("eth_getBlockByNumber"));
        Assert.Equal(c + 7, fixture.Cursor);
    }

    // Timings are scaled down from TronGrid's 1 call per second and the 1.25 s spacing.
    [Fact]
    public async Task RateLimitedListenerSpacesItsCallsAndKeepsDetecting()
    {
        using var fixture = new RangeFixture();
        const long c = 1000;
        fixture.Invoices(AddressA);
        fixture.Rpc.Logs.Add(fixture.Log(c + 5, TxX, 4, AddressA));
        fixture.State.LastBlockHeight = c;
        fixture.Rpc.Head = c + 10;
        fixture.Listener.RateLimitedCallSpacing = TimeSpan.FromMilliseconds(500);
        fixture.Rpc.ThrottleCallsCloserThan(TimeSpan.FromMilliseconds(400));

        // Unpaced, the pass's eth_getLogs follows its eth_blockNumber at once and is refused.
        var error = await Assert.ThrowsAnyAsync<Exception>(() => fixture.Tick());
        Assert.True(USDtListenerShared.IsRateLimitException(error), error.ToString());
        Assert.Equal(1, fixture.Rpc.RateLimitedCalls);
        Assert.Empty(fixture.Events);

        // What the loop's rate-limit handler does, then its re-entry with a fresh scan state.
        fixture.Listener.StartRateLimitPacing();
        fixture.ResetScanState();
        await fixture.Tick();

        Assert.Equal(1, fixture.Rpc.RateLimitedCalls);
        Assert.Equal(new[] { "eth_blockNumber", "eth_getLogs", "eth_blockNumber", "eth_getLogs", "eth_getBlockByNumber" },
            fixture.Methods());
        Assert.Equal($"{TxX[2..]}-3-log-4", Assert.Single(fixture.Adds()).Id);
        Assert.Equal(c + 9, fixture.Cursor);
    }

    [Fact]
    public async Task RateLimitPacingEndsAtTheNextUtcMidnight()
    {
        using var fixture = new RangeFixture();
        fixture.Invoices(AddressA);
        fixture.State.LastBlockHeight = 1000;
        fixture.Rpc.Head = 1002;
        fixture.Listener.RateLimitedCallSpacing = TimeSpan.FromSeconds(1);
        fixture.Clock.Now = new DateTimeOffset(2026, 11, 10, 23, 59, 58, TimeSpan.Zero);
        fixture.Listener.StartRateLimitPacing();

        await fixture.Tick();
        Assert.True(fixture.Rpc.GapBefore(1) >= TimeSpan.FromMilliseconds(900), $"paced gap {fixture.Rpc.GapBefore(1)}");

        fixture.Clock.Now = new DateTimeOffset(2026, 11, 11, 0, 0, 1, TimeSpan.Zero);
        fixture.Rpc.Head++;
        await fixture.Tick();

        Assert.Equal(new[] { "eth_blockNumber", "eth_getLogs", "eth_blockNumber", "eth_getLogs" }, fixture.Methods());
        Assert.True(fixture.Rpc.GapBefore(2) < TimeSpan.FromMilliseconds(500), $"gap after midnight {fixture.Rpc.GapBefore(2)}");
        Assert.True(fixture.Rpc.GapBefore(3) < TimeSpan.FromMilliseconds(500), $"gap after midnight {fixture.Rpc.GapBefore(3)}");
    }

    [Fact]
    public async Task RangeEntryWithSavedStateMakesNoHeadCall()
    {
        using var fixture = new RangeFixture();
        fixture.Rpc.Head = 1010;
        var saved = new EVMBasedListenerState { LastBlockHeight = 1000 };

        var state = await fixture.EnterRange(saved);

        Assert.Same(saved, state);
        Assert.Empty(fixture.Rpc.Requests);
        Assert.Empty(fixture.Events);
    }

    [Fact]
    public async Task RangeEntryWithoutStateStartsAtTheHead()
    {
        using var fixture = new RangeFixture();
        fixture.Rpc.Head = 1010;

        var state = await fixture.EnterRange(null);

        Assert.Equal(new[] { "eth_blockNumber" }, fixture.Methods());
        Assert.Equal(new BigInteger(1010), state.LastBlockHeight);
        Assert.Equal(new[] { 1010L }, fixture.Saves());
    }

    [Fact]
    public async Task MissingBlockRetriesAfterOneBlockTime()
    {
        using var fixture = new RangeFixture();
        const long c = 1000;
        fixture.Invoices(AddressA);
        fixture.Rpc.Logs.Add(fixture.Log(c + 5, TxX, 4, AddressA));
        fixture.Rpc.MissingBlocks.Add(c + 5);
        fixture.State.LastBlockHeight = c;
        fixture.Rpc.Head = c + 10;

        var error = await Assert.ThrowsAsync<USDtListenerTransientException>(() => fixture.Tick());

        Assert.Equal(3_000, error.RetryDelayMs);
        Assert.Empty(fixture.Events);
        Assert.Equal(c, fixture.Cursor);
    }

    [Theory]
    [InlineData(-61, 0)]
    [InlineData(-30, 1)]
    public async Task TransferOlderThanInvoiceIsIgnored(int blockSecondsFromInvoice, int adds)
    {
        using var fixture = new RangeFixture();
        const long c = 1000;
        var blockTime = DateTimeOffset.FromUnixTimeSeconds(fixture.Rpc.BlockTimestamp(c + 5));
        fixture.Invoices(AddressA)[0].InvoiceTime = blockTime - TimeSpan.FromSeconds(blockSecondsFromInvoice);
        fixture.Rpc.Logs.Add(fixture.Log(c + 5, TxX, 4, AddressA));
        fixture.State.LastBlockHeight = c;
        fixture.Rpc.Head = c + 10;

        await fixture.Tick();

        Assert.Equal(adds, fixture.Adds().Length);
        Assert.Equal(c + 9, fixture.Cursor);
    }

    [Fact]
    public async Task ConfirmationsUseTheRangeEnd()
    {
        using var fixture = new RangeFixture();
        const long h = 1000;
        var invoice = fixture.Invoices(AddressA)[0];
        invoice.Status = InvoiceStatus.Processing;
        invoice.SpeedPolicy = SpeedPolicy.MediumSpeed;
        fixture.AttachProcessingPayment(invoice, "pending", h);
        fixture.State.LastBlockHeight = h;
        fixture.Rpc.Head = h + 6;

        await fixture.Tick();
        Assert.Equal((5, PaymentStatus.Processing), Assert.Single(fixture.Updates()));

        // The safe head has not moved, so nothing is scanned and confirmations cannot change.
        fixture.Clock.Advance(3);
        await fixture.Tick();
        Assert.Single(fixture.Updates());

        fixture.Rpc.Head = h + 7;
        fixture.Clock.Advance(3);
        await fixture.Tick();
        Assert.Equal(2, fixture.Updates().Length);
        Assert.Equal((6, PaymentStatus.Settled), fixture.Updates()[1]);
    }

    [Fact]
    public async Task RescanOfAStoredChunkOffersTheSameIds()
    {
        using var fixture = new RangeFixture();
        const long c = 1000;
        fixture.Invoices(AddressA);
        fixture.Rpc.Logs.Add(fixture.Log(c + 5, TxX, 4, AddressA));
        fixture.State.LastBlockHeight = c;
        fixture.Rpc.Head = c + 10;

        await fixture.Tick();
        // A restart after the payment was stored but before the cursor was saved rescans the chunk.
        fixture.State.LastBlockHeight = c;
        fixture.Clock.Advance(3);
        await fixture.Tick();

        var adds = fixture.Adds();
        Assert.Equal(2, adds.Length);
        Assert.Equal(adds[0].Id, adds[1].Id);
    }

    [Fact]
    public async Task HeadBehindCursorScansNothing()
    {
        using var fixture = new RangeFixture();
        fixture.Invoices(AddressA);
        fixture.State.LastBlockHeight = 1000;
        fixture.Rpc.Head = 900;

        await fixture.Tick();

        Assert.Equal(new[] { "eth_blockNumber" }, fixture.Methods());
        Assert.Empty(fixture.Events);
        Assert.Equal(1000L, fixture.Cursor);
    }

    private sealed class RangeFixture : IDisposable
    {
        private readonly EventAggregator _aggregator = new(new BTCPayServer.Logging.Logs());
        private readonly HttpClient _httpClient;
        private readonly TronUSDtLikeConfigurationItem _item;
        private readonly IPaymentMethodHandler _handler;
        private RangeScanState _scanState = new();

        public RangeFixture()
        {
            Rpc = new RangeRpc();
            _httpClient = new HttpClient(Rpc);
            Tracked = new USDtTrackedInvoiceProvider(Source, Clock);
            var network = new NBXplorerNetworkProvider(ChainName.Mainnet);
            _item = USDtConfigurationProvider.GetTronUSDtLikeDefaultConfigurationItem(network, new ConfigurationBuilder().Build())
                with { JsonRpcUri = new Uri("https://rpc.invalid") };
            PaymentMethodId = _item.GetPaymentMethodId();
            var configuration = new USDtPluginConfiguration { TronUSDtLikeConfigurationItems = new() { [PaymentMethodId] = _item } };
            var rpcProvider = new TronUSDtRPCProvider(configuration, _aggregator, null!, new HttpClientFactory(_httpClient));
            _handler = new TronUSDtLikePaymentMethodHandler(_item, rpcProvider, null!, Tracked);
            Listener = new RecordingTronListener(new RecordingSettings(Events), _aggregator, rpcProvider, configuration, Tracked,
                new PaymentMethodHandlerDictionary([_handler]), Events) { Clock = Clock };
        }

        public RangeRpc Rpc { get; }
        public RangeInvoiceSource Source { get; } = new();
        public ManualClock Clock { get; } = new();
        public List<(string Kind, object Value)> Events { get; } = [];
        public EVMBasedListenerState State { get; } = new();
        public USDtTrackedInvoiceProvider Tracked { get; }
        public RecordingTronListener Listener { get; }
        public PaymentMethodId PaymentMethodId { get; }
        public BigInteger Units => BigInteger.Pow(10, _item.Divisibility);
        public long Cursor => (long)State.LastBlockHeight;

        public Task<TimeSpan> Tick() =>
            Listener.RunRangeTickAsync(_item, State, _scanState, TestContext.Current.CancellationToken);

        public void ResetScanState() => _scanState = new RangeScanState();

        public Task<EVMBasedListenerState> EnterRange(EVMBasedListenerState? savedState) =>
            Listener.GetRangeEntryStateAsync(_item, savedState, TestContext.Current.CancellationToken);

        public string[] Methods() => Rpc.Requests.Select(request => request.Value<string>("method")!).ToArray();

        public JObject[] RequestsFor(string method) =>
            Rpc.Requests.Where(request => request.Value<string>("method") == method).ToArray();

        public (long From, long To)[] LogRanges() => RequestsFor("eth_getLogs")
            .Select(request => (RangeRpc.ParseBlock(Filter(request)["fromBlock"]), RangeRpc.ParseBlock(Filter(request)["toBlock"])))
            .ToArray();

        public long[] Saves() => Events.Where(e => e.Kind == "save").Select(e => (long)(BigInteger)e.Value).ToArray();

        public PaymentData[] Adds() => Events.Where(e => e.Kind == "add").Select(e => (PaymentData)e.Value).ToArray();

        public (int ConfirmationCount, PaymentStatus Status)[] Updates() => Events.Where(e => e.Kind == "update")
            .Select(e => Assert.Single((List<PaymentEntity>)e.Value))
            .Select(payment => (Details(payment.Details).ConfirmationCount, payment.Status))
            .ToArray();

        public TronUSDtLikePaymentData StoredDetails(PaymentData data) => Details(data.GetBlob().Details);

        private TronUSDtLikePaymentData Details(JToken details) => (TronUSDtLikePaymentData)_handler.ParsePaymentDetails(details);

        public InvoiceEntity HeldInvoice(string hexAddress)
        {
            var invoice = Invoices(hexAddress)[0];
            invoice.Status = InvoiceStatus.Settled;
            invoice.MonitoringExpiration = Clock.Now.AddHours(12);
            return invoice;
        }

        public void AttachProcessingPayment(InvoiceEntity invoice, string id, long blockHeight)
        {
            var destination = invoice.GetPaymentPrompt(PaymentMethodId)!.Destination;
            var payment = new PaymentEntity
            {
                Id = id, Status = PaymentStatus.Processing, PaymentMethodId = PaymentMethodId, Value = 1m, Currency = _item.Currency
            };
            payment.SetDetails(_handler, new TronUSDtLikePaymentData
            {
                TransactionId = id, From = destination, To = destination, BlockHeight = blockHeight
            });
#pragma warning disable CS0618
            invoice.Payments = [payment];
#pragma warning restore CS0618
        }

        public InvoiceEntity InvoiceTo(string id, string storedDestination)
        {
            // BTCPay always sets InvoiceTime (from the invoice's Created column); here it predates every test block.
            var invoice = new InvoiceEntity
            {
                Id = id, Status = InvoiceStatus.New, MonitoringExpiration = Clock.Now.AddDays(1),
                InvoiceTime = DateTimeOffset.FromUnixTimeSeconds(Rpc.BlockTimestamp(0)),
                Currency = "USD", Price = 10m
            };
            // Activated is "not Inactive" in BTCPay, so a fresh prompt is already activated.
            invoice.SetPaymentPrompt(PaymentMethodId, new PaymentPrompt
            {
                Destination = storedDestination, Currency = _item.Currency, Divisibility = _item.Divisibility
            });
            Source.StoredInvoices[id] = invoice;
            return invoice;
        }

        public InvoiceEntity[] Invoices(params string[] hexAddresses) =>
            hexAddresses.Select((hex, index) => InvoiceTo($"invoice-{index}-{hex[^6..]}", TronUSDtAddressHelper.HexToBase58(hex))).ToArray();

        public JObject Log(long block, string txHash, int logIndex, string toHex, int value = 1) => new()
        {
            ["address"] = TronUSDtAddressHelper.Base58ToHex(_item.SmartContractAddress),
            ["blockNumber"] = "0x" + block.ToString("x"), ["blockHash"] = "0x" + new string('b', 64),
            ["transactionHash"] = txHash, ["transactionIndex"] = "0x3",
            ["logIndex"] = "0x" + logIndex.ToString("x"), ["removed"] = false,
            ["data"] = "0x" + (Units * value).ToString("x").PadLeft(64, '0'),
            ["topics"] = new JArray(TransferSignature, Topic(HexAddress(0xf)), Topic(toHex))
        };

        public Task<RangeTransfer[]> ReadRange(long from, long to, InvoiceEntity[] invoices) =>
            Listener.ReadRange(PaymentMethodId, from, to, invoices, TestContext.Current.CancellationToken);

        public void Dispose()
        {
            _httpClient.Dispose();
            _aggregator.Dispose();
        }
    }

    private sealed record RangeTransfer(string Id, string DestinationKey, string From, string To, BigInteger Amount, long? BlockHeight);

    // A public method cannot expose the protected nested USDtTransferMatch, so matches are mapped to a test-owned record.
    // Stored payments, confirmation updates and cursor saves land in one ordered event list.
    private sealed class RecordingTronListener(RecordingSettings settings, EventAggregator aggregator, TronUSDtRPCProvider rpc,
        USDtPluginConfiguration config, USDtTrackedInvoiceProvider tracked, PaymentMethodHandlerDictionary handlers,
        List<(string Kind, object Value)> events)
        : TronUSDtListener(settings, aggregator, rpc, config, null!, tracked, NullLogger<TronUSDtListener>.Instance, handlers, null!)
    {
        public async Task<RangeTransfer[]> ReadRange(PaymentMethodId pmi, long from, long to, InvoiceEntity[] invoices,
            CancellationToken cancellationToken) =>
            (await GetRangeTransfersAsync(pmi, from, to,
                invoices.ToDictionary(invoice => invoice.GetPaymentPrompt(pmi)!.Destination.ToLowerInvariant()), cancellationToken))
            .Select(match => new RangeTransfer(match.TransactionId, match.DestinationKey, match.From, match.To, match.TotalAmount, match.BlockHeight))
            .ToArray();

        protected override Task<PaymentEntity?> AddPaymentAsync(PaymentData paymentData, string transactionId)
        {
            events.Add(("add", paymentData));
            return Task.FromResult<PaymentEntity?>(null);
        }

        protected override Task UpdatePaymentsAsync(List<PaymentEntity> payments)
        {
            events.Add(("update", payments));
            return Task.CompletedTask;
        }
    }

    private sealed class RecordingSettings(List<(string Kind, object Value)> events) : ISettingsRepository
    {
        public Task<T?> GetSettingAsync<T>(string? name = null) where T : class => Task.FromResult<T?>(null);

        public Task UpdateSetting<T>(T obj, string? name = null) where T : class
        {
            events.Add(("save", Assert.IsType<EVMBasedListenerState>(obj).LastBlockHeight));
            return Task.CompletedTask;
        }

        public Task<T> WaitSettingsChanged<T>(CancellationToken cancellationToken = default) where T : class =>
            throw new NotSupportedException();
    }

    private sealed class ManualClock : TimeProvider
    {
        public DateTimeOffset Now { get; set; } = new(2026, 11, 10, 12, 0, 0, TimeSpan.Zero);
        public void Advance(int seconds) => Now = Now.AddSeconds(seconds);
        public override DateTimeOffset GetUtcNow() => Now;
    }

    private sealed class RangeInvoiceSource : IUSDtInvoiceSource
    {
        public Dictionary<string, InvoiceEntity> StoredInvoices { get; } = new();

        public Task<InvoiceEntity[]> GetMonitoredInvoices(PaymentMethodId pmi, CancellationToken ct) =>
            Task.FromResult(StoredInvoices.Values.ToArray());
        public Task<InvoiceEntity[]> GetClosedInvoicesSince(DateTimeOffset since, CancellationToken ct) => Task.FromResult<InvoiceEntity[]>([]);
        public Task<InvoiceEntity[]> GetInvoices(string[] ids, CancellationToken ct) =>
            Task.FromResult(ids.Where(StoredInvoices.ContainsKey).Select(id => StoredInvoices[id]).ToArray());
    }

    private sealed class HttpClientFactory(HttpClient client) : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => client;
    }

    private sealed class RangeRpc : HttpMessageHandler
    {
        public long Head { get; set; }
        public List<JObject> Logs { get; } = [];
        public Func<long, long> BlockTimestamp { get; set; } = h => 1_793_000_000 + 3 * h;
        // Each eth_getLogs call takes the next entry: null lets the call through, anything else fails it.
        public Queue<object?> GetLogsFailures { get; } = new();
        // A lagging backend: the next eth_getLogs answers as if the chain ended at this block (an empty success
        // above it, as TronGrid does past a node's head), then the backend catches up.
        public long? HideLogsAbove { get; set; }
        // Blocks the node does not serve yet: eth_getBlockByNumber answers null for them.
        public HashSet<long> MissingBlocks { get; } = [];
        public List<JObject> Requests { get; } = [];
        // Monotonic arrival time of each request, in step with Requests.
        public List<long> Arrivals { get; } = [];
        public int RateLimitedCalls { get; private set; }
        private TimeSpan? _throttleWindow;
        private long? _lastThrottledArrival;

        public static long ParseBlock(JToken? value) => Convert.ToInt64(value!.Value<string>()![2..], 16);

        // TronGrid past the daily cap: from now on, a call arriving less than the window after the previous call gets HTTP 429.
        public void ThrottleCallsCloserThan(TimeSpan window)
        {
            _throttleWindow = window;
            _lastThrottledArrival = null;
        }

        public TimeSpan GapBefore(int requestIndex) => Stopwatch.GetElapsedTime(Arrivals[requestIndex - 1], Arrivals[requestIndex]);

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var input = JObject.Parse(await request.Content!.ReadAsStringAsync(ct));
            var arrival = Stopwatch.GetTimestamp();
            Requests.Add(input);
            Arrivals.Add(arrival);
            if (_throttleWindow is { } window)
            {
                var tooSoon = _lastThrottledArrival is { } last && Stopwatch.GetElapsedTime(last, arrival) < window;
                _lastThrottledArrival = arrival;
                if (tooSoon)
                {
                    RateLimitedCalls++;
                    return new HttpResponseMessage(HttpStatusCode.TooManyRequests)
                    {
                        Content = new StringContent(
                            "Exceed the user daily usage (100000), the maximum query frequency is 1 time per second")
                    };
                }
            }

            JToken result;
            switch (input.Value<string>("method"))
            {
                case "eth_blockNumber":
                    result = "0x" + Head.ToString("x");
                    break;
                case "eth_getBlockByNumber":
                    var number = ParseBlock(input["params"]![0]);
                    if (MissingBlocks.Contains(number))
                    {
                        result = JValue.CreateNull();
                        break;
                    }
                    result = new JObject
                    {
                        ["number"] = "0x" + number.ToString("x"),
                        ["hash"] = "0x" + number.ToString("x").PadLeft(64, '0'),
                        ["timestamp"] = "0x" + BlockTimestamp(number).ToString("x"),
                        ["transactions"] = new JArray()
                    };
                    break;
                case "eth_getLogs":
                    if (GetLogsFailures.TryDequeue(out var failure) && failure is not null)
                    {
                        if (failure is HttpStatusCode status)
                            return new HttpResponseMessage(status);
                        return Reply(new JObject { ["jsonrpc"] = "2.0", ["id"] = input["id"], ["error"] = (JObject)failure });
                    }
                    var indexedUpTo = HideLogsAbove;
                    HideLogsAbove = null;
                    result = new JArray(Matching((JObject)input["params"]![0]!, indexedUpTo));
                    break;
                default:
                    throw new InvalidOperationException($"Unexpected RPC method {input.Value<string>("method")}.");
            }
            return Reply(new JObject { ["jsonrpc"] = "2.0", ["id"] = input["id"], ["result"] = result });
        }

        // TronGrid filters server side: the block range and the OR-list on the recipient topic.
        private IEnumerable<JObject> Matching(JObject filter, long? indexedUpTo)
        {
            var from = ParseBlock(filter["fromBlock"]);
            var to = Math.Min(ParseBlock(filter["toBlock"]), indexedUpTo ?? long.MaxValue);
            HashSet<string>? recipients = null;
            if (filter["topics"] is JArray { Count: > 2 } topics)
            {
                recipients = topics[2] switch
                {
                    JArray list => list.Select(t => t.Value<string>()!).ToHashSet(StringComparer.OrdinalIgnoreCase),
                    { Type: JTokenType.String } single => new HashSet<string>(StringComparer.OrdinalIgnoreCase) { single.Value<string>()! },
                    _ => null
                };
            }
            foreach (var log in Logs)
            {
                // A log without a block number passes the range filter, so the listener has to reject it, not this fake.
                var blockToken = log["blockNumber"];
                if (blockToken is { Type: not JTokenType.Null } && (ParseBlock(blockToken) < from || ParseBlock(blockToken) > to))
                    continue;
                if (recipients is not null && !recipients.Contains(log["topics"]![2]!.Value<string>()!))
                    continue;
                yield return log;
            }
        }

        private static HttpResponseMessage Reply(JObject body) =>
            new(HttpStatusCode.OK) { Content = new StringContent(body.ToString()) };
    }
}
