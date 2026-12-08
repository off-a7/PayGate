namespace PayGate.Paymob.Webhooks;

using PayGate.Webhooks;

/// <summary>
/// Reads the customer's browser coming back from Paymob (the response callback, sent to the intention's
/// <c>redirection_url</c>). Paymob signs it with the same HMAC as the processed callback. The redirect is informational and
/// may never come, so nothing here moves an order.
/// </summary>
internal sealed class PaymobReturnParser(IPaymentCredentialsProvider<PaymobAccountOptions> credentials) : IPaymentReturnParser
{
    public PaymentProviderId Provider => PaymentProviderId.Paymob;

    public async ValueTask<ReturnCallbackResult> ParseAsync(ReturnCallbackRequest request, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);

        var callback = PaymobCallback.FromQuery(request.GetQuery);
        bool valid = false;
        if (callback is not null && PaymobHmac.TryBuild(request.GetQuery, out string signed, out _))
        {
            var options = await credentials.GetCredentialsAsync(request.Account, cancellationToken).ConfigureAwait(false);
            valid = PaymobHmac.Matches(options.HmacSecret, signed, request.GetQuery(PaymobHmac.Parameter));
        }

        string? merchantReference = request.GetQuery("merchant_order_id") is { Length: > 0 } reference ? reference : null;
        return new ReturnCallbackResult
        {
            Account = request.Account,
            Verification = valid ? ReturnCallbackVerification.Valid : ReturnCallbackVerification.Invalid,

            // The order id is signed; the merchant reference rides along unsigned.
            ProviderPaymentId = valid ? callback!.OrderId : null,
            MerchantReference = merchantReference,

            // A tampered query claims nothing. A valid one still only indicates.
            IndicatedStatus = valid ? PaymobMapping.Status(callback!.Flags) : null,
        };
    }
}
