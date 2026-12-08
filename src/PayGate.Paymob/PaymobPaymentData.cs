namespace PayGate.Paymob;

/// <summary>
/// Paymob details of a payment, returned as <see cref="PaymentDetails.ProviderData"/>. Read it with
/// <c>details.GetProviderData&lt;PaymobPaymentData&gt;()</c>.
/// </summary>
public sealed record PaymobPaymentData
{
    /// <summary>The Paymob order, which is also <see cref="PaymentDetails.ProviderPaymentId"/>.</summary>
    public long OrderId { get; init; }

    /// <summary>The Paymob transaction the money moved on, which refunds and voids go to. <see langword="null"/> until the customer tries to pay.</summary>
    public long? TransactionId { get; init; }

    /// <summary>The integration the customer paid through.</summary>
    public long? IntegrationId { get; init; }

    /// <summary>Paymob's name for how the customer paid, such as <c>card</c>, <c>wallet</c> or <c>aman</c>.</summary>
    public string? SourceType { get; init; }

    /// <summary>The acquirer's response code, such as <c>APPROVED</c>, when Paymob reports one.</summary>
    public string? ResponseCode { get; init; }

    /// <summary>Whether the card payment went through 3-D Secure.</summary>
    public bool? Is3DSecure { get; init; }
}
