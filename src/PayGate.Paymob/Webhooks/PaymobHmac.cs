namespace PayGate.Paymob.Webhooks;

using System.Text;
using System.Text.Json;
using PayGate.Providers;

/// <summary>
/// Paymob's transaction HMAC (developers.paymob.com, HMAC calculation): HMAC-SHA512 with the account's HMAC secret over the
/// values of 20 fixed fields, in this order, concatenated with no separator, as lowercase hex in the query's <c>hmac</c>.
/// </summary>
/// <remarks>
/// The processed callback (POST, JSON) nests some fields (<c>order.id</c>, <c>source_data.pan</c>); the response callback
/// (GET, the browser's redirect) sends the same values flat, with <c>order</c> for the order id. A missing field fails the
/// check: a callback is never verified over fewer fields than Paymob signs.
/// </remarks>
internal static class PaymobHmac
{
    /// <summary>The query parameter the signature arrives in, for both callbacks.</summary>
    public const string Parameter = "hmac";

    /// <summary>The signed fields of a processed callback's <c>obj</c>, in signing order. A dot is a nested object.</summary>
    public static readonly IReadOnlyList<string> ProcessedFields =
    [
        "amount_cents", "created_at", "currency", "error_occured", "has_parent_transaction", "id", "integration_id",
        "is_3d_secure", "is_auth", "is_capture", "is_refunded", "is_standalone_payment", "is_voided", "order.id", "owner",
        "pending", "source_data.pan", "source_data.sub_type", "source_data.type", "success",
    ];

    /// <summary>The signed query parameters of a response callback, in the same order.</summary>
    public static readonly IReadOnlyList<string> ResponseFields =
    [
        "amount_cents", "created_at", "currency", "error_occured", "has_parent_transaction", "id", "integration_id",
        "is_3d_secure", "is_auth", "is_capture", "is_refunded", "is_standalone_payment", "is_voided", "order", "owner",
        "pending", "source_data.pan", "source_data.sub_type", "source_data.type", "success",
    ];

    /// <summary>
    /// Writes one signed value. Booleans are <c>true</c>/<c>false</c> and numbers keep the text Paymob sent.
    /// </summary>
    /// <remarks>
    /// PROVISIONAL: how Paymob writes a JSON <c>null</c> (a wallet payment's <c>source_data.pan</c>, for one) into the signed
    /// string is not documented and not yet recorded. PayGate signs it as the empty string, as Paymob's own PHP and Node
    /// samples produce. Confirm against a recorded sandbox callback (docs/plan/phase-5a-paymob.md, P5a-02).
    /// </remarks>
    public static string Format(string? raw) => raw ?? string.Empty;

    /// <summary>Builds the signed string of a processed callback's <c>obj</c>.</summary>
    public static bool TryBuild(JsonElement transaction, out string signed, out string? problem)
    {
        var builder = new StringBuilder(256);
        foreach (string field in ProcessedFields)
        {
            if (!TryRead(transaction, field, out string? value))
            {
                signed = string.Empty;
                problem = $"The callback has no {field}, which Paymob signs.";
                return false;
            }

            builder.Append(Format(value));
        }

        signed = builder.ToString();
        problem = null;
        return true;
    }

    /// <summary>Builds the signed string of a response callback's query.</summary>
    public static bool TryBuild(Func<string, string?> query, out string signed, out string? problem)
    {
        ArgumentNullException.ThrowIfNull(query);
        var builder = new StringBuilder(256);
        foreach (string field in ResponseFields)
        {
            if (query(field) is not { } value)
            {
                signed = string.Empty;
                problem = $"The query has no {field}, which Paymob signs.";
                return false;
            }

            builder.Append(Format(value));
        }

        signed = builder.ToString();
        problem = null;
        return true;
    }

    public static bool Matches(string hmacSecret, string signed, string? hmac) =>
        !string.IsNullOrEmpty(hmacSecret) && Signatures.FixedTimeEqualsHex(Signatures.HmacSha512(hmacSecret, signed), hmac);

    /// <summary>Reads a dotted path such as <c>source_data.pan</c> with <see cref="WireFormat.GetRawValue"/>.</summary>
    public static bool TryRead(JsonElement element, string path, out string? value)
    {
        int dot = path.IndexOf('.', StringComparison.Ordinal);
        if (dot < 0)
        {
            return WireFormat.TryGetRawProperty(element, path, out value);
        }

        value = null;
        return element.ValueKind == JsonValueKind.Object
            && element.TryGetProperty(path[..dot], out var child)
            && TryRead(child, path[(dot + 1)..], out value);
    }
}
