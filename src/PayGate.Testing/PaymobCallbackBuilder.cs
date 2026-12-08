namespace PayGate.Testing;

using System.Buffers;
using System.Collections.Immutable;
using System.Globalization;
using System.Text;
using System.Text.Json;
using PayGate.Providers;
using PayGate.Webhooks;

/// <summary>
/// Builds Paymob transaction callbacks, shaped like the ones Paymob documents and signed with the account's HMAC secret, so
/// an app can test its <see cref="IPaymentEventHandler"/>, its webhook endpoint or its return page without Paymob.
/// </summary>
/// <remarks>
/// <para>
/// <c>AddPaymob</c> confirms each callback with Paymob before the handler runs. In a test with no Paymob to ask, either turn
/// that off for the account (<c>ConfigureWebhooks(account, o =&gt; o.ConfirmWithProvider = false)</c>) or point
/// <c>BaseUrlOverride</c> at a stub that answers the inquiry.
/// </para>
/// <para>
/// A <c>null</c> signed value (a wallet's card number, for one) is signed as the empty string. That is PayGate's provisional
/// reading of Paymob's scheme, until a sandbox recording confirms it.
/// </para>
/// </remarks>
public sealed class PaymobCallbackBuilder
{
    private const long _owner = 302852;

    private readonly string _hmacSecret;
    private readonly TimeProvider _timeProvider;

    private static readonly Lazy<TimeZoneInfo> _cairo = new(static () =>
    {
        try
        {
            return TimeZoneInfo.FindSystemTimeZoneById("Africa/Cairo");
        }
        catch (Exception exception) when (exception is TimeZoneNotFoundException or InvalidTimeZoneException)
        {
            return TimeZoneInfo.CreateCustomTimeZone("Africa/Cairo", TimeSpan.FromHours(2), "Africa/Cairo", "Africa/Cairo");
        }
    });

    /// <summary>Creates a builder for one Paymob account.</summary>
    /// <param name="hmacSecret">The account's HMAC secret, as the app under test is configured with.</param>
    /// <param name="accountName">The account name, for a second Paymob merchant.</param>
    /// <param name="timeProvider">The clock for <see cref="WebhookRequest.ReceivedAt"/> and the transaction time. Defaults to the system clock.</param>
    public PaymobCallbackBuilder(string hmacSecret, string accountName = PaymentAccount.DefaultName, TimeProvider? timeProvider = null)
    {
        ArgumentException.ThrowIfNullOrEmpty(hmacSecret);
        _hmacSecret = hmacSecret;
        _timeProvider = timeProvider ?? TimeProvider.System;
        Account = new PaymentAccount(PaymentProviderId.Paymob, accountName);
    }

    /// <summary>The account the callbacks are for.</summary>
    public PaymentAccount Account { get; }

    /// <summary>The customer paid (<c>success</c>).</summary>
    /// <param name="orderId">The Paymob order: the payment's provider payment id.</param>
    /// <param name="merchantReference">The payment's merchant reference.</param>
    /// <param name="amount">The amount paid.</param>
    /// <returns>The signed processed callback.</returns>
    public WebhookRequest Paid(long orderId, string merchantReference, Money amount) =>
        Build(new PaymobTransactionCallback { OrderId = orderId, MerchantReference = merchantReference, Amount = amount });

    /// <summary>The customer's card was declined (no flag set).</summary>
    /// <param name="orderId">The Paymob order.</param>
    /// <param name="merchantReference">The payment's merchant reference.</param>
    /// <param name="amount">The amount tried.</param>
    /// <returns>The signed processed callback.</returns>
    public WebhookRequest Declined(long orderId, string merchantReference, Money amount) =>
        Build(new PaymobTransactionCallback { OrderId = orderId, MerchantReference = merchantReference, Amount = amount, Success = false });

    /// <summary>The payment waits on the customer, as a kiosk payment does until it is paid (<c>pending</c>).</summary>
    /// <param name="orderId">The Paymob order.</param>
    /// <param name="merchantReference">The payment's merchant reference.</param>
    /// <param name="amount">The amount owed.</param>
    /// <returns>The signed processed callback.</returns>
    public WebhookRequest Pending(long orderId, string merchantReference, Money amount) =>
        Build(new PaymobTransactionCallback
        {
            OrderId = orderId,
            MerchantReference = merchantReference,
            Amount = amount,
            Success = false,
            IsPending = true,
            SourceType = "aman",
            SourceSubType = "AMAN",
            Pan = null,
        });

    /// <summary>
    /// A refund succeeded: a child transaction of the payment with <c>is_refund</c>. Its amount is this refund's, with no running
    /// total. Give each refund on one payment its own <see cref="PaymobTransactionCallback.TransactionId"/> through
    /// <see cref="Build"/> when two refunds have the same amount.
    /// </summary>
    /// <param name="orderId">The Paymob order.</param>
    /// <param name="merchantReference">The payment's merchant reference.</param>
    /// <param name="refundAmount">The amount of this refund.</param>
    /// <returns>The signed processed callback.</returns>
    public WebhookRequest Refunded(long orderId, string merchantReference, Money refundAmount) =>
        Build(new PaymobTransactionCallback
        {
            OrderId = orderId,
            MerchantReference = merchantReference,
            Amount = refundAmount,
            IsRefund = true,
            ParentTransactionId = Derived("payment", merchantReference),
        });

    /// <summary>A paid or authorized payment was voided: a child transaction with <c>is_void</c>.</summary>
    /// <param name="orderId">The Paymob order.</param>
    /// <param name="merchantReference">The payment's merchant reference.</param>
    /// <param name="amount">The payment's amount.</param>
    /// <returns>The signed processed callback.</returns>
    public WebhookRequest Voided(long orderId, string merchantReference, Money amount) =>
        Build(new PaymobTransactionCallback
        {
            OrderId = orderId,
            MerchantReference = merchantReference,
            Amount = amount,
            IsVoid = true,
            ParentTransactionId = Derived("payment", merchantReference),
        });

    /// <summary>
    /// Builds any processed callback (<c>POST</c>, JSON, <c>hmac</c> in the query). A transaction id left unset is derived from
    /// the reference and the flags, so building the same callback twice gives the same event id, like Paymob's retry.
    /// </summary>
    /// <param name="callback">What the callback reports.</param>
    /// <returns>The signed callback.</returns>
    public WebhookRequest Build(PaymobTransactionCallback callback)
    {
        var values = Values(callback, out long transactionId);
        var now = _timeProvider.GetUtcNow();

        var buffer = new ArrayBufferWriter<byte>();
        using (var json = new Utf8JsonWriter(buffer))
        {
            json.WriteStartObject();
            json.WriteString("type", "TRANSACTION");
            json.WriteStartObject("obj");
            json.WriteNumber("id", transactionId);
            json.WriteBoolean("pending", callback.IsPending);
            json.WriteNumber("amount_cents", callback.Amount.ToMinorUnits());
            json.WriteBoolean("success", callback.Success);
            json.WriteBoolean("is_auth", callback.IsAuth);
            json.WriteBoolean("is_capture", callback.IsCapture);
            json.WriteBoolean("is_standalone_payment", true);
            json.WriteBoolean("is_voided", callback.IsVoided);
            json.WriteBoolean("is_refunded", callback.IsRefunded);
            json.WriteBoolean("is_3d_secure", callback.Is3DSecure);
            json.WriteNumber("integration_id", callback.IntegrationId);
            json.WriteBoolean("has_parent_transaction", callback.ParentTransactionId is not null);
            if (callback.ParentTransactionId is { } parent)
            {
                json.WriteNumber("parent_transaction", parent);
            }
            else
            {
                json.WriteNull("parent_transaction");
            }

            json.WriteBoolean("is_refund", callback.IsRefund);
            json.WriteBoolean("is_void", callback.IsVoid);
            json.WriteNumber("refunded_amount_cents", callback.RefundedAmount?.ToMinorUnits() ?? 0);
            json.WriteNumber("captured_amount", 0);
            json.WriteStartObject("order");
            json.WriteNumber("id", callback.OrderId);
            json.WriteString("merchant_order_id", callback.MerchantReference);
            json.WriteNumber("amount_cents", callback.Amount.ToMinorUnits());
            json.WriteString("currency", callback.Amount.Currency.Code);
            json.WriteEndObject();
            json.WriteString("created_at", values["created_at"]);
            json.WriteString("currency", callback.Amount.Currency.Code);
            json.WriteStartObject("source_data");
            WriteNullable(json, "pan", callback.Pan);
            WriteNullable(json, "type", callback.SourceType);
            WriteNullable(json, "sub_type", callback.SourceSubType);
            json.WriteEndObject();
            json.WriteBoolean("error_occured", callback.ErrorOccured);
            json.WriteNumber("owner", _owner);
            json.WriteStartObject("data");
            json.WriteString("message", callback.Success ? "Approved" : "Do not honour");
            json.WriteString("txn_response_code", callback.Success ? "APPROVED" : "DECLINED");
            json.WriteEndObject();
            json.WriteStartObject("payment_key_claims");
            json.WriteStartObject("extra");
            foreach (var (key, value) in callback.Metadata)
            {
                json.WriteString(key, value);
            }

            json.WriteEndObject();
            json.WriteEndObject();
            json.WriteEndObject();
            json.WriteEndObject();
        }

        return new WebhookRequest
        {
            Account = Account,
            Method = "POST",
            Headers = new Dictionary<string, IReadOnlyList<string>>(StringComparer.OrdinalIgnoreCase)
            {
                ["Content-Type"] = ["application/json"],
            },
            Query = new Dictionary<string, IReadOnlyList<string>>(StringComparer.OrdinalIgnoreCase) { ["hmac"] = [Sign(values)] },
            Body = buffer.WrittenMemory.ToArray(),
            ReceivedAt = now,
        };
    }

    /// <summary>
    /// Builds the response callback: the query Paymob sends the customer's browser back with, to the intention's redirection
    /// URL. Pass it to <c>IPayGateReturnCallbacks.ParseAsync</c>.
    /// </summary>
    /// <param name="callback">What the redirect reports.</param>
    /// <returns>The signed query.</returns>
    public ReturnCallbackRequest Return(PaymobTransactionCallback callback) => new()
    {
        Account = Account,
        Query = ResponseQuery(callback),
    };

    /// <summary>Builds the response callback as a <c>GET</c> webhook, for an app that routes it to its webhook endpoint.</summary>
    /// <param name="callback">What the redirect reports.</param>
    /// <returns>The signed request.</returns>
    public WebhookRequest ResponseCallback(PaymobTransactionCallback callback) => new()
    {
        Account = Account,
        Method = "GET",
        Query = ResponseQuery(callback),
        ReceivedAt = _timeProvider.GetUtcNow(),
    };

    /// <summary>Returns a copy of a processed callback with its signed amount changed and the signature kept, as a forger would send it.</summary>
    /// <param name="webhook">A callback from this builder.</param>
    /// <returns>The tampered callback.</returns>
    public static WebhookRequest Tampered(WebhookRequest webhook)
    {
        ArgumentNullException.ThrowIfNull(webhook);
        string body = Encoding.UTF8.GetString(webhook.Body.Span);
        const string marker = "\"amount_cents\":";
        int start = body.IndexOf(marker, StringComparison.Ordinal);
        if (start < 0)
        {
            throw new ArgumentException("The callback has no amount to change.", nameof(webhook));
        }

        start += marker.Length;
        int end = start;
        while (end < body.Length && char.IsAsciiDigit(body[end]))
        {
            end++;
        }

        long amount = long.Parse(body.AsSpan(start, end - start), NumberStyles.None, CultureInfo.InvariantCulture);
        string tampered = string.Concat(body.AsSpan(0, start), (amount + 100).ToString(CultureInfo.InvariantCulture), body.AsSpan(end));
        return webhook with { Body = Encoding.UTF8.GetBytes(tampered) };
    }

    private static void WriteNullable(Utf8JsonWriter json, string name, string? value)
    {
        if (value is null)
        {
            json.WriteNull(name);
        }
        else
        {
            json.WriteString(name, value);
        }
    }

    private static string Bool(bool value) => value ? "true" : "false";

    /// <summary>A stable positive id from a few strings.</summary>
    private static long Derived(string kind, string value)
    {
        string hash = Signatures.BodyHash(Encoding.UTF8.GetBytes($"{kind}|{value}"));
        return (long.Parse(hash.AsSpan(0, 12), NumberStyles.HexNumber, CultureInfo.InvariantCulture) % 900_000_000L) + 100_000_000L;
    }

    private Dictionary<string, IReadOnlyList<string>> ResponseQuery(PaymobTransactionCallback callback)
    {
        var values = Values(callback, out _);
        var query = new Dictionary<string, IReadOnlyList<string>>(StringComparer.OrdinalIgnoreCase);
        foreach (var (key, value) in values)
        {
            // The GET form names the order id "order".
            query[key == "order.id" ? "order" : key] = [value];
        }

        query["merchant_order_id"] = [callback.MerchantReference];
        query["is_refund"] = [Bool(callback.IsRefund)];
        query["is_void"] = [Bool(callback.IsVoid)];
        query["hmac"] = [Sign(values)];
        return query;
    }

    /// <summary>The 20 signed values, keyed by their processed-callback names.</summary>
    private Dictionary<string, string> Values(PaymobTransactionCallback callback, out long transactionId)
    {
        ArgumentNullException.ThrowIfNull(callback);
        ArgumentException.ThrowIfNullOrEmpty(callback.MerchantReference);

        string flags = string.Join('|', callback.Success, callback.IsPending, callback.IsVoided, callback.IsRefunded, callback.IsRefund, callback.IsVoid);
        transactionId = callback.TransactionId
            ?? (callback.ParentTransactionId is null && callback.Success && !callback.IsRefunded && !callback.IsVoided
                ? Derived("payment", callback.MerchantReference)
                : Derived("tx", $"{callback.MerchantReference}|{flags}|{callback.Amount.ToMinorUnits()}"));
        // Paymob writes Cairo local time with no offset, as an Egyptian account sees it.
        var at = TimeZoneInfo.ConvertTime(callback.OccurredAt ?? _timeProvider.GetUtcNow(), _cairo.Value).DateTime;

        return new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["amount_cents"] = callback.Amount.ToMinorUnits().ToString(CultureInfo.InvariantCulture),
            ["created_at"] = at.ToString("yyyy-MM-dd'T'HH:mm:ss.ffffff", CultureInfo.InvariantCulture),
            ["currency"] = callback.Amount.Currency.Code,
            ["error_occured"] = Bool(callback.ErrorOccured),
            ["has_parent_transaction"] = Bool(callback.ParentTransactionId is not null),
            ["id"] = transactionId.ToString(CultureInfo.InvariantCulture),
            ["integration_id"] = callback.IntegrationId.ToString(CultureInfo.InvariantCulture),
            ["is_3d_secure"] = Bool(callback.Is3DSecure),
            ["is_auth"] = Bool(callback.IsAuth),
            ["is_capture"] = Bool(callback.IsCapture),
            ["is_refunded"] = Bool(callback.IsRefunded),
            ["is_standalone_payment"] = "true",
            ["is_voided"] = Bool(callback.IsVoided),
            ["order.id"] = callback.OrderId.ToString(CultureInfo.InvariantCulture),
            ["owner"] = _owner.ToString(CultureInfo.InvariantCulture),
            ["pending"] = Bool(callback.IsPending),
            ["source_data.pan"] = callback.Pan ?? string.Empty,
            ["source_data.sub_type"] = callback.SourceSubType ?? string.Empty,
            ["source_data.type"] = callback.SourceType ?? string.Empty,
            ["success"] = Bool(callback.Success),
        };
    }

    /// <summary>Paymob's scheme: the values in this order, concatenated, HMAC-SHA512 hex with the HMAC secret.</summary>
    private string Sign(Dictionary<string, string> values)
    {
        string signed = string.Concat(values.Values);
        return Convert.ToHexStringLower(Signatures.HmacSha512(_hmacSecret, signed));
    }
}

/// <summary>What a Paymob transaction callback built by <see cref="PaymobCallbackBuilder"/> reports.</summary>
public sealed record PaymobTransactionCallback
{
    /// <summary>The Paymob order: the payment's provider payment id.</summary>
    public required long OrderId { get; init; }

    /// <summary>The payment's merchant reference, sent back as the order's <c>merchant_order_id</c>.</summary>
    public required string MerchantReference { get; init; }

    /// <summary>The transaction's amount: the payment's, or a refund's.</summary>
    public required Money Amount { get; init; }

    /// <summary>The transaction id. Derived from the reference and flags when unset.</summary>
    public long? TransactionId { get; init; }

    /// <summary>The payment this transaction refunds, voids or captures. Set for a child transaction.</summary>
    public long? ParentTransactionId { get; init; }

    /// <summary><c>success</c>. Defaults to <see langword="true"/>.</summary>
    public bool Success { get; init; } = true;

    /// <summary><c>pending</c>.</summary>
    public bool IsPending { get; init; }

    /// <summary><c>is_auth</c>: the funds are held, not captured.</summary>
    public bool IsAuth { get; init; }

    /// <summary><c>is_capture</c>: this transaction captures held funds.</summary>
    public bool IsCapture { get; init; }

    /// <summary><c>is_voided</c>: the payment was voided.</summary>
    public bool IsVoided { get; init; }

    /// <summary><c>is_refunded</c>: the payment was refunded, in part or in full.</summary>
    public bool IsRefunded { get; init; }

    /// <summary>The payment's refunded total, with <see cref="IsRefunded"/>.</summary>
    public Money? RefundedAmount { get; init; }

    /// <summary><c>is_refund</c>: this child transaction is a refund. Not signed by Paymob.</summary>
    public bool IsRefund { get; init; }

    /// <summary><c>is_void</c>: this child transaction is a void. Not signed by Paymob.</summary>
    public bool IsVoid { get; init; }

    /// <summary><c>error_occured</c>.</summary>
    public bool ErrorOccured { get; init; }

    /// <summary><c>is_3d_secure</c>. Defaults to <see langword="true"/>.</summary>
    public bool Is3DSecure { get; init; } = true;

    /// <summary>The integration the customer paid through.</summary>
    public int IntegrationId { get; init; } = 4123456;

    /// <summary><c>source_data.type</c>, such as <c>card</c> or <c>wallet</c>. Defaults to <c>card</c>.</summary>
    public string? SourceType { get; init; } = "card";

    /// <summary><c>source_data.sub_type</c>, such as <c>MasterCard</c>.</summary>
    public string? SourceSubType { get; init; } = "MasterCard";

    /// <summary><c>source_data.pan</c>: a card's last four digits, or <see langword="null"/>.</summary>
    public string? Pan { get; init; } = "2346";

    /// <summary>When the transaction happened. Defaults to the builder's clock.</summary>
    public DateTimeOffset? OccurredAt { get; init; }

    /// <summary>The intention's <c>extras</c>, returned as the event's metadata.</summary>
    public IReadOnlyDictionary<string, string> Metadata { get; init; } = ImmutableDictionary<string, string>.Empty;
}
