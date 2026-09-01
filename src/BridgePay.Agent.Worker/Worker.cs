using System.Text.Json;
using BridgePay.Agent.Contracts;
using BridgePay.Agent.Api;
using BridgePay.Agent.Messaging;
using BridgePay.Agent.PosLink;
using BridgePay.Agent.Storage;
using BridgePay.Agent.Terminals;

namespace BridgePay.Agent.Worker;

public sealed class Worker : BackgroundService
{
    private static readonly JsonSerializerOptions SerializerOptions = new()
    {
        PropertyNameCaseInsensitive = true
    };

    private readonly ILogger<Worker> _logger;
    private readonly IPubSubConsumer _consumer;
    private readonly ITerminalRegistry _terminalRegistry;
    private readonly IPaxPosLinkClient _paxClient;
    private readonly IGiftCardCommandHandler _giftCardCommandHandler;
    private readonly IPaymentApiClient _paymentApiClient;
    private readonly IExecutionStore _executionStore;

    public Worker(
        ILogger<Worker> logger,
        IPubSubConsumer consumer,
        ITerminalRegistry terminalRegistry,
        IPaxPosLinkClient paxPosLinkClient,
        IGiftCardCommandHandler giftCardCommandHandler,
        IPaymentApiClient paymentApiClient,
        IExecutionStore executionStore)
    {
        _logger = logger;
        _consumer = consumer;
        _terminalRegistry = terminalRegistry;
        _paxClient = paxPosLinkClient;
        _giftCardCommandHandler = giftCardCommandHandler;
        _paymentApiClient = paymentApiClient;
        _executionStore = executionStore;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        _logger.LogInformation("BridgePay Agent started.");
        await _consumer.RunAsync(HandleMessageAsync, stoppingToken);
    }

    private async Task<bool> HandleMessageAsync(string payload, CancellationToken cancellationToken)
    {
        PublisherPubSubMessage? message;

        try
        {
            message = JsonSerializer.Deserialize<PublisherPubSubMessage>(payload, SerializerOptions);
            _logger.LogInformation(payload);
        }
        catch (JsonException ex)
        {
            _logger.LogError(ex, "Invalid Pub/Sub payload. Message will be acknowledged to avoid a retry loop.");
            return true;
        }

        if (message is null)
        {
            _logger.LogError("Pub/Sub payload deserialized to null. Message will be acknowledged.");
            return true;
        }

        using var scope = _logger.BeginScope(new Dictionary<string, object?>
        {
            ["Operation"] = message.Operation,
            ["PaymentId"] = message.PaymentId,
            ["StoreId"] = message.StoreId,
            ["TerminalId"] = message.TerminalId,
            ["IdempotencyKey"] = message.IdempotencyKey
        });

        if (string.Equals(message.Operation, "PAY", StringComparison.OrdinalIgnoreCase))
        {
            return await HandleSaleAsync(message, cancellationToken);
        }

        if (string.Equals(message.Operation, "GIFT", StringComparison.OrdinalIgnoreCase))
        {
            // Keep gift orchestration in a dedicated handler so the worker stays a message router.
            return await _giftCardCommandHandler.HandleAsync(message, cancellationToken);
        }

        if (string.Equals(message.Operation, "VOID", StringComparison.OrdinalIgnoreCase))
        {
            return await HandleVoidAsync(message, cancellationToken);
        }

        if (string.Equals(message.Operation, "RETURN", StringComparison.OrdinalIgnoreCase))
        {
            return await HandleReturnAsync(message, cancellationToken);
        }

        _logger.LogError(
            "Unsupported operation {Operation} for payment {PaymentId}.",
            message.Operation,
            message.PaymentId);
        await RecordFailureAsync(message, "unsupported_operation", true, cancellationToken);
        return true;
    }

    private async Task<bool> HandleSaleAsync(
        PublisherPubSubMessage message,
        CancellationToken cancellationToken)
    {
        if (!TryBuildSaleRequest(message, out var request, out var validationError))
        {
            _logger.LogError(
                "Invalid sale payload for payment {PaymentId}: {ValidationError}",
                message.PaymentId,
                validationError);
            await RecordFailureAsync(message, validationError, true, cancellationToken);
            return true;
        }

        _logger.LogInformation(
            "Processing {Operation} for payment {PaymentId} store {StoreId} terminal {TerminalId} amount {Amount}",
            message.Operation,
            request.PaymentId,
            message.StoreId,
            request.TerminalId,
            request.Amount);

        var terminal = _terminalRegistry.GetByTerminalId(request.TerminalId);
        if (terminal is null)
        {
            _logger.LogError(
                "Terminal {TerminalId} was not found in configuration.",
                request.TerminalId);
            await RecordFailureAsync(message, "terminal_not_found", true, cancellationToken);
            return true;
        }

        var result = await _paxClient.SaleAsync(request, terminal, cancellationToken);

        _logger.LogInformation(
            "Terminal response for payment {PaymentId}: success={Success}, code={ResponseCode}, message={ResponseMessage}",
            request.PaymentId,
            result.Success,
            result.ResponseCode,
            result.ResponseMessage);

        var serializedResult = JsonSerializer.Serialize(result);
        await _executionStore.SaveAsync(request.PaymentId, serializedResult, cancellationToken);
        if (result.Success)
        {
            _logger.LogInformation(
                "Terminal card data for payment {PaymentId}: cardType={CardType}, last4={Last4}",
                request.PaymentId,
                result.CardType ?? string.Empty,
                result.CardLast4 ?? string.Empty);

            await PostPaymentEventAsync(
                message.PaymentId,
                true,
                null,
                null,
                result.EcrReferenceNumber,
                result.HostReferenceNumber,
                result.TerminalReferenceNumber ?? result.ReferenceNumber,
                result.CardLast4,
                null,
                cancellationToken);
        }
        else
        {
            await TryPostFailurePaymentEventAsync(
                message.PaymentId,
                result.ResponseCode,
                result.ResponseMessage,
                cancellationToken);
        }

        return true;
    }

    private async Task<bool> HandleVoidAsync(
        PublisherPubSubMessage message,
        CancellationToken cancellationToken)
    {
        if (!TryBuildVoidRequest(message, out var request, out var validationError))
        {
            _logger.LogError(
                "Invalid void payload for payment {PaymentId}: {ValidationError}",
                message.PaymentId,
                validationError);
            await RecordFailureAsync(message, validationError, false, cancellationToken);
            return true;
        }

        _logger.LogInformation(
            "Processing {Operation} for payment {PaymentId} store {StoreId} terminal {TerminalId}",
            message.Operation,
            request.PaymentId,
            message.StoreId,
            request.TerminalId);
        _logger.LogInformation(
            "Void reference values for payment {PaymentId}: ecrReferenceNumber={EcrReferenceNumber}, originalReferenceNumber={OriginalReferenceNumber}, originalEcrReferenceNumber={OriginalEcrReferenceNumber}, hostReferenceNumber={HostReferenceNumber}",
            request.PaymentId,
            request.EcrReferenceNumber ?? string.Empty,
            request.OriginalReferenceNumber ?? string.Empty,
            request.OriginalEcrReferenceNumber ?? string.Empty,
            request.HostReferenceNumber ?? string.Empty);

        var terminal = _terminalRegistry.GetByTerminalId(request.TerminalId);
        if (terminal is null)
        {
            _logger.LogError(
                "Terminal {TerminalId} was not found in configuration.",
                request.TerminalId);
            await RecordFailureAsync(message, "terminal_not_found", false, cancellationToken);
            return true;
        }

        var result = await _paxClient.VoidAsync(request, terminal, cancellationToken);

        _logger.LogInformation(
            "Void response for payment {PaymentId}: success={Success}, code={ResponseCode}, message={ResponseMessage}, referenceNumber={ReferenceNumber}, terminalReferenceNumber={TerminalReferenceNumber}, ecrReferenceNumber={EcrReferenceNumber}, hostReferenceNumber={HostReferenceNumber}",
            request.PaymentId,
            result.Success,
            result.ResponseCode,
            result.ResponseMessage,
            result.ReferenceNumber ?? string.Empty,
            result.TerminalReferenceNumber ?? string.Empty,
            result.EcrReferenceNumber ?? string.Empty,
            result.HostReferenceNumber ?? string.Empty);

        await _executionStore.SaveAsync(
            request.PaymentId,
            JsonSerializer.Serialize(result),
            cancellationToken);

        return true;
    }

    private async Task<bool> HandleReturnAsync(
        PublisherPubSubMessage message,
        CancellationToken cancellationToken)
    {
        if (!TryBuildReturnRequest(message, out var request, out var validationError))
        {
            _logger.LogError(
                "Invalid return payload for payment {PaymentId}: {ValidationError}",
                message.PaymentId,
                validationError);
            await RecordFailureAsync(message, validationError, false, cancellationToken);
            return true;
        }

        _logger.LogInformation(
            "Processing {Operation} for payment {PaymentId} store {StoreId} terminal {TerminalId}",
            message.Operation,
            request.PaymentId,
            message.StoreId,
            request.TerminalId);

        var terminal = _terminalRegistry.GetByTerminalId(request.TerminalId);
        if (terminal is null)
        {
            _logger.LogError(
                "Terminal {TerminalId} was not found in configuration.",
                request.TerminalId);
            await RecordFailureAsync(message, "terminal_not_found", false, cancellationToken);
            return true;
        }

        var result = await _paxClient.ReturnAsync(request, terminal, cancellationToken);

        _logger.LogInformation(
            "Return response for payment {PaymentId}: success={Success}, code={ResponseCode}, message={ResponseMessage}",
            request.PaymentId,
            result.Success,
            result.ResponseCode,
            result.ResponseMessage);

        await _executionStore.SaveAsync(
            request.PaymentId,
            JsonSerializer.Serialize(result),
            cancellationToken);

        return true;
    }

    private async Task RecordFailureAsync(
        PublisherPubSubMessage message,
        string status,
        bool postPaymentFailedEvent,
        CancellationToken cancellationToken)
    {
        var failureResult = new TerminalTransactionResult
        {
            Success = false,
            ResponseCode = status,
            ResponseMessage = status,
            ApprovalCode = string.Empty,
            ReferenceNumber = string.Empty,
            TerminalReferenceNumber = string.Empty,
            EcrReferenceNumber = string.Empty,
            HostReferenceNumber = string.Empty,
            CardType = string.Empty,
            MaskedPan = string.Empty,
            CardLast4 = string.Empty
        };

        await _executionStore.SaveAsync(
            message.PaymentId,
            JsonSerializer.Serialize(failureResult),
            cancellationToken);

        if (postPaymentFailedEvent)
        {
            await TryPostFailurePaymentEventAsync(
                message.PaymentId,
                status,
                status,
                cancellationToken);
        }
    }

    private async Task TryPostFailurePaymentEventAsync(
        string paymentId,
        string errorCode,
        string errorMessage,
        CancellationToken cancellationToken)
    {
        try
        {
            // A callback failure should not turn an already-handled invalid message into a retry loop.
            await PostPaymentEventAsync(paymentId, false, errorCode, errorMessage, null, null, null, null, null, cancellationToken);
        }
        catch (Exception ex)
        {
            _logger.LogError(
                ex,
                "Failed to post failed payment event for payment {PaymentId} with code {ErrorCode}. Acking original Pub/Sub message to avoid retry loop.",
                paymentId,
                errorCode);
        }
    }

    private Task PostPaymentEventAsync(
        string paymentId,
        bool succeeded,
        string? errorCode,
        string? errorMessage,
        string? ecrReferenceNumber,
        string? hostReferenceNumber,
        string? terminalReferenceNumber,
        string? last4,
        long? giftBalance,
        CancellationToken cancellationToken)
    {
        return _paymentApiClient.PostPaymentEventAsync(
            paymentId,
            succeeded ? "APPROVED" : "FAILED",
            succeeded ? "PAYMENT_COMPLETED" : "PAYMENT_FAILED",
            DateTimeOffset.UtcNow,
            errorCode,
            errorMessage,
            ecrReferenceNumber,
            hostReferenceNumber,
            terminalReferenceNumber,
            last4,
            giftBalance,
            cancellationToken);
    }

    private static bool TryBuildSaleRequest(
        PublisherPubSubMessage message,
        out TerminalSaleRequest request,
        out string validationError)
    {
        request = default!;
        validationError = string.Empty;

        if (string.IsNullOrWhiteSpace(message.PaymentId))
        {
            validationError = "payment_id_missing";
            return false;
        }

        if (string.IsNullOrWhiteSpace(message.StoreId))
        {
            validationError = "store_id_missing";
            return false;
        }

        if (string.IsNullOrWhiteSpace(message.TerminalId))
        {
            validationError = "terminal_id_missing";
            return false;
        }

        if (!TryGetInt64(message.ExtraFields, out var amount, "amount", "amount_cents"))
        {
            validationError = "amount_missing";
            return false;
        }

        request = new TerminalSaleRequest
        {
            PaymentId = message.PaymentId,
            TerminalId = message.TerminalId,
            Amount = amount,
            InvoiceNumber = TryGetString(message.ExtraFields, "invoice_id", "invoice_number", "invoiceNumber"),
            EcrReferenceNumber = TryGetString(message.ExtraFields, "ecr_reference_number", "ecrReferenceNumber"),
            ClerkId = TryGetString(message.ExtraFields, "clerk_id", "clerkId")
        };

        return true;
    }

    private static bool TryBuildVoidRequest(
        PublisherPubSubMessage message,
        out TerminalVoidRequest request,
        out string validationError)
    {
        request = default!;
        validationError = string.Empty;

        if (string.IsNullOrWhiteSpace(message.PaymentId))
        {
            validationError = "payment_id_missing";
            return false;
        }

        if (string.IsNullOrWhiteSpace(message.StoreId))
        {
            validationError = "store_id_missing";
            return false;
        }

        if (string.IsNullOrWhiteSpace(message.TerminalId))
        {
            validationError = "terminal_id_missing";
            return false;
        }

        request = new TerminalVoidRequest
        {
            PaymentId = message.PaymentId,
            TerminalId = message.TerminalId,
            EcrReferenceNumber = TryGetString(message.ExtraFields, "ecr_reference_number", "ecrReferenceNumber"),
            OriginalReferenceNumber = TryGetString(
                message.ExtraFields,
                "original_reference_number",
                "originalReferenceNumber",
                "terminal_reference_number",
                "terminalReferenceNumber",
                "reference_number",
                "referenceNumber"),
            OriginalEcrReferenceNumber = TryGetString(
                message.ExtraFields,
                "original_ecr_reference_number",
                "originalEcrReferenceNumber"),
            HostReferenceNumber = TryGetString(
                message.ExtraFields,
                "host_reference_number",
                "hostReferenceNumber",
                "transaction_uid",
                "transactionUid")
        };

        return true;
    }

    private static bool TryBuildReturnRequest(
        PublisherPubSubMessage message,
        out TerminalReturnRequest request,
        out string validationError)
    {
        request = default!;
        validationError = string.Empty;

        if (string.IsNullOrWhiteSpace(message.PaymentId))
        {
            validationError = "payment_id_missing";
            return false;
        }

        if (string.IsNullOrWhiteSpace(message.StoreId))
        {
            validationError = "store_id_missing";
            return false;
        }

        if (string.IsNullOrWhiteSpace(message.TerminalId))
        {
            validationError = "terminal_id_missing";
            return false;
        }

        var ecrReferenceNumber = TryGetString(
            message.ExtraFields,
            "ecr_reference_number",
            "ecrReferenceNumber");
        if (!string.IsNullOrWhiteSpace(ecrReferenceNumber) && ecrReferenceNumber.Trim().Length > 32)
        {
            validationError = "ecr_reference_number_invalid_length";
            return false;
        }

        var originalReferenceNumber = TryGetString(
            message.ExtraFields,
            "original_reference_number",
            "originalReferenceNumber",
            "terminal_reference_number",
            "terminalReferenceNumber",
            "reference_number",
            "referenceNumber");
        var originalEcrReferenceNumber = TryGetString(
            message.ExtraFields,
            "original_ecr_reference_number",
            "originalEcrReferenceNumber");
        var hostReferenceNumber = TryGetString(
            message.ExtraFields,
            "host_reference_number",
            "hostReferenceNumber",
            "transaction_uid",
            "transactionUid");

        if (string.IsNullOrWhiteSpace(originalReferenceNumber) &&
            string.IsNullOrWhiteSpace(originalEcrReferenceNumber) &&
            string.IsNullOrWhiteSpace(hostReferenceNumber))
        {
            validationError = "original_reference_missing";
            return false;
        }

        request = new TerminalReturnRequest
        {
            PaymentId = message.PaymentId,
            TerminalId = message.TerminalId,
            EcrReferenceNumber = ecrReferenceNumber,
            OriginalReferenceNumber = originalReferenceNumber,
            OriginalEcrReferenceNumber = originalEcrReferenceNumber,
            HostReferenceNumber = hostReferenceNumber
        };

        return true;
    }

    private static string? TryGetString(
        IDictionary<string, JsonElement> extraFields,
        params string[] keys)
    {
        foreach (var key in keys)
        {
            if (!extraFields.TryGetValue(key, out var value))
            {
                continue;
            }

            if (value.ValueKind == JsonValueKind.String)
            {
                var result = value.GetString();
                if (!string.IsNullOrWhiteSpace(result))
                {
                    return result;
                }
            }

            if (value.ValueKind != JsonValueKind.Null && value.ValueKind != JsonValueKind.Undefined)
            {
                var raw = value.ToString();
                if (!string.IsNullOrWhiteSpace(raw))
                {
                    return raw;
                }
            }
        }

        return null;
    }

    private static bool TryGetInt64(
        IDictionary<string, JsonElement> extraFields,
        out long value,
        params string[] keys)
    {
        foreach (var key in keys)
        {
            if (!extraFields.TryGetValue(key, out var element))
            {
                continue;
            }

            if (element.ValueKind == JsonValueKind.Number && element.TryGetInt64(out value))
            {
                return true;
            }

            if (element.ValueKind == JsonValueKind.String &&
                long.TryParse(element.GetString(), out value))
            {
                return true;
            }
        }

        value = 0;
        return false;
    }
}
