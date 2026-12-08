namespace PayGate.Paymob.Transport;

using System.Text.Json;
using System.Text.Json.Serialization;

// Paymob's wire format, as documented at developers.paymob.com and in tests/fixtures/paymob. Only the fields PayGate reads
// are declared; unknown fields are ignored and numbers may arrive as strings, so a new field or a quoted amount never
// breaks a read. Booleans are nullable because Paymob sends null for flags that don't apply yet.

/// <summary><c>POST /v1/intention/</c>, with <c>Authorization: Token {secret key}</c>.</summary>
internal sealed class PaymobIntentionRequest
{
    /// <summary>Minor units: piasters for EGP.</summary>
    public required long Amount { get; init; }

    public required string Currency { get; init; }

    /// <summary>Integration ids.</summary>
    public required IReadOnlyList<int> PaymentMethods { get; init; }

    /// <summary>Must add up to <see cref="Amount"/>.</summary>
    public required IReadOnlyList<PaymobItem> Items { get; init; }

    public required PaymobBillingData BillingData { get; init; }

    public PaymobIntentionCustomer? Customer { get; init; }

    /// <summary>The merchant reference. Comes back as the order's <c>merchant_order_id</c>.</summary>
    public required string SpecialReference { get; init; }

    public IReadOnlyDictionary<string, string>? Extras { get; init; }

    public string? NotificationUrl { get; init; }

    public string? RedirectionUrl { get; init; }

    /// <summary>Seconds until the intention expires.</summary>
    public int? Expiration { get; init; }
}

internal sealed class PaymobItem
{
    public required string Name { get; init; }

    /// <summary>The unit price in minor units.</summary>
    public required long Amount { get; init; }

    public string? Description { get; init; }

    public required int Quantity { get; init; }
}

/// <summary>Paymob refuses an intention without first and last name, email and phone; every other part may be <c>NA</c>.</summary>
internal sealed class PaymobBillingData
{
    public required string FirstName { get; init; }

    public required string LastName { get; init; }

    public required string Email { get; init; }

    public required string PhoneNumber { get; init; }

    public string Apartment { get; init; } = "NA";

    public string Street { get; init; } = "NA";

    public string Building { get; init; } = "NA";

    public string Floor { get; init; } = "NA";

    public string City { get; init; } = "NA";

    public string State { get; init; } = "NA";

    public string Country { get; init; } = "NA";

    public string PostalCode { get; init; } = "NA";
}

internal sealed class PaymobIntentionCustomer
{
    public required string FirstName { get; init; }

    public required string LastName { get; init; }

    public required string Email { get; init; }
}

/// <summary>The intention-create response. Its payment keys are deliberately not declared.</summary>
internal sealed class PaymobIntentionResponse
{
    /// <summary>The intention id, such as <c>pi_test_…</c>.</summary>
    public string? Id { get; init; }

    /// <summary>The Paymob order behind the intention: PayGate's provider payment id.</summary>
    public long? IntentionOrderId { get; init; }

    public string? ClientSecret { get; init; }

    public string? Status { get; init; }

    public string? SpecialReference { get; init; }
}

/// <summary><c>POST /api/auth/tokens</c>.</summary>
internal sealed class PaymobAuthRequest
{
    public required string ApiKey { get; init; }
}

/// <summary>The token answer. The merchant profile it also carries is not declared.</summary>
internal sealed class PaymobAuthResponse
{
    public string? Token { get; init; }
}

/// <summary><c>POST /api/ecommerce/orders/transaction_inquiry</c>: by one of the two ids.</summary>
internal sealed class PaymobInquiryRequest
{
    public long? OrderId { get; init; }

    public string? MerchantOrderId { get; init; }
}

/// <summary><c>POST /api/acceptance/void_refund/refund</c> and <c>…/void</c> (no amount).</summary>
internal sealed class PaymobVoidRefundRequest
{
    public required long TransactionId { get; init; }

    public long? AmountCents { get; init; }
}

/// <summary>A transaction, as the inquiry, transaction read, refund, void and processed callback return it.</summary>
internal sealed class PaymobTransaction
{
    public long? Id { get; init; }

    public bool? Pending { get; init; }

    public long? AmountCents { get; init; }

    public bool? Success { get; init; }

    public bool? IsAuth { get; init; }

    public bool? IsCapture { get; init; }

    public bool? IsCaptured { get; init; }

    public bool? IsStandalonePayment { get; init; }

    public bool? IsVoided { get; init; }

    public bool? IsRefunded { get; init; }

    /// <summary>Set on the child transaction a void creates. Not signed in callbacks.</summary>
    public bool? IsVoid { get; init; }

    /// <summary>Set on the child transaction a refund creates. Not signed in callbacks.</summary>
    public bool? IsRefund { get; init; }

    [JsonPropertyName("is_3d_secure")]
    public bool? Is3DSecure { get; init; }

    public long? IntegrationId { get; init; }

    public bool? HasParentTransaction { get; init; }

    /// <summary>The payment a refund, void or capture belongs to.</summary>
    public long? ParentTransaction { get; init; }

    public PaymobOrder? Order { get; init; }

    public string? CreatedAt { get; init; }

    public string? Currency { get; init; }

    public PaymobSourceData? SourceData { get; init; }

    /// <summary>Paymob's spelling.</summary>
    public bool? ErrorOccured { get; init; }

    public long? RefundedAmountCents { get; init; }

    public long? CapturedAmount { get; init; }

    /// <summary>The acquirer's answer: <c>message</c>, <c>txn_response_code</c> and more, in shapes that vary by integration.</summary>
    public JsonElement Data { get; init; }
}

internal sealed class PaymobOrder
{
    public long? Id { get; init; }

    public string? MerchantOrderId { get; init; }

    public long? AmountCents { get; init; }

    public string? Currency { get; init; }

    /// <summary><c>PAID</c> or <c>UNPAID</c>.</summary>
    public string? PaymentStatus { get; init; }

    public string? CreatedAt { get; init; }
}

internal sealed class PaymobSourceData
{
    /// <summary>The last four digits of a card, or the wallet's phone number.</summary>
    public string? Pan { get; init; }

    /// <summary><c>card</c>, <c>wallet</c>, <c>aman</c>, <c>valu</c>….</summary>
    public string? Type { get; init; }

    /// <summary>The card brand, such as <c>MasterCard</c>, or the method's sub-type.</summary>
    public string? SubType { get; init; }
}

[JsonSourceGenerationOptions(
    PropertyNamingPolicy = JsonKnownNamingPolicy.SnakeCaseLower,
    DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    NumberHandling = JsonNumberHandling.AllowReadingFromString,
    PropertyNameCaseInsensitive = true)]
[JsonSerializable(typeof(PaymobIntentionRequest))]
[JsonSerializable(typeof(PaymobIntentionResponse))]
[JsonSerializable(typeof(PaymobAuthRequest))]
[JsonSerializable(typeof(PaymobAuthResponse))]
[JsonSerializable(typeof(PaymobInquiryRequest))]
[JsonSerializable(typeof(PaymobVoidRefundRequest))]
[JsonSerializable(typeof(PaymobTransaction))]
[JsonSerializable(typeof(PaymobOrder))]
internal sealed partial class PaymobJsonContext : JsonSerializerContext;
