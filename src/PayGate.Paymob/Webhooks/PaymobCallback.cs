namespace PayGate.Paymob.Webhooks;

using System.Collections.Immutable;
using System.Globalization;
using System.Text.Json;
using PayGate.Providers;

/// <summary>
/// What one transaction callback reports, read from a processed callback's <c>obj</c> or a response callback's query.
/// Everything here is read only after the HMAC matched, but the fields marked unsigned are not covered by it.
/// </summary>
internal sealed record PaymobCallback
{
    public required string TransactionId { get; init; }

    public required string OrderId { get; init; }

    public required long AmountCents { get; init; }

    public required string Currency { get; init; }

    public required PaymobFlags Flags { get; init; }

    public bool HasParentTransaction { get; init; }

    public bool IsCapture { get; init; }

    /// <summary>Unsigned: this transaction is a refund of its parent.</summary>
    public bool IsRefund { get; init; }

    /// <summary>Unsigned: this transaction voids its parent.</summary>
    public bool IsVoid { get; init; }

    public string? CreatedAt { get; init; }

    /// <summary>Unsigned: the merchant reference.</summary>
    public string? MerchantOrderId { get; init; }

    /// <summary>Unsigned: the intention's <c>extras</c>, string values only.</summary>
    public IReadOnlyDictionary<string, string> Extras { get; init; } = ImmutableDictionary<string, string>.Empty;

    public static PaymobCallback? FromJson(JsonElement obj)
    {
        string? id = Raw(obj, "id");
        string? orderId = Raw(obj, "order.id");
        if (id is null || orderId is null || !long.TryParse(Raw(obj, "amount_cents"), NumberStyles.Integer, CultureInfo.InvariantCulture, out long amount))
        {
            return null;
        }

        return new PaymobCallback
        {
            TransactionId = id,
            OrderId = orderId,
            AmountCents = amount,
            Currency = Raw(obj, "currency") ?? string.Empty,
            Flags = ReadFlags(path => Raw(obj, path), amount),
            HasParentTransaction = Bool(Raw(obj, "has_parent_transaction")),
            IsCapture = Bool(Raw(obj, "is_capture")),
            IsRefund = Bool(Raw(obj, "is_refund")),
            IsVoid = Bool(Raw(obj, "is_void")),
            CreatedAt = Raw(obj, "created_at"),
            MerchantOrderId = Raw(obj, "order.merchant_order_id"),
            Extras = ReadExtras(obj),
        };
    }

    public static PaymobCallback? FromQuery(Func<string, string?> query)
    {
        ArgumentNullException.ThrowIfNull(query);
        string? id = Text(query("id"));
        string? orderId = Text(query("order"));
        if (id is null || orderId is null || !long.TryParse(query("amount_cents"), NumberStyles.Integer, CultureInfo.InvariantCulture, out long amount))
        {
            return null;
        }

        return new PaymobCallback
        {
            TransactionId = id,
            OrderId = orderId,
            AmountCents = amount,
            Currency = query("currency") ?? string.Empty,
            Flags = ReadFlags(query, amount),
            HasParentTransaction = Bool(query("has_parent_transaction")),
            IsCapture = Bool(query("is_capture")),
            IsRefund = Bool(query("is_refund")),
            IsVoid = Bool(query("is_void")),
            CreatedAt = query("created_at"),
            MerchantOrderId = Text(query("merchant_order_id")),
        };
    }

    private static PaymobFlags ReadFlags(Func<string, string?> read, long amount) => new(
        Bool(read("success")),
        Bool(read("pending")),
        Bool(read("is_auth")),
        Bool(read("is_captured")) || Bool(read("is_capture")),
        Bool(read("is_voided")),
        Bool(read("is_refunded")),
        Bool(read("error_occured")),
        amount,
        long.TryParse(read("refunded_amount_cents"), NumberStyles.Integer, CultureInfo.InvariantCulture, out long refunded) ? refunded : 0);

    private static bool Bool(string? raw) => string.Equals(raw, "true", StringComparison.OrdinalIgnoreCase);

    private static string? Text(string? raw) => string.IsNullOrWhiteSpace(raw) ? null : raw;

    private static string? Raw(JsonElement element, string path) =>
        PaymobHmac.TryRead(element, path, out string? value) ? Text(value) : null;

    private static ImmutableDictionary<string, string> ReadExtras(JsonElement obj)
    {
        if (!obj.TryGetProperty("payment_key_claims", out var claims)
            || claims.ValueKind != JsonValueKind.Object
            || !claims.TryGetProperty("extra", out var extra)
            || extra.ValueKind != JsonValueKind.Object)
        {
            return ImmutableDictionary<string, string>.Empty;
        }

        var values = ImmutableDictionary.CreateBuilder<string, string>(StringComparer.Ordinal);
        foreach (var property in extra.EnumerateObject())
        {
            if (property.Value.ValueKind == JsonValueKind.String)
            {
                values[property.Name] = WireFormat.GetRawValue(property.Value)!;
            }
        }

        return values.ToImmutable();
    }
}
