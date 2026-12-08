namespace PayGate.Paymob;

using System.Globalization;
using System.Net;
using System.Text.Json;
using PayGate.Paymob.Transport;

/// <summary>Paymob's transaction flags, methods and errors in PayGate's terms (docs/providers/paymob.md).</summary>
internal static class PaymobMapping
{
    /// <summary>
    /// Maps a payment transaction's flags. Paymob has no status field: the flags are read in this order, and a combination that
    /// contradicts itself maps to <see cref="PaymentStatus.Unknown"/>, never to a guess.
    /// <list type="number">
    /// <item><c>is_voided</c>: <see cref="PaymentStatus.Canceled"/>.</item>
    /// <item><c>success</c> with <c>pending</c> or <c>error_occured</c>: <see cref="PaymentStatus.Unknown"/>.</item>
    /// <item><c>success</c> with <c>is_refunded</c> or a refunded amount: <see cref="PaymentStatus.Refunded"/> when it
    /// covers the amount, else <see cref="PaymentStatus.PartiallyRefunded"/>.</item>
    /// <item><c>success</c> with <c>is_auth</c>, not captured: <see cref="PaymentStatus.Authorized"/>.</item>
    /// <item><c>success</c>: <see cref="PaymentStatus.Succeeded"/>.</item>
    /// <item><c>pending</c>: <see cref="PaymentStatus.Pending"/>.</item>
    /// <item>Otherwise: <see cref="PaymentStatus.Failed"/> (declined, or an error).</item>
    /// </list>
    /// </summary>
    public static PaymentStatus Status(PaymobFlags flags)
    {
        if (flags.IsVoided)
        {
            return PaymentStatus.Canceled;
        }

        if (flags.Success && (flags.Pending || flags.ErrorOccured))
        {
            return PaymentStatus.Unknown;
        }

        if (flags.Success && (flags.IsRefunded || flags.RefundedAmountCents > 0))
        {
            return flags.RefundedAmountCents >= flags.AmountCents && flags.AmountCents > 0
                ? PaymentStatus.Refunded
                : PaymentStatus.PartiallyRefunded;
        }

        if (flags.Success && flags.IsAuth && !flags.IsCaptured)
        {
            return PaymentStatus.Authorized;
        }

        if (flags.Success)
        {
            return PaymentStatus.Succeeded;
        }

        return flags.Pending ? PaymentStatus.Pending : PaymentStatus.Failed;
    }

    public static PaymentStatus Status(PaymobTransaction transaction) => Status(PaymobFlags.From(transaction));

    /// <summary>
    /// The raw status PayGate reports: the names of the flags that are set, joined with <c>+</c>, such as
    /// <c>success+is_refunded</c>, or <c>none</c> for a declined payment. Paymob itself has no status string.
    /// </summary>
    public static string RawStatus(PaymobFlags flags)
    {
        var set = new List<string>(4);
        Add(flags.Success, "success");
        Add(flags.Pending, "pending");
        Add(flags.IsAuth, "is_auth");
        Add(flags.IsCaptured, "is_captured");
        Add(flags.IsVoided, "is_voided");
        Add(flags.IsRefunded, "is_refunded");
        Add(flags.ErrorOccured, "error_occured");
        return set.Count == 0 ? "none" : string.Join('+', set);

        void Add(bool on, string name)
        {
            if (on)
            {
                set.Add(name);
            }
        }
    }

    public static PaymentMethodType Method(string? sourceType) => sourceType?.Trim().ToUpperInvariant() switch
    {
        "CARD" or "TOKEN" or "APPLE_PAY" or "GOOGLE_PAY" => PaymentMethodType.Card,
        "WALLET" => PaymentMethodType.Wallet,
        "INSTAPAY" => PaymentMethodType.InstaPay,
        "AMAN" or "MASARY" or "KIOSK" or "CASH_PRESENT" or "CASH" or "BEE" or "FAWRY" => PaymentMethodType.CashReference,
        "VALU" or "SOUHOOLA" or "SYMPL" or "PREMIUM" or "FORSA" or "HALAN" or "CONTACT" or "TRU" or "SHAHRY" or "MOGO" or "TABBY" or "TAMARA"
            => PaymentMethodType.Bnpl,
        _ => PaymentMethodType.Other,
    };

    /// <summary>Paymob can't refund a kiosk payment or a BNPL loan through the API.</summary>
    public static bool IsRefundable(PaymentMethodType method) => method is not (PaymentMethodType.CashReference or PaymentMethodType.Bnpl);

    public static string? Last4(string? pan)
    {
        if (string.IsNullOrEmpty(pan) || pan.Length < 4)
        {
            return null;
        }

        string tail = pan[^4..];
        return tail.All(char.IsAsciiDigit) ? tail : null;
    }

    /// <summary>Reads a text field of a transaction's <c>data</c>, whatever type the integration sent it as.</summary>
    public static string? DataText(JsonElement data, string name)
    {
        if (data.ValueKind != JsonValueKind.Object || !data.TryGetProperty(name, out var value))
        {
            return null;
        }

        string? text = value.ValueKind switch
        {
            JsonValueKind.String => value.GetString(),
            JsonValueKind.Number => value.GetRawText(),
            _ => null,
        };
        return string.IsNullOrWhiteSpace(text) ? null : text;
    }

    public static PaymentFailureReason Failure(PaymobTransaction transaction) => new()
    {
        Code = transaction.ErrorOccured == true ? PaymentErrorCode.ProviderError : PaymentErrorCode.Declined,
        ProviderCode = DataText(transaction.Data, "txn_response_code") ?? DataText(transaction.Data, "acq_response_code"),
        Message = DataText(transaction.Data, "message"),
    };

    /// <summary>
    /// Reads a Paymob time. Paymob writes them without an offset, in the region's local time: an Egyptian transaction
    /// created at 21:32 UTC says <c>23:32:14.24791</c> (seen 2026-12-08). A time that does carry an offset keeps it.
    /// </summary>
    public static DateTimeOffset? Time(string? raw, PaymobRegion region)
    {
        if (!DateTime.TryParse(raw, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var parsed))
        {
            return null;
        }

        if (parsed.Kind != DateTimeKind.Unspecified)
        {
            return DateTimeOffset.TryParse(raw, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var withOffset) ? withOffset : null;
        }

        var zone = TimeZone(region);
        return new DateTimeOffset(parsed, zone.GetUtcOffset(parsed)).ToUniversalTime();
    }

    private static readonly System.Collections.Concurrent.ConcurrentDictionary<PaymobRegion, TimeZoneInfo> _zones = new();

    /// <summary>The region's time zone. Only Egypt's is confirmed from traffic; the others assume the same practice.</summary>
    internal static TimeZoneInfo TimeZone(PaymobRegion region) => _zones.GetOrAdd(region, static r =>
    {
        var (id, hours) = r switch
        {
            PaymobRegion.SaudiArabia => ("Asia/Riyadh", 3),
            PaymobRegion.UnitedArabEmirates => ("Asia/Dubai", 4),
            PaymobRegion.Oman => ("Asia/Muscat", 4),
            _ => ("Africa/Cairo", 2),
        };

        try
        {
            return TimeZoneInfo.FindSystemTimeZoneById(id);
        }
        catch (Exception exception) when (exception is TimeZoneNotFoundException or InvalidTimeZoneException)
        {
            // No time zone data on the host: the standard offset, without Egypt's summer time.
            return TimeZoneInfo.CreateCustomTimeZone(id, TimeSpan.FromHours(hours), id, id);
        }
    });

    /// <summary>
    /// Turns a 4xx Paymob answered with into an error. A 401 means different things by call: on a refund or void the payment
    /// was just read with the same token, so the 401 is Paymob refusing the operation. Anywhere else the keys are wrong.
    /// </summary>
    public static PaymentError Error(string call, HttpStatusCode status, PaymobError? error, bool afterSuccessfulRead)
    {
        int code = (int)status;
        string? providerMessage = error?.Field is { } field ? $"{field}: {error.Message}" : error?.Message;
        string providerCode = code.ToString(CultureInfo.InvariantCulture);
        string detail = providerMessage is null ? $"{call} was refused with {code}." : $"{call} was refused with {code}: {providerMessage}";

        // Not recorded yet: Paymob's wording for a reused special_reference. Matched loosely so the app gets the right code.
        if (error?.Field?.Contains("special_reference", StringComparison.Ordinal) == true
            || (error?.Message is { } message
                && message.Contains("reference", StringComparison.OrdinalIgnoreCase)
                && (message.Contains("exist", StringComparison.OrdinalIgnoreCase)
                    || message.Contains("duplicate", StringComparison.OrdinalIgnoreCase)
                    || message.Contains("unique", StringComparison.OrdinalIgnoreCase))))
        {
            return PaymentError.DuplicateReference($"{detail} The merchant reference was already used; use a new one per attempt.", providerCode) with
            {
                ProviderMessage = providerMessage,
            };
        }

        var errorCode = status switch
        {
            HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden when afterSuccessfulRead => PaymentErrorCode.Validation,
            HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden => PaymentErrorCode.Authentication,
            HttpStatusCode.NotFound => PaymentErrorCode.NotFound,
            HttpStatusCode.BadRequest or HttpStatusCode.Conflict or HttpStatusCode.UnprocessableEntity => PaymentErrorCode.Validation,
            _ => PaymentErrorCode.ProviderError,
        };

        string text = errorCode switch
        {
            PaymentErrorCode.Authentication =>
                $"{detail} Check the SecretKey and ApiKey, that they belong to the account's Region, and that test keys go with Environment = Sandbox.",
            PaymentErrorCode.NotFound or PaymentErrorCode.Validation when providerMessage?.Contains("integration", StringComparison.OrdinalIgnoreCase) == true =>
                $"{detail} Check IntegrationIds: test and live integrations have different ids.",
            _ => detail,
        };
        return new PaymentError { Code = errorCode, Message = text, ProviderCode = providerCode, ProviderMessage = providerMessage };
    }
}

/// <summary>The flags of one Paymob transaction that decide its status, from an API answer or a callback.</summary>
internal readonly record struct PaymobFlags(
    bool Success,
    bool Pending,
    bool IsAuth,
    bool IsCaptured,
    bool IsVoided,
    bool IsRefunded,
    bool ErrorOccured,
    long AmountCents,
    long RefundedAmountCents)
{
    public static PaymobFlags From(PaymobTransaction transaction)
    {
        ArgumentNullException.ThrowIfNull(transaction);
        return new PaymobFlags(
            transaction.Success == true,
            transaction.Pending == true,
            transaction.IsAuth == true,

            // An auth transaction is captured once Paymob says so or a captured amount appears.
            transaction.IsCaptured == true || transaction.IsCapture == true || transaction.CapturedAmount > 0,
            transaction.IsVoided == true,
            transaction.IsRefunded == true,
            transaction.ErrorOccured == true,
            transaction.AmountCents ?? 0,
            transaction.RefundedAmountCents ?? 0);
    }
}
