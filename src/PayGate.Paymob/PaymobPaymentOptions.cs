namespace PayGate.Paymob;

/// <summary>
/// Paymob-only choices for one payment, passed as <see cref="CreatePaymentRequest.ProviderOptions"/>. Anything left unset
/// falls back to the account's <see cref="PaymobAccountOptions"/>.
/// </summary>
public sealed record PaymobPaymentOptions : ProviderPaymentOptions
{
    /// <inheritdoc/>
    public override PaymentProviderId Provider => PaymentProviderId.Paymob;

    /// <summary>
    /// Returns a <see cref="ClientSdkAction"/> with the intention's client secret and the account's public key, for Paymob's
    /// Pixel SDK or mobile SDKs, instead of a <see cref="RedirectAction"/> to Unified Checkout.
    /// </summary>
    public bool UseClientSdk { get; init; }

    /// <summary>
    /// The exact Paymob integration ids to offer, in place of those <see cref="PaymobAccountOptions.IntegrationIds"/> maps
    /// from <see cref="CreatePaymentRequest.AllowedPaymentMethods"/>. For an integration the account settings don't name,
    /// such as a second card integration with installments.
    /// </summary>
    public IReadOnlyList<int>? IntegrationIds { get; init; }

    /// <summary>The customer's billing address, which some card integrations check. Paymob receives <c>NA</c> for any part left out.</summary>
    public PaymobBillingAddress? BillingAddress { get; init; }
}

/// <summary>A billing address for <see cref="PaymobPaymentOptions.BillingAddress"/>.</summary>
public sealed record PaymobBillingAddress
{
    /// <summary>The street.</summary>
    public string? Street { get; init; }

    /// <summary>The building.</summary>
    public string? Building { get; init; }

    /// <summary>The floor.</summary>
    public string? Floor { get; init; }

    /// <summary>The apartment.</summary>
    public string? Apartment { get; init; }

    /// <summary>The city.</summary>
    public string? City { get; init; }

    /// <summary>The state or governorate.</summary>
    public string? State { get; init; }

    /// <summary>The country, as an ISO 3166 code such as <c>EG</c>.</summary>
    public string? Country { get; init; }

    /// <summary>The postal code.</summary>
    public string? PostalCode { get; init; }
}
