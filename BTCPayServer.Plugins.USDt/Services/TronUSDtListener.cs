using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using System.Threading;
using System.Threading.Tasks;
using BTCPayServer.Abstractions.Contracts;
using BTCPayServer.Data;
using BTCPayServer.Payments;
using BTCPayServer.Plugins.USDt.Configuration;
using BTCPayServer.Plugins.USDt.Configuration.Tron;
using BTCPayServer.Plugins.USDt.Services.Payments;
using BTCPayServer.Services.Invoices;
using Microsoft.Extensions.Logging;
using Nethereum.Contracts;
using Nethereum.Contracts.Standards.ERC20.ContractDefinition;
using Nethereum.Hex.HexTypes;
using Nethereum.JsonRpc.Client;
using Nethereum.RPC.Eth.DTOs;

namespace BTCPayServer.Plugins.USDt.Services;

public class TronUSDtListener(
    ISettingsRepository settingsRepository,
    EventAggregator eventAggregator,
    TronUSDtRPCProvider tronUSDtRpcProvider,
    USDtPluginConfiguration usdtPluginConfiguration,
    USDtChainActivationService activationService,
    USDtTrackedInvoiceProvider trackedInvoiceProvider,
    ILogger<TronUSDtListener> logger,
    PaymentMethodHandlerDictionary handlers,
    PaymentService paymentService)
    : USDtListener<TronUSDtLikeConfigurationItem, TronUSDtLikePaymentData>(
        settingsRepository,
        eventAggregator,
        tronUSDtRpcProvider,
        activationService,
        trackedInvoiceProvider,
        logger,
        handlers,
        paymentService)
{
    private readonly ILogger<TronUSDtListener> _logger = logger;
    private readonly USDtTrackedInvoiceProvider _trackedInvoiceProvider = trackedInvoiceProvider;
    private readonly PaymentMethodHandlerDictionary _handlers = handlers;

    protected override IReadOnlyDictionary<PaymentMethodId, TronUSDtLikeConfigurationItem> GetConfigurations()
    {
        return usdtPluginConfiguration.TronUSDtLikeConfigurationItems;
    }

    protected override string GetListenerStateSettingKey(TronUSDtLikeConfigurationItem config)
    {
        return TronUSDtRPCProvider.ListenerStateSettingKey(config);
    }

    protected override string RateLimitNodeName => "Tron";

    protected override bool UseExponentialRateLimitBackoff => true;

    protected override bool UseRangeScan => true;

    protected override TimeSpan GetHeadPollingDelay(TronUSDtLikeConfigurationItem configurationItem)
    {
        return USDtListenerShared.GetBlockPollingDelay(configurationItem.BlockTimeSeconds);
    }

    protected override long GetHeadLagBlocks(TronUSDtLikeConfigurationItem configurationItem)
    {
        return 1;
    }

    protected override long CreateInitialLastBlockHeight(HexBigInteger latestBlockNumber)
    {
        return (long)latestBlockNumber.Value;
    }

    protected override LogLevel EmptyQueueBlockAdvanceLogLevel => LogLevel.Debug;

    protected override Task<IReadOnlyCollection<USDtTransferMatch>> GetTransfersAsync(
        PaymentMethodId paymentMethodId,
        BlockWithTransactions block,
        IReadOnlyDictionary<string, InvoiceEntity> invoicesPerAddress,
        CancellationToken stoppingToken)
    {
        var number = (long)block.Number.Value;
        return GetRangeTransfersAsync(paymentMethodId, number, number, invoicesPerAddress, stoppingToken);
    }

    protected override async Task<IReadOnlyCollection<USDtTransferMatch>> GetRangeTransfersAsync(
        PaymentMethodId paymentMethodId,
        long fromBlock,
        long toBlock,
        IReadOnlyDictionary<string, InvoiceEntity> invoicesPerAddress,
        CancellationToken stoppingToken)
    {
        var web3Client = tronUSDtRpcProvider.GetWeb3Client(paymentMethodId);
        var configuration = usdtPluginConfiguration.TronUSDtLikeConfigurationItems[paymentMethodId];
        var contractAddress = configuration.SmartContractAddress;
        var transferEvent = web3Client.Eth.GetEvent<TransferEventDTO>(
            TronUSDtAddressHelper.Base58ToHex(contractAddress));

        // The keys of invoicesPerAddress are lowercased Base58 and cannot be decoded, so the filter
        // is built from each invoice's own case-preserved destination.
        var recipients = new List<string>();
        foreach (var invoice in invoicesPerAddress.Values)
        {
            var destination = invoice.GetPaymentPrompt(paymentMethodId)?.Destination;
            if (string.IsNullOrWhiteSpace(destination))
                continue;
            try
            {
                recipients.Add(TronUSDtAddressHelper.Base58ToHex(destination));
            }
            catch (FormatException e)
            {
                _logger.LogError(e, "Invoice {InvoiceId} has an invalid TRON destination and is left out of the scan.",
                    invoice.Id);
            }
        }

        var changes = new List<EventLog<TransferEventDTO>>();
        foreach (var batch in EVMUSDtListener.BatchDestinationAddresses(recipients, USDtRangeScanPolicy.MaxRecipientsPerQuery))
        {
            var filter = transferEvent.CreateFilterInput(
                (object[]?)null,
                (object[])batch,
                new BlockParameter(new HexBigInteger(fromBlock)),
                new BlockParameter(new HexBigInteger(toBlock)));
            List<EventLog<TransferEventDTO>> part;
            await PaceRangeCallAsync(stoppingToken);
            try
            {
                part = await transferEvent.GetAllChangesAsync(filter);
            }
            catch (RpcResponseException e)
            {
                throw new InvalidOperationException(
                    $"The TRON node refused eth_getLogs for blocks {fromBlock}-{toBlock} with {batch.Length} recipients: {e.Message}",
                    e);
            }

            if (part == null)
                throw new InvalidOperationException($"Unable to get changes {fromBlock}-{toBlock}");
            changes.AddRange(part);
        }

        var matchedChanges = changes
            .Where(t => !t.Log.Removed && TronUSDtAddressHelper.HexToBase58(t.Log.Address)
                .Equals(contractAddress, StringComparison.Ordinal))
            .Where(t => invoicesPerAddress.ContainsKey(TronUSDtAddressHelper.HexToBase58(t.Event.To).ToLowerInvariant()))
            .Select(t => new USDtTransferMatcher.TransferLogSnapshot(
                t.Event.To,
                t.Event.From,
                t.Event.Value,
                t.Log.TransactionHash,
                t.Log.TransactionIndex?.ToString() ?? string.Empty,
                t.Log.Removed,
                t.Log.LogIndex?.Value,
                t.Log.BlockNumber?.Value))
            .ToArray();
        if (matchedChanges.Length == 0)
            return [];

        var invoiceIds = matchedChanges
            .Select(change => invoicesPerAddress[TronUSDtAddressHelper.HexToBase58(change.To).ToLowerInvariant()].Id)
            .Distinct()
            .ToArray();
        var invoicesWithPayments = await _trackedInvoiceProvider.GetInvoicesWithPayments(invoiceIds, stoppingToken);
        var storedTransfers = invoicesWithPayments.SelectMany(invoice => invoice.GetPayments(false))
            .Where(payment => payment.PaymentMethodId == paymentMethodId)
            .Select(payment =>
            {
                var details = (TronUSDtLikePaymentData)_handlers[paymentMethodId].ParsePaymentDetails(payment.Details);
                return new USDtTransferMatcher.ExistingTransferSnapshot(details.TransactionId,
                    TronUSDtAddressHelper.Base58ToHex(details.To),
                    Nethereum.Web3.Web3.Convert.ToWei(payment.Value, configuration.Divisibility));
            })
            .ToArray();
        // The matcher reuses a stored payment's exact id (it looks ids up ignoring case), so a match whose id is
        // in this set is a payment BTCPay already holds.
        var storedIds = storedTransfers.Select(transfer => transfer.TransactionId).ToHashSet(StringComparer.OrdinalIgnoreCase);

        return USDtTransferMatcher.ToTransferMatchSnapshots(
                matchedChanges,
                matchedChanges.Select(change => change.To),
                storedTransfers)
            .Select(match => new USDtTransferMatch(
                TronUSDtAddressHelper.HexToBase58(match.To).ToLowerInvariant(),
                TronUSDtAddressHelper.HexToBase58(match.From),
                TronUSDtAddressHelper.HexToBase58(match.To),
                match.TotalAmount,
                match.TransactionId,
                (long)(match.BlockNumber ?? throw new InvalidOperationException("USDt transfer log has no block number.")),
                storedIds.Contains(match.TransactionId)))
            .ToArray();
    }

    protected override TronUSDtLikePaymentData CreatePaymentDetails(
        string from,
        string to,
        string transactionId,
        int confirmations,
        long blockHeight)
    {
        return new TronUSDtLikePaymentData
        {
            To = to,
            From = from,
            TransactionId = transactionId,
            ConfirmationCount = confirmations,
            BlockHeight = blockHeight
        };
    }
}
