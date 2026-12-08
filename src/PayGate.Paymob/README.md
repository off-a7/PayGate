# PayGate.Paymob

Paymob provider for PayGate. It supports Intention API payments through Unified Checkout or the Pixel SDK, status lookup, refunds and voids, and HMAC-verified callbacks.

> **Preview.** The package follows Paymob's documentation and was checked in Paymob's Egyptian sandbox with a card: payments, callbacks, lookups, refunds and a void. Wallets, kiosk and BNPL are not recorded yet, and the way a `null` value is written into the callback HMAC is still provisional. See the [PayGate repository](https://github.com/off-a7/PayGate) and the [Paymob notes](https://github.com/off-a7/PayGate/blob/main/docs/providers/paymob.md).

```csharp
builder.Services.AddPayGate()
    .AddPaymob(o => builder.Configuration.GetSection("Payments:Paymob").Bind(o));
```

```json
{
  "Payments": {
    "Paymob": {
      "Environment": "Sandbox",
      "Region": "Egypt",
      "IntegrationIds": { "Card": 4123456, "Wallet": 4123457 }
    }
  }
}
```

Keep `SecretKey`, `PublicKey`, `ApiKey` and `HmacSecret` out of `appsettings.json`. Store them in user secrets, environment variables or a key vault.

Each payment method in Paymob is an *integration* with its own id, and test and live integrations have different ids. The app refuses to start in any of these cases:
- a key is missing;
- no integration id is set;
- a test key is used with `Environment = Live`, or a live key with `Environment = Sandbox`.

```csharp
var paymob = resolver.GetGateway(new PaymentAccount(PaymentProviderId.Paymob));
var session = await paymob.CreatePaymentAsync(new CreatePaymentRequest
{
    MerchantReference = attempt.Reference,          // a new one for every payment attempt
    Amount = new Money(250m, Currency.Egp),
    Customer = new Customer { Name = "Mona Adel", Email = "mona@example.com", Phone = "+201001234567" },
    ReturnUrl = new Uri("https://shop.example/payments/return"),
    NotificationUrl = new Uri("https://shop.example/webhooks/paymob"),
});
// Redirect the customer to ((RedirectAction)session.Value.NextAction).Url and keep session.Value.ProviderPaymentId (the Paymob order id).
```

Paymob needs the customer's **name, email and phone**. A request missing any of them is refused before it reaches Paymob, and the error names the missing field. Line items must add up to the amount. If a request has no line items, one is built from the description.

To use Paymob's Pixel or mobile SDK instead of the hosted page, set `ProviderOptions = new PaymobPaymentOptions { UseClientSdk = true }`. You then get a `ClientSdkAction` with the client secret and public key.

Callbacks come in through `PayGate.AspNetCore` (`app.MapPayGateWebhooks()`). They reach the app's `IPaymentEventHandler` only after the HMAC in their `hmac` query parameter checks out.

Paymob doesn't sign whether a child transaction is a refund or a void, so `AddPaymob` turns `ConfirmWithProvider` on. Each event's status is then read back from Paymob before the handler runs, so **act on `paymentEvent.Status`**, not on `Type`.

The customer's return to `ReturnUrl` (Paymob's response callback) is informational. `IPayGateReturnCallbacks.ParseAsync` checks its HMAC and gives the status it claims. Fulfil an order only from callbacks or lookups.

Paymob's API can't refund kiosk (Aman, Masary) or BNPL payments.

Requires .NET 10 (`net10.0`).
