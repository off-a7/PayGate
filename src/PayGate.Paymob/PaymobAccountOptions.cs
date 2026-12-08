namespace PayGate.Paymob;

using System.Text;

/// <summary>
/// Settings and credentials of one Paymob account, registered with
/// <see cref="PaymobPayGateBuilderExtensions.AddPaymob"/> and validated when the app starts.
/// </summary>
/// <remarks>
/// <para>
/// Keep the keys out of source control: bind them from user secrets, environment variables or a key vault. Paymob serves test
/// and live payments from the same host, and the keys decide which one a call is: <c>…_sk_test_…</c> keys only work with
/// <see cref="PaymentEnvironment.Sandbox"/> and <c>…_sk_live_…</c> keys with <see cref="PaymentEnvironment.Live"/>.
/// </para>
/// <para>
/// Every payment method is a separate Paymob <i>integration</i> with its own id, and test and live integrations have
/// different ids. Map each method the account offers in <see cref="IntegrationIds"/>, for example
/// <c>"IntegrationIds": { "Card": 4123456, "Wallet": 4123457 }</c>.
/// </para>
/// </remarks>
public sealed class PaymobAccountOptions : PaymentAccountOptions
{
    /// <summary>The secret key (<c>egy_sk_test_…</c>). Sent as <c>Authorization: Token …</c> to create payments. Required.</summary>
    public string SecretKey { get; set; } = string.Empty;

    /// <summary>The public key (<c>egy_pk_test_…</c>). Opens Unified Checkout or the Pixel SDK in the browser. Required.</summary>
    public string PublicKey { get; set; } = string.Empty;

    /// <summary>The API key. Exchanged for a one-hour token that reads, refunds and voids payments. Required.</summary>
    public string ApiKey { get; set; } = string.Empty;

    /// <summary>The HMAC secret from the dashboard. Paymob signs every callback with it. Required.</summary>
    public string HmacSecret { get; set; } = string.Empty;

    /// <summary>The account's region, which picks the host. Defaults to <see cref="PaymobRegion.Egypt"/>.</summary>
    public PaymobRegion Region { get; set; } = PaymobRegion.Egypt;

    /// <summary>
    /// The integration id of each payment method the account offers. At least one is required. A request that asks for a
    /// method missing here is refused with <see cref="PaymentErrorCode.NotSupported"/>; a request that names none offers them all.
    /// </summary>
    public IDictionary<PaymentMethodType, int> IntegrationIds { get; } = new Dictionary<PaymentMethodType, int>();

    /// <summary>How long a payment stays open when a request has no expiry. Defaults to 30 minutes.</summary>
    public TimeSpan IntentionLifetime { get; set; } = TimeSpan.FromMinutes(30);

    /// <summary>The host this account calls.</summary>
    internal Uri ApiBaseUrl => WithTrailingSlash(BaseUrlOverride ?? GetBaseUrl(Region));

    /// <summary>Returns Paymob's host for a region.</summary>
    /// <param name="region">The region.</param>
    /// <returns>The host, such as <c>https://accept.paymob.com/</c>.</returns>
    public static Uri GetBaseUrl(PaymobRegion region) => region switch
    {
        PaymobRegion.Egypt => new Uri("https://accept.paymob.com/"),
        PaymobRegion.SaudiArabia => new Uri("https://ksa.paymob.com/"),
        PaymobRegion.UnitedArabEmirates => new Uri("https://uae.paymob.com/"),
        PaymobRegion.Oman => new Uri("https://oman.paymob.com/"),
        _ => throw new ArgumentOutOfRangeException(nameof(region), region, "Unknown Paymob region."),
    };

    /// <inheritdoc/>
    protected override void AppendMembers(StringBuilder builder)
    {
        ArgumentNullException.ThrowIfNull(builder);
        builder.Append(", Region = ").Append(Region)
            .Append(", SecretKey = ").Append(Redact(SecretKey))
            .Append(", PublicKey = ").Append(Redact(PublicKey))
            .Append(", ApiKey = ").Append(Redact(ApiKey))
            .Append(", HmacSecret = ").Append(Redact(HmacSecret))
            .Append(", IntegrationIds = [")
            .AppendJoin(", ", IntegrationIds.OrderBy(p => p.Key).Select(p => $"{p.Key}: {p.Value}"))
            .Append("], IntentionLifetime = ").Append(IntentionLifetime);
    }

    private static Uri WithTrailingSlash(Uri url) =>
        url.AbsoluteUri.EndsWith('/') ? url : new Uri(url.AbsoluteUri + "/");
}
