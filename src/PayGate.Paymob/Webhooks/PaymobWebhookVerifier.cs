namespace PayGate.Paymob.Webhooks;

using System.Text;
using System.Text.Json;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using PayGate.Providers;
using PayGate.Webhooks;

/// <summary>
/// Verifies Paymob's transaction callbacks and turns them into <see cref="PaymentEvent"/>s (docs/providers/paymob.md,
/// Callbacks). Takes the processed callback (POST, JSON) and, when an app routes it here, the response callback (GET).
/// </summary>
/// <remarks>
/// Paymob signs the payment's flags, so a payment's own callback can be trusted as it is. A refund or void arrives as a
/// <i>child</i> transaction whose kind (<c>is_refund</c>, <c>is_void</c>) is <b>not signed</b>, which is why <c>AddPaymob</c>
/// turns <see cref="WebhookOptions.ConfirmWithProvider"/> on: the status an app acts on then comes from Paymob itself, along
/// with the refunded total.
/// </remarks>
internal sealed partial class PaymobWebhookVerifier(
    IPaymentCredentialsProvider<PaymobAccountOptions> credentials,
    ILogger<PaymobWebhookVerifier>? logger = null) : IWebhookVerifier
{
    private readonly ILogger _logger = logger ?? NullLogger<PaymobWebhookVerifier>.Instance;

    public PaymentProviderId Provider => PaymentProviderId.Paymob;

    public async ValueTask<WebhookParseResult> VerifyAndParseAsync(WebhookRequest request, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);

        if (string.Equals(request.Method, "GET", StringComparison.OrdinalIgnoreCase))
        {
            return await VerifyResponseCallbackAsync(request, cancellationToken).ConfigureAwait(false);
        }

        JsonDocument document;
        try
        {
            document = JsonDocument.Parse(request.Body);
        }
        catch (JsonException)
        {
            return WebhookParseResult.Malformed("The body is not JSON.");
        }

        using (document)
        {
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object
                || !root.TryGetProperty("obj", out var obj)
                || obj.ValueKind != JsonValueKind.Object)
            {
                return WebhookParseResult.Malformed("The body has no obj object.");
            }

            string type = root.TryGetProperty("type", out var typeValue) && typeValue.ValueKind == JsonValueKind.String
                ? typeValue.GetString()!.ToUpperInvariant()
                : string.Empty;
            if (type != "TRANSACTION")
            {
                // TOKEN (a saved card) and DELIVERY_STATUS are signed over other fields and change no payment PayGate reports.
                return WebhookParseResult.Ignored($"Paymob callback type '{type}' changes nothing PayGate reports.");
            }

            string? hmac = request.GetQuery(PaymobHmac.Parameter);
            if (string.IsNullOrWhiteSpace(hmac))
            {
                return WebhookParseResult.InvalidSignature("The hmac query parameter is missing.");
            }

            if (!PaymobHmac.TryBuild(obj, out string signed, out string? problem))
            {
                return WebhookParseResult.InvalidSignature(problem!);
            }

            var options = await credentials.GetCredentialsAsync(request.Account, cancellationToken).ConfigureAwait(false);
            if (!PaymobHmac.Matches(options.HmacSecret, signed, hmac))
            {
                return WebhookParseResult.InvalidSignature("The signature does not match.");
            }

            return PaymobCallback.FromJson(obj) is { } callback
                ? Parse(request, callback, options.Region)
                : WebhookParseResult.Malformed("The callback has no transaction id, order id or amount.");
        }
    }

    /// <summary>
    /// What a transaction reports. A payment's own transaction maps through its flags; a child transaction (refund, void,
    /// capture) through what it does. <see langword="null"/> means nothing changed that an app acts on.
    /// </summary>
    internal static (PaymentEventType Type, PaymentStatus Status)? Classify(PaymobCallback callback)
    {
        ArgumentNullException.ThrowIfNull(callback);
        var flags = callback.Flags;
        if (callback.HasParentTransaction)
        {
            return (callback.IsRefund, callback.IsVoid || flags.IsVoided, callback.IsCapture, flags.Success) switch
            {
                // The child carries only this refund, so the status is the least it can be. ConfirmWithProvider replaces it.
                (true, _, _, true) => (PaymentEventType.RefundSucceeded, PaymentStatus.PartiallyRefunded),
                (true, _, _, false) when !flags.Pending => (PaymentEventType.RefundFailed, PaymentStatus.Unknown),
                (false, true, _, true) => (PaymentEventType.PaymentCanceled, PaymentStatus.Canceled),
                (false, false, true, true) => (PaymentEventType.PaymentSucceeded, PaymentStatus.Succeeded),
                _ => null,
            };
        }

        return PaymobMapping.Status(flags) switch
        {
            PaymentStatus.Succeeded => (PaymentEventType.PaymentSucceeded, PaymentStatus.Succeeded),
            PaymentStatus.Authorized => (PaymentEventType.PaymentAuthorized, PaymentStatus.Authorized),
            PaymentStatus.Pending => (PaymentEventType.PaymentPending, PaymentStatus.Pending),
            PaymentStatus.Failed => (PaymentEventType.PaymentFailed, PaymentStatus.Failed),
            PaymentStatus.Canceled => (PaymentEventType.PaymentCanceled, PaymentStatus.Canceled),
            PaymentStatus.Refunded => (PaymentEventType.RefundSucceeded, PaymentStatus.Refunded),
            PaymentStatus.PartiallyRefunded => (PaymentEventType.RefundSucceeded, PaymentStatus.PartiallyRefunded),
            _ => null,
        };
    }

    /// <summary>A stable id: Paymob sends the same transaction again when it retries, and a changed transaction is a new event.</summary>
    internal static string EventId(string transactionId, PaymentEventType type, PaymentStatus status)
    {
        string identity = string.Join('|', transactionId, type, status);
        return $"paymob_evt_{Signatures.BodyHash(Encoding.UTF8.GetBytes(identity))}";
    }

    private async ValueTask<WebhookParseResult> VerifyResponseCallbackAsync(WebhookRequest request, CancellationToken cancellationToken)
    {
        string? hmac = request.GetQuery(PaymobHmac.Parameter);
        if (string.IsNullOrWhiteSpace(hmac))
        {
            return WebhookParseResult.InvalidSignature("The hmac query parameter is missing.");
        }

        if (!PaymobHmac.TryBuild(request.GetQuery, out string signed, out string? problem))
        {
            return WebhookParseResult.InvalidSignature(problem!);
        }

        var options = await credentials.GetCredentialsAsync(request.Account, cancellationToken).ConfigureAwait(false);
        if (!PaymobHmac.Matches(options.HmacSecret, signed, hmac))
        {
            return WebhookParseResult.InvalidSignature("The signature does not match.");
        }

        return PaymobCallback.FromQuery(request.GetQuery) is { } callback
            ? Parse(request, callback, options.Region)
            : WebhookParseResult.Malformed("The callback has no transaction id, order id or amount.");
    }

    private WebhookParseResult Parse(WebhookRequest request, PaymobCallback callback, PaymobRegion region)
    {
        string raw = PaymobMapping.RawStatus(callback.Flags);
        if (Classify(callback) is not { } kind)
        {
            if (!callback.HasParentTransaction)
            {
                LogUnknownStatus(request.Account.ToString(), callback.TransactionId, raw);
            }

            return WebhookParseResult.Ignored($"Paymob transaction {callback.TransactionId} ({raw}) changes nothing PayGate reports.");
        }

        if (!Currency.TryFromCode(callback.Currency, out var currency) || callback.AmountCents < 0)
        {
            return WebhookParseResult.Malformed("The callback has no usable amount and currency.");
        }

        var money = Money.FromMinorUnits(callback.AmountCents, currency);
        bool isRefund = kind.Type is PaymentEventType.RefundSucceeded or PaymentEventType.RefundFailed;
        var occurredAt = PaymobMapping.Time(callback.CreatedAt, region);

        // A refund reported on the payment's own transaction carries the refunded total, not one refund.
        bool parentReportsRefund = isRefund && !callback.HasParentTransaction;
        return WebhookParseResult.Verified([new PaymentEvent
        {
            EventId = EventId(callback.TransactionId, kind.Type, kind.Status),
            Account = request.Account,
            Type = kind.Type,
            MerchantReference = callback.MerchantOrderId,
            ProviderPaymentId = callback.OrderId,
            ProviderTransactionId = callback.TransactionId,
            Status = kind.Status,
            RawStatus = callback.HasParentTransaction ? $"{Child(callback)}/{raw}" : raw,
            Amount = isRefund ? null : money,
            RefundAmount = isRefund && !parentReportsRefund ? money : null,
            RefundedTotal = parentReportsRefund && callback.Flags.RefundedAmountCents > 0
                ? Money.FromMinorUnits(callback.Flags.RefundedAmountCents, currency)
                : null,
            OccurredAt = occurredAt ?? request.ReceivedAt,
            OccurredAtIsReceiptTime = occurredAt is null,
            Metadata = callback.Extras,

            // The body carries the customer's billing data, so it is never passed on.
            RawPayload = null,
        }]);
    }

    private static string Child(PaymobCallback callback) => callback switch
    {
        { IsRefund: true } => "refund",
        { IsVoid: true } => "void",
        { IsCapture: true } => "capture",
        _ => "child",
    };

    [LoggerMessage(EventId = 3200, Level = LogLevel.Warning,
        Message = "Paymob account {Account} sent transaction {TransactionId} with flags PayGate has no mapping for: {RawStatus}. It is acknowledged and ignored.")]
    private partial void LogUnknownStatus(string account, string transactionId, string rawStatus);
}
