using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Numerics;
using System.Threading;
using System.Threading.Tasks;
using BTCPayServer.Abstractions.Contracts;
using BTCPayServer.Data;
using BTCPayServer.Events;
using BTCPayServer.Payments;
using BTCPayServer.Plugins.USDt.Configuration;
using BTCPayServer.Plugins.USDt.Services.Payments;
using BTCPayServer.Services.Invoices;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Nethereum.Hex.HexTypes;
using Nethereum.JsonRpc.Client;
using Nethereum.RPC.Eth.DTOs;
using Nethereum.Web3;

namespace BTCPayServer.Plugins.USDt.Services;

public abstract class USDtListener<TConfigurationItem, TPaymentData>(
    ISettingsRepository settingsRepository,
    EventAggregator eventAggregator,
    USDtRPCProvider<TConfigurationItem> rpcProvider,
    USDtChainActivationService activationService,
    USDtTrackedInvoiceProvider trackedInvoiceProvider,
    ILogger logger,
    PaymentMethodHandlerDictionary handlers,
    PaymentService paymentService) : IHostedService
    where TConfigurationItem : USDtPluginConfigurationItem, IUSDtRpcConfigurationItem
    where TPaymentData : USDtPaymentData
{
    private CancellationTokenSource? _cts;

    protected abstract IReadOnlyDictionary<PaymentMethodId, TConfigurationItem> GetConfigurations();
    protected abstract string GetListenerStateSettingKey(TConfigurationItem config);
    protected abstract Task<IReadOnlyCollection<USDtTransferMatch>> GetTransfersAsync(
        PaymentMethodId paymentMethodId,
        BlockWithTransactions block,
        IReadOnlyDictionary<string, InvoiceEntity> invoicesPerAddress,
        CancellationToken stoppingToken);
    protected virtual Task<IReadOnlyCollection<USDtTransferMatch>> GetRangeTransfersAsync(
        PaymentMethodId paymentMethodId,
        long fromBlock,
        long toBlock,
        IReadOnlyDictionary<string, InvoiceEntity> invoicesPerAddress,
        CancellationToken stoppingToken)
    {
        throw new NotSupportedException($"{GetType().Name} does not scan block ranges.");
    }
    protected abstract TPaymentData CreatePaymentDetails(
        string from,
        string to,
        string transactionId,
        int confirmations,
        long blockHeight);

    protected abstract string RateLimitNodeName { get; }

    protected virtual bool UseExponentialRateLimitBackoff => false;
    // Range listeners scan [cursor + 1, safe head] in chunks with one filtered query per chunk; the others walk block by block.
    protected virtual bool UseRangeScan => false;
    internal TimeProvider Clock { get; set; } = TimeProvider.System;
    // Spacing of range-path calls while rate limited; settable so a test can shrink it.
    internal TimeSpan RateLimitedCallSpacing { get; set; } = USDtRangeScanPolicy.RateLimitedCallSpacing;
    // Pacing lives on the listener, not in RangeScanState, so it survives LoopIndex re-entry after an error.
    private readonly object _rangeCallPacingLock = new();
    private DateTimeOffset? _rangeCallPacingUntil;
    private long? _lastRangeCallTimestamp;
    protected virtual long CreateInitialLastBlockHeight(HexBigInteger latestBlockNumber) => (long)latestBlockNumber.Value - 1;
    protected virtual long GetHeadLagBlocks(TConfigurationItem configurationItem) => 0;
    protected virtual TimeSpan GetHeadPollingDelay(TConfigurationItem configurationItem) => TimeSpan.FromSeconds(1);
    protected virtual LogLevel EmptyQueueBlockAdvanceLogLevel => LogLevel.Information;
    protected virtual IDisposable? BeginLoggingScope(PaymentMethodId paymentMethodId) => null;
    protected virtual string NormalizeDestinationKey(string destination) => destination.ToLowerInvariant();
    protected virtual string GetLogContext(TConfigurationItem configurationItem)
    {
        return $"{configurationItem.GetPaymentMethodId()} ({configurationItem.Chain})";
    }

    public Task StartAsync(CancellationToken cancellationToken)
    {
        var configurations = GetConfigurations();
        if (configurations.Count == 0)
            return Task.CompletedTask;

        _cts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        foreach (var configurationItem in configurations.Values)
            _ = LoopIndex(configurationItem, _cts.Token);
        return Task.CompletedTask;
    }

    public Task StopAsync(CancellationToken cancellationToken)
    {
        _cts?.Cancel();
        return Task.CompletedTask;
    }

    private async Task LoopIndex(TConfigurationItem configurationItem, CancellationToken stoppingToken)
    {
        var paymentMethodId = configurationItem.GetPaymentMethodId();
        var logContext = GetLogContext(configurationItem);
        var rateLimitBackoffMs = USDtListenerShared.InitialRateLimitBackoffMs;
        while (!stoppingToken.IsCancellationRequested)
            try
            {
                using var _ = BeginLoggingScope(paymentMethodId);
                if (!await activationService.IsActivatedAsync(paymentMethodId, stoppingToken))
                {
                    logger.LogDebug(
                        "Skipping indexing for {Listener}; no store has activated this payment method yet",
                        logContext);
                    await Task.Delay(30_000, stoppingToken);
                    continue;
                }

                var listenerState = await LoadTrackingState(configurationItem);
                if (UseRangeScan)
                {
                    var rangeState = await GetRangeEntryStateAsync(configurationItem, listenerState, stoppingToken);
                    var scanState = new RangeScanState();
                    while (!stoppingToken.IsCancellationRequested)
                    {
                        var delay = await RunRangeTickAsync(configurationItem, rangeState, scanState, stoppingToken);
                        rateLimitBackoffMs = USDtListenerShared.InitialRateLimitBackoffMs;
                        await Task.Delay(delay, stoppingToken);
                    }

                    continue;
                }

                var web3Client = rpcProvider.GetWeb3Client(paymentMethodId);
                var latestBlockNumber = await web3Client.Eth.Blocks.GetBlockNumber.SendRequestAsync(
                    BlockParameter.CreateLatest());
                if (listenerState == null)
                {
                    logger.LogInformation("No tracking state found for {Listener}, new blockchain",
                        logContext);

                    listenerState = new EVMBasedListenerState
                    {
                        LastBlockHeight = CreateInitialLastBlockHeight(latestBlockNumber)
                    };
                    await SetTrackingState(configurationItem, listenerState);
                }
                else
                {
                    logger.LogInformation(
                        "Tracking state for {Listener}, current={CurrentBlockNumber}, latest={LatestBlockNumber}",
                        logContext, listenerState.LastBlockHeight, latestBlockNumber);
                }

                var safeHeadLagBlocks = GetHeadLagBlocks(configurationItem);
                var latestSafeBlockHeight = Math.Max(-1, (long)latestBlockNumber.Value - safeHeadLagBlocks);
                while (!stoppingToken.IsCancellationRequested)
                {
                    var invoices = (await trackedInvoiceProvider.GetTrackedInvoices(paymentMethodId, stoppingToken))
                        .Where(invoice => invoice.GetPaymentPrompt(paymentMethodId)?.Activated is true)
                        .ToArray();
                    if (invoices.Length == 0)
                    {
                        var lastBlockNumber = await web3Client.Eth.Blocks.GetBlockNumber.SendRequestAsync();
                        if (lastBlockNumber.Value > listenerState.LastBlockHeight)
                        {
                            logger.Log(EmptyQueueBlockAdvanceLogLevel,
                                "New block avoid for {PaymentMethodId} from {BlockNumber} to {NewBlockNumber}",
                                paymentMethodId, listenerState.LastBlockHeight, lastBlockNumber.Value);
                            listenerState.LastBlockHeight = (long)lastBlockNumber.Value;
                        }

                        await Task.Delay(30_000, stoppingToken);
                    }
                    else
                    {
                        var nextBlockHeight = listenerState.LastBlockHeight + 1;
                        if (nextBlockHeight > latestSafeBlockHeight)
                        {
                            latestBlockNumber = await web3Client.Eth.Blocks.GetBlockNumber.SendRequestAsync();
                            latestSafeBlockHeight = Math.Max(-1, (long)latestBlockNumber.Value - safeHeadLagBlocks);
                        }

                        if (nextBlockHeight > latestSafeBlockHeight)
                        {
                            logger.LogDebug(
                                "Waiting for a safe indexing head on {Listener}, next={NextBlockNumber}, latest={LatestBlockNumber}, lag={HeadLagBlocks}",
                                logContext, nextBlockHeight, latestBlockNumber.Value, safeHeadLagBlocks);
                            await Task.Delay(GetHeadPollingDelay(configurationItem), stoppingToken);
                            continue;
                        }

                        var block =
                            await web3Client.Eth.Blocks.GetBlockWithTransactionsByNumber.SendRequestAsync(
                                new BlockParameter(new HexBigInteger(nextBlockHeight)));

                        if (block != null)
                        {
                            await OnNewBlockToIndex(paymentMethodId, invoices, block, stoppingToken);
                            logger.LogInformation("New block indexed for {Listener} {BlockNumber}",
                                logContext, block.Number);

                            listenerState.LastBlockHeight = (long)block.Number.Value;
                        }
                        else
                        {
                            logger.LogInformation(
                                "Block not present on node yet for {Listener} {BlockNumber}",
                                logContext, listenerState.LastBlockHeight);
                            await Task.Delay(GetHeadPollingDelay(configurationItem), stoppingToken);
                        }
                    }

                    await SetTrackingState(configurationItem, listenerState);
                    rateLimitBackoffMs = USDtListenerShared.InitialRateLimitBackoffMs;
                }
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
            }
            catch (USDtListenerTransientException e)
            {
                logger.LogInformation(e,
                    "Temporary indexing delay for {Listener}. Retrying in {DelayMs} ms",
                    logContext, e.RetryDelayMs);
                await Task.Delay(e.RetryDelayMs, stoppingToken);
            }
            catch (RpcClientTimeoutException)
            {
                logger.LogWarning(
                    "Timeout while indexing {Listener}, is the node running? Retrying in 10 seconds",
                    logContext);
                await Task.Delay(5_000, stoppingToken);
            }
            catch (RpcClientUnknownException e) when (USDtListenerShared.IsRateLimitException(e))
            {
                if (UseRangeScan)
                    StartRateLimitPacing();
                if (UseExponentialRateLimitBackoff)
                {
                    var retryDelayMs = USDtListenerShared.CalculateRateLimitDelayMs(
                        rateLimitBackoffMs,
                        Random.Shared.NextDouble());
                    logger.LogWarning(
                        "Rate limit exceeded while indexing {Listener}, use a {NodeName} node with higher limits if possible. Retrying in {DelayMs} ms",
                        logContext, RateLimitNodeName, retryDelayMs);
                    await Task.Delay(retryDelayMs, stoppingToken);
                    rateLimitBackoffMs = USDtListenerShared.GetNextRateLimitBackoffMs(rateLimitBackoffMs);
                }
                else
                {
                    logger.LogWarning(
                        "Rate limit exceeded while indexing {Listener}, use a {NodeName} node with higher limits if possible. Retrying in 10 seconds",
                        logContext, RateLimitNodeName);
                    await Task.Delay(10_000, stoppingToken);
                }
            }
            catch (Exception e)
            {
                logger.LogError(e, "An error occurred while indexing {Listener}", logContext);
                await Task.Delay(10_000, stoppingToken);
            }
    }

    /// <summary>
    /// The range path's state on (re-)entry to the loop. A saved state is used as is: the first pass reads the
    /// head itself, so reading it here too would cost a call on every re-entry, the very calls a rate limit refuses.
    /// Only a first start reads the head, to create the initial state.
    /// </summary>
    internal async Task<EVMBasedListenerState> GetRangeEntryStateAsync(
        TConfigurationItem configurationItem,
        EVMBasedListenerState? savedState,
        CancellationToken stoppingToken)
    {
        var logContext = GetLogContext(configurationItem);
        if (savedState != null)
        {
            logger.LogInformation("Tracking state for {Listener}, current={CurrentBlockNumber}; the first pass reads the head",
                logContext, savedState.LastBlockHeight);
            return savedState;
        }

        await PaceRangeCallAsync(stoppingToken);
        var latestBlockNumber = await rpcProvider.GetWeb3Client(configurationItem.GetPaymentMethodId())
            .Eth.Blocks.GetBlockNumber.SendRequestAsync(BlockParameter.CreateLatest());
        logger.LogInformation("No tracking state found for {Listener}, new blockchain", logContext);
        var listenerState = new EVMBasedListenerState { LastBlockHeight = CreateInitialLastBlockHeight(latestBlockNumber) };
        await SetTrackingState(configurationItem, listenerState);
        return listenerState;
    }

    /// <summary>
    /// Called by the loop's rate-limit handler in range mode. Past TronGrid's daily cap only 1 call per second is
    /// served until the counter resets at 00:00 UTC, so until then every range-path call is spaced
    /// <see cref="RateLimitedCallSpacing"/> apart: detection slows down instead of stopping.
    /// </summary>
    internal void StartRateLimitPacing()
    {
        var until = USDtRangeScanPolicy.NextDailyReset(Clock.GetUtcNow());
        lock (_rangeCallPacingLock)
        {
            if (_rangeCallPacingUntil == until)
                return;
            _rangeCallPacingUntil = until;
        }

        logger.LogWarning("Rate limited: range indexing calls are spaced {Spacing} apart until {Until}",
            RateLimitedCallSpacing, until);
    }

    /// <summary>
    /// Every RPC of the range path goes through here first. It records when each call starts (on a monotonic
    /// clock) and, while rate limited, waits until the spacing since the previous call has passed.
    /// </summary>
    private protected async Task PaceRangeCallAsync(CancellationToken stoppingToken)
    {
        TimeSpan wait;
        DateTimeOffset? endedAt = null;
        lock (_rangeCallPacingLock)
        {
            if (_rangeCallPacingUntil is { } until && Clock.GetUtcNow() >= until)
            {
                _rangeCallPacingUntil = null;
                endedAt = until;
            }

            var now = Clock.GetTimestamp();
            var start = now;
            if (_rangeCallPacingUntil is not null && _lastRangeCallTimestamp is { } last)
            {
                var earliest = last + (long)(RateLimitedCallSpacing.TotalSeconds * Clock.TimestampFrequency);
                if (earliest > now)
                    start = earliest;
            }

            _lastRangeCallTimestamp = start;
            wait = Clock.GetElapsedTime(now, start);
        }

        if (endedAt is { } ended)
            logger.LogInformation("Rate-limit pacing of range indexing calls ended at {Until}", ended);
        if (wait > TimeSpan.Zero)
            await Task.Delay(wait, stoppingToken);
    }

    /// <summary>
    /// One tick of the range path: choose the lane, and when a pass is due read the head and scan every
    /// chunk up to the safe head. Each chunk's payments are stored before the cursor moves to its end and
    /// is saved, so a failure or restart rescans the chunk instead of skipping it. Any failure propagates
    /// to the loop, which waits and retries from the saved cursor.
    /// </summary>
    internal async Task<TimeSpan> RunRangeTickAsync(
        TConfigurationItem configurationItem,
        EVMBasedListenerState listenerState,
        RangeScanState scanState,
        CancellationToken stoppingToken)
    {
        var paymentMethodId = configurationItem.GetPaymentMethodId();
        var logContext = GetLogContext(configurationItem);
        var tickDelay = GetHeadPollingDelay(configurationItem);
        var now = Clock.GetUtcNow();
        var invoices = (await trackedInvoiceProvider.GetTrackedInvoices(paymentMethodId, stoppingToken))
            .Where(invoice => invoice.GetPaymentPrompt(paymentMethodId)?.Activated is true)
            .ToArray();

        var lane = USDtRangeScanPolicy.ChooseLane(invoices, paymentMethodId, now);
        if (lane != scanState.LastLane)
        {
            logger.LogInformation("Indexing lane for {Listener} is now {Lane}", logContext, lane);
            scanState.LastLane = lane;
        }

        if (!USDtRangeScanPolicy.PassDue(lane, now, scanState.LastPassAt))
            return tickDelay;

        var web3Client = rpcProvider.GetWeb3Client(paymentMethodId);
        await PaceRangeCallAsync(stoppingToken);
        var head = (long)(await web3Client.Eth.Blocks.GetBlockNumber.SendRequestAsync()).Value;
        scanState.LastPassAt = now;

        if (lane == ScanLane.Idle)
        {
            if (head > listenerState.LastBlockHeight)
            {
                logger.Log(EmptyQueueBlockAdvanceLogLevel,
                    "New block avoid for {PaymentMethodId} from {BlockNumber} to {NewBlockNumber}",
                    paymentMethodId, listenerState.LastBlockHeight, head);
                listenerState.LastBlockHeight = head;
                await SetTrackingState(configurationItem, listenerState);
            }

            return tickDelay;
        }

        var safeHead = head - GetHeadLagBlocks(configurationItem);
        var advanced = false;
        while (USDtRangeScanPolicy.NextChunk((long)listenerState.LastBlockHeight, safeHead) is { } chunk)
        {
            await ScanRangeAsync(paymentMethodId, invoices, chunk.From, chunk.To, stoppingToken);
            listenerState.LastBlockHeight = chunk.To;
            await SetTrackingState(configurationItem, listenerState);
            advanced = true;
        }

        // Confirmations derive from the cursor, so a tick that scanned nothing cannot change them.
        if (advanced && invoices.Any(invoice => GetPendingPayments(invoice, paymentMethodId).Any()))
            await UpdatePendingConfirmations(paymentMethodId, invoices, (long)listenerState.LastBlockHeight);

        return tickDelay;
    }

    private async Task ScanRangeAsync(
        PaymentMethodId paymentMethodId,
        InvoiceEntity[] invoices,
        long fromBlock,
        long toBlock,
        CancellationToken stoppingToken)
    {
        var invoicesPerAddress = GetInvoicesPerAddress(paymentMethodId, invoices);
        // The query also re-reads the blocks just before the chunk: a backend that has not indexed them yet
        // answers with an empty success, so a transfer the previous pass missed is found here.
        var queryFromBlock = Math.Max(0, fromBlock - USDtRangeScanPolicy.RescanOverlapBlocks);
        var matches = await GetRangeTransfersAsync(paymentMethodId, queryFromBlock, toBlock, invoicesPerAddress, stoppingToken);

        // A transfer already stored (found again in the overlap) needs no timestamp and is not offered again.
        var owned = new List<(USDtTransferMatch Match, long BlockHeight, InvoiceEntity Invoice)>();
        foreach (var match in matches)
        {
            if (match.AlreadyStored || !invoicesPerAddress.TryGetValue(match.DestinationKey, out var invoice))
                continue;
            var blockHeight = match.BlockHeight ??
                              throw new InvalidOperationException(
                                  $"USDt transfer {match.TransactionId} in blocks {fromBlock}-{toBlock} has no block height.");
            owned.Add((match, blockHeight, invoice));
        }

        // A stable sort: transfers in one block keep the order the query returned them in.
        owned = owned.OrderBy(entry => entry.BlockHeight).ToList();

        // Every timestamp is read before anything is stored, so a failed read stores nothing for this chunk.
        var blockTimes = new Dictionary<long, DateTimeOffset>();
        foreach (var blockHeight in owned.Select(entry => entry.BlockHeight).Distinct())
            blockTimes[blockHeight] = await GetBlockTimestampAsync(paymentMethodId, blockHeight, stoppingToken);

        foreach (var (match, blockHeight, invoice) in owned)
        {
            var blockTime = blockTimes[blockHeight];
            if (USDtRangeScanPolicy.PredatesInvoice(blockTime, invoice))
            {
                logger.LogWarning(
                    "Transfer {TransactionId} is not counted for invoice {InvoiceId}: its block time {BlockTime} is before the invoice time {InvoiceTime} less the ownership margin",
                    match.TransactionId, invoice.Id, blockTime, invoice.InvoiceTime);
                continue;
            }

            await HandlePaymentData(
                paymentMethodId,
                match.From,
                match.To,
                match.TotalAmount,
                match.TransactionId,
                0,
                blockHeight,
                blockTime,
                invoice);
        }

        logger.LogInformation(
            "Range indexed for {Listener} {FromBlock}-{ToBlock} (queried from {QueryFromBlock}), {AddressCount} addresses, {TransferCount} transfers, {StoredCount} already stored",
            GetLogContext(GetConfig(paymentMethodId)), fromBlock, toBlock, queryFromBlock, invoicesPerAddress.Count,
            matches.Count, matches.Count(match => match.AlreadyStored));
    }

    internal async Task<DateTimeOffset> GetBlockTimestampAsync(
        PaymentMethodId paymentMethodId,
        long blockHeight,
        CancellationToken stoppingToken)
    {
        stoppingToken.ThrowIfCancellationRequested();
        var web3Client = rpcProvider.GetWeb3Client(paymentMethodId);
        await PaceRangeCallAsync(stoppingToken);
        var block = await web3Client.Eth.Blocks.GetBlockWithTransactionsHashesByNumber.SendRequestAsync(
            new BlockParameter(new HexBigInteger(blockHeight)));
        // Retry after one block time: each retry repeats the pass's calls, so a faster retry would only burn quota.
        if (block == null)
            throw new USDtListenerTransientException(
                $"Block {blockHeight} for {paymentMethodId} is not present on the node yet",
                retryDelayMs: (int)GetHeadPollingDelay(GetConfig(paymentMethodId)).TotalMilliseconds);

        if (USDtListenerShared.TryGetBlockTimestamp(block.Timestamp, out var timestamp))
            return timestamp;

        logger.LogWarning(
            "Block {BlockNumber} did not contain a valid Unix timestamp; using the current time for detected payments",
            blockHeight);
        return Clock.GetUtcNow();
    }

    protected virtual Task<PaymentEntity?> AddPaymentAsync(PaymentData paymentData, string transactionId)
    {
        return paymentService.AddPayment(paymentData, [transactionId]);
    }

    protected virtual Task UpdatePaymentsAsync(List<PaymentEntity> payments)
    {
        return paymentService.UpdatePayments(payments);
    }

    private async Task SetTrackingState(TConfigurationItem config, EVMBasedListenerState trackingState)
    {
        await settingsRepository.UpdateSetting(trackingState, GetListenerStateSettingKey(config));
    }

    private async Task<EVMBasedListenerState?> LoadTrackingState(TConfigurationItem config)
    {
        return await settingsRepository.GetSettingAsync<EVMBasedListenerState>(GetListenerStateSettingKey(config));
    }

    private Task ReceivedPayment(InvoiceEntity invoice, PaymentEntity payment)
    {
        logger.LogInformation(
            "Invoice {InvoiceId} received payment {PaymentValue} {PaymentCurrency} {PaymentId}",
            invoice.Id, payment.Value, payment.Currency, payment.Id);

        eventAggregator.Publish(
            new InvoiceEvent(invoice, InvoiceEvent.ReceivedPayment) { Payment = payment });
        return Task.CompletedTask;
    }

    private TConfigurationItem GetConfig(PaymentMethodId paymentMethodId)
    {
        return GetConfigurations()[paymentMethodId];
    }

    private async Task UpdatePaymentStates(
        PaymentMethodId paymentMethodId,
        InvoiceEntity[] invoices,
        BlockWithTransactions block,
        CancellationToken stoppingToken)
    {
        if (invoices.Length == 0)
            return;

        var invoicesPerAddress = GetInvoicesPerAddress(paymentMethodId, invoices);

        var matches = await GetTransfersAsync(paymentMethodId, block, invoicesPerAddress, stoppingToken);
        var paymentTimestamp = GetPaymentTimestamp(block);
        foreach (var match in matches)
        {
            if (!invoicesPerAddress.TryGetValue(match.DestinationKey, out var invoice))
                continue;

            await HandlePaymentData(
                paymentMethodId,
                match.From,
                match.To,
                match.TotalAmount,
                match.TransactionId,
                0,
                (long)block.Number.Value,
                paymentTimestamp,
                invoice);
        }

        await UpdatePendingConfirmations(paymentMethodId, invoices, (long)block.Number.Value);
    }

    private Dictionary<string, InvoiceEntity> GetInvoicesPerAddress(PaymentMethodId paymentMethodId, InvoiceEntity[] invoices)
    {
        return invoices
            .Select(invoice => (Invoice: invoice, Destination: invoice.GetPaymentPrompt(paymentMethodId)?.Destination))
            .Where(tuple => !string.IsNullOrEmpty(tuple.Destination))
            .GroupBy(tuple => NormalizeDestinationKey(tuple.Destination!))
            .ToDictionary(group => group.Key, group => group.First().Invoice);
    }

    private async Task UpdatePendingConfirmations(
        PaymentMethodId paymentMethodId,
        InvoiceEntity[] invoices,
        long headHeight)
    {
        var handler = handlers[paymentMethodId];
        List<(PaymentEntity Payment, InvoiceEntity Invoice)> updatedPaymentEntities = [];

        foreach (var invoice in invoices)
        foreach (var payment in GetPendingPayments(invoice, paymentMethodId))
        {
            var paymentData = (USDtPaymentData)handler.ParsePaymentDetails(payment.Details);
            var confDiff = headHeight - paymentData.BlockHeight;
            var confs = confDiff < 0 ? 0 : (long)confDiff;
            paymentData.ConfirmationCount = confs > int.MaxValue ? int.MaxValue : (int)confs;

            payment.Status = paymentData.PaymentConfirmed(invoice.SpeedPolicy)
                ? PaymentStatus.Settled
                : PaymentStatus.Processing;
            payment.SetDetails(handler, paymentData);

            updatedPaymentEntities.Add((payment, invoice));
        }

        await UpdatePaymentsAsync(updatedPaymentEntities.Select(tuple => tuple.Payment).ToList());
        foreach (var group in updatedPaymentEntities.GroupBy(entity => entity.Invoice))
            if (group.Any())
                eventAggregator.Publish(new InvoiceNeedUpdateEvent(group.Key.Id));
    }

    private async Task OnNewBlockToIndex(
        PaymentMethodId paymentMethodId,
        InvoiceEntity[] invoices,
        BlockWithTransactions block,
        CancellationToken stoppingToken)
    {
        await UpdatePaymentStates(paymentMethodId, invoices, block, stoppingToken);
    }

    private async Task HandlePaymentData(
        PaymentMethodId paymentMethodId,
        string from,
        string to,
        BigInteger totalAmount,
        string txId,
        int confirmations,
        long blockHeight,
        DateTimeOffset paymentTimestamp,
        InvoiceEntity invoice)
    {
        var config = GetConfig(paymentMethodId);
        var handler = handlers[paymentMethodId];
        var totalAmountBigDecimal = decimal.Parse(
            Web3.Convert.FromWeiToBigDecimal(totalAmount, config.Divisibility).ToString(),
            CultureInfo.InvariantCulture);

        var details = CreatePaymentDetails(from, to, txId, confirmations, blockHeight);

        var paymentData = new PaymentData
        {
            Status = details.PaymentConfirmed(invoice.SpeedPolicy) ? PaymentStatus.Settled : PaymentStatus.Processing,
            Amount = totalAmountBigDecimal,
            Created = paymentTimestamp,
            Id = txId,
            Currency = config.Currency,
            InvoiceDataId = invoice.Id
        }.Set(invoice, handler, details);

        var payment = await AddPaymentAsync(paymentData, txId);
        if (payment != null)
            await ReceivedPayment(invoice, payment);
    }

    private DateTimeOffset GetPaymentTimestamp(BlockWithTransactions block)
    {
        var now = DateTimeOffset.UtcNow;
        if (USDtListenerShared.TryGetBlockTimestamp(block.Timestamp, out var timestamp))
            return timestamp;

        logger.LogWarning(
            "Block {BlockNumber} did not contain a valid Unix timestamp; using the current time for detected payments",
            block.Number);
        return now;
    }

    private static IEnumerable<PaymentEntity> GetPendingPayments(InvoiceEntity invoice, PaymentMethodId paymentMethodId)
    {
        return invoice.GetPayments(false)
            .Where(p => p.PaymentMethodId == paymentMethodId)
            .Where(p => p.Status == PaymentStatus.Processing);
    }

    protected sealed record USDtTransferMatch(
        string DestinationKey,
        string From,
        string To,
        BigInteger TotalAmount,
        string TransactionId,
        long? BlockHeight = null,
        bool AlreadyStored = false);
}

internal sealed class USDtListenerTransientException(string message, Exception? innerException = null, int retryDelayMs = 1_000)
    : Exception(message, innerException)
{
    public int RetryDelayMs { get; } = retryDelayMs;
}
