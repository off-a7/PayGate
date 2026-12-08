# Paymob

> **Status: preview.** `PayGate.Paymob` follows Paymob's developer docs (developers.paymob.com) and its Postman collections, read on 2026-12-06. On **2026-12-08** it was run against Paymob's **Egyptian sandbox** with a test card (see "Checked in the sandbox" below):
> - an intention
> - both callbacks, verified against Paymob's own HMAC
> - lookups
> - a partial refund, a refund of the rest, and an over-refund
> - a void
>
> The recorded traffic is in [tests/fixtures/paymob](../../tests/fixtures/paymob/README.md) (`recorded-*`), with account details replaced and re-signed with a dummy key. Wallets, kiosk, BNPL, declines, the other regions, and how `null` is signed are not recorded yet. "Still open" at the end lists them.

## Setting up PayGate.Paymob

### 1. Keys and integration ids
In the Paymob dashboard (in test mode for `Sandbox`, in live mode for `Live`):
- Under **Settings → Account info**, copy the **Secret Key** (`egy_sk_test_…`), the **Public Key** (`egy_pk_test_…`), the **API Key** and the **HMAC secret**.
- Under **Developers → Payment integrations**, note the **integration id** of each payment method you want to offer. Test and live integrations have **different ids**.

```csharp
builder.Services.AddPayGate()
    .AddEventHandler<PaymentEventHandler>()
    .AddWebhookEndpoints()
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

```bash
dotnet user-secrets set "Payments:Paymob:SecretKey" "egy_sk_test_…"
dotnet user-secrets set "Payments:Paymob:PublicKey" "egy_pk_test_…"
dotnet user-secrets set "Payments:Paymob:ApiKey" "…"
dotnet user-secrets set "Payments:Paymob:HmacSecret" "…"
```

| Key | Used for |
|---|---|
| **Secret Key** | `Authorization: Token <key>` on `POST /v1/intention/` |
| **Public Key** | the unified checkout URL and `ClientSdkAction` |
| **API Key** | `POST /api/auth/tokens`, which returns the Bearer token for lookups, refunds and voids |
| **HMAC secret** | the signing key for callbacks and redirects |

`IntegrationIds` maps `PaymentMethodType` to an integration id. The keys are `Card`, `Wallet`, `CashReference` (kiosk: Aman, Masary) and `Bnpl` (valU, Souhoola, and others). A payment that asks for no method gets every configured integration. A payment that asks for a method with no id is refused with `NotSupported`, and the error names the method.

The app refuses to start in any of these cases:
- a key is missing
- no integration id is set, or an id isn't positive
- a `_test_` key is used with `Environment = Live`, or a `_live_` key with `Sandbox`
- `IntentionLifetime` (default 30 minutes) isn't positive
- `BaseUrlOverride` points at a `paymob.com` host over plain HTTP

A second merchant is a second account: `.AddPaymob(o => …, accountName: "ksa")`.

### 2. Regions

| `Region` | Host |
|---|---|
| `Egypt` (default) | `https://accept.paymob.com/` |
| `SaudiArabia` | `https://ksa.paymob.com/` |
| `UnitedArabEmirates` | `https://uae.paymob.com/` |
| `Oman` | `https://oman.paymob.com/` |

Paymob uses **the same host for test and live**. The keys decide which mode applies. `BaseUrlOverride` still wins over `Region`, for example for a stub in tests.

### 3. Callback URL
`app.MapPayGateWebhooks()` serves `/webhooks/paymob` for the default account and `/webhooks/paymob/{account}` for a named one. The same route takes both of Paymob's callbacks:
- the **processed callback**, a `POST` with the transaction as JSON
- the **response callback**, a `GET` with the transaction flattened into the query string

PayGate sends the payment's `NotificationUrl` as the intention's `notification_url`, so the dashboard needs no callback URL. Setting it there as well does no harm.

- **Callbacks never reach `localhost`.** While developing, use a tunnel (see [Receiving webhooks](../webhooks.md)) and use its HTTPS URL in `NotificationUrl`.
- The signature is in the `hmac` **query parameter**, not a header, so a proxy that strips query strings breaks verification.
- Answer 200. PayGate's default ack policy does that for every accepted callback.

### 4. Handling events
- **Act on `paymentEvent.Status`, not `Type`.** The HMAC covers the transaction's flags, but not whether a child transaction is a refund, a void or a capture (`is_refund`, `is_void` and `is_capture` aren't in the signed list). So `AddPaymob` turns `ConfirmWithProvider` on, and each event's status is read back from Paymob before your handler runs.
- Deduplicate on `EventId` in the app's inbox.
- Apply a status only when `CanTransitionTo` allows it.
- Compare `Amount` with the amount you expect.

### 5. Creating a payment

```csharp
var session = await paymob.CreatePaymentAsync(new CreatePaymentRequest
{
    MerchantReference = attempt.Reference,          // a new one for every payment attempt
    Amount = new Money(250m, Currency.Egp),
    Customer = new Customer { Name = "Mona Adel", Email = "mona@example.com", Phone = "+201001234567" },
    ReturnUrl = new Uri("https://shop.example/payments/return"),
    NotificationUrl = new Uri("https://shop.example/webhooks/paymob"),
});
```

- **Name, email and phone are required.** Paymob's `billing_data` won't take an intention without them. PayGate refuses the request first with a `Validation` error that names each missing field (`Customer.Phone`, and so on). Ask for the phone at checkout.
- The name is split at the first space into first and last name. A one-word name gets the last name `NA`. Address fields Paymob requires but the app didn't give are sent as `NA`. `PaymobPaymentOptions.BillingAddress` fills them in.
- **Line items must add up to the amount** (Paymob checks this). A request with no line items gets one, built from the description.
- `ProviderPaymentId` is Paymob's **order id** (`intention_order_id`). It is the one id to store: lookups, refunds and voids all start from it.
- `MerchantReference` is sent as `special_reference`. Use a new one for each attempt. Whether Paymob refuses a reused one isn't recorded yet; an error that says so comes back as `DuplicateReference`.
- `Metadata` is sent as `extras` and comes back on callbacks.
- `ExpiresAt` (or `IntentionLifetime`) becomes `expiration`, in seconds.

**NextAction:**
- `RedirectAction` by default, to `{host}unifiedcheckout/?publicKey=…&clientSecret=…`.
- `ClientSdkAction(clientSecret, publicKey)` when `ProviderOptions = new PaymobPaymentOptions { UseClientSdk = true }`, for Paymob's Pixel or mobile SDK.

`PaymobPaymentOptions.IntegrationIds` replaces the integrations for a single payment.

### 6. The return page
`IPayGateReturnCallbacks.ParseAsync(request, account)` checks the response callback's HMAC and gives the status it claims, the order id and the merchant reference. That is enough to pick a page. Call `GetPaymentAsync` before showing a final result, and never fulfil from the redirect.

### 7. Testing the app without Paymob
`PayGate.Testing` has `PaymobCallbackBuilder`. It builds callbacks shaped and signed like Paymob's:
- `Paid`, `Declined`, `Pending`, `Refunded` and `Voided`, or any transaction through `Build`
- `ResponseCallback` (the GET) and `Return` (a `ReturnCallbackRequest`)

```csharp
var callbacks = new PaymobCallbackBuilder(hmacSecret);
var webhook = callbacks.Paid(orderId: 217503754, "ORD-1", new Money(250m, Currency.Egp));
var result = await provider.GetRequiredService<IWebhookProcessor>().ProcessAsync(webhook);
```

There is no Paymob to confirm against, so turn confirming off **in the test only**: `ConfigureWebhooks(new PaymentAccount(PaymentProviderId.Paymob), o => o.ConfirmWithProvider = false)`. Building the same callback twice gives the same `EventId`, as Paymob's retry does.

## Lookups

| Call | Auth | Used for |
|---|---|---|
| `POST api/auth/tokens {api_key}` | none | the Bearer token. Paymob says it lasts an hour; PayGate keeps it 50 minutes, shares one refresh between concurrent callers, and renews it once on a 401 |
| `POST api/ecommerce/orders/transaction_inquiry {order_id}` or `{merchant_order_id}` | Bearer | `GetPaymentAsync`. It returns **only the latest transaction** |
| `GET api/acceptance/transactions/{id}` | Bearer | the payment transaction, when the latest one is a refund or void (`parent_transaction`) |
| `GET api/ecommerce/orders/{id}` | Bearer | an order nobody has tried to pay yet: an `Unpaid` order is `Pending` (raw `UNPAID`) |

- The inquiry and token calls are `POST`s that change nothing. PayGate sends them with an `Idempotency-Key`, so its HTTP pipeline treats them as safe to retry. Intentions, refunds and voids are never retried: a timeout on one is `OutcomeUnknown`.
- Lookup by merchant reference uses `merchant_order_id`, which is the intention's `special_reference`. When there's none, the result is `NotFound`.
- `PaymobPaymentData` carries the order id, transaction id, integration id, source type, response code and 3-D Secure flag.

## Statuses
A transaction has no status field. PayGate reads its flags in this order:

| Flags | PayGate |
|---|---|
| `is_voided` | Canceled |
| `success` with `pending` or `error_occured` | Unknown (contradictory, kept raw) |
| `success` and `is_refunded`, or a refunded amount | Refunded when it covers the amount, else PartiallyRefunded |
| `success`, `is_auth` and not `is_capture` | Authorized |
| `success` | Succeeded |
| `pending` | Pending |
| anything else | Failed |

`RawStatus` lists the flags that are set, joined with `+` (`success+is_refunded`), or `none`.

## Refund and void
- **Refund:** `POST api/acceptance/void_refund/refund {transaction_id, amount_cents}`. Partial and repeated refunds are allowed up to what is left.
- **Void:** `POST api/acceptance/void_refund/void {transaction_id}`, through `IPaymentCancelFeature`. Paymob voids only on the same business day.
- Both go to the **payment transaction**, which PayGate finds from the order id.
- **Paymob says a 200 doesn't prove the operation went through**, so PayGate reads the payment again afterwards:
  - the refunded total grew → `Succeeded`
  - the transaction is still pending → `Pending`
  - otherwise → `Failed`
- Refused before calling Paymob:
  - payments that aren't `Succeeded` or `PartiallyRefunded`
  - authorized payments (void them instead)
  - kiosk and BNPL payments: Paymob's API can't refund them
  - a different currency, or more than what is left

## Callbacks
- **Signature:** HMAC-SHA512, lowercase hex, keyed with the HMAC secret. It covers the values of these 20 fields, in this order, concatenated with **no separator**:

  `amount_cents, created_at, currency, error_occured, has_parent_transaction, id, integration_id, is_3d_secure, is_auth, is_capture, is_refunded, is_standalone_payment, is_voided, order.id, owner, pending, source_data.pan, source_data.sub_type, source_data.type, success`

  - In the POST, they're read from `obj`. In the GET they're flat, and the order id is `order`, not `order.id`.
  - Booleans are written `true` / `false`.
  - **Confirmed on 2026-12-08:** a real POST and GET for the same transaction both verified with this scheme, and so did the scheme computed from the API's own JSON for that transaction. POST and GET carry the same `hmac`.
  - **A `null` is written as an empty string. This is still provisional (P5a-02):** none of the 20 signed fields was `null` in the recorded card payments. Every rule lives in `PaymobHmac.Format`. If a wallet or kiosk callback fails to verify, the null rule is the first thing to check.
- A POST whose `type` isn't `TRANSACTION` (for example `TOKEN`, for saved cards) is acknowledged and ignored.
- **What a callback becomes:**

  | Transaction | Event |
  |---|---|
  | a payment, by its flags | `PaymentSucceeded`, `PaymentAuthorized`, `PaymentPending`, `PaymentFailed`, `PaymentCanceled`, or `RefundSucceeded` when its flags show a refund |
  | a child with `is_refund`, `success` | `RefundSucceeded`, with `RefundAmount` = this refund |
  | a child with `is_refund`, not `success`, not `pending` | `RefundFailed` |
  | a child with `is_void` or `is_voided`, `success` | `PaymentCanceled` |
  | the payment's own transaction with `is_voided` (how a void was **seen** on 2026-12-08: the same transaction id sent again, no child) | `PaymentCanceled`, a different `EventId` from the earlier `PaymentSucceeded` |
  | a child with `is_capture`, `success` | `PaymentSucceeded` |
  | anything else | acknowledged and ignored. Unknown flags are logged (warning 3200) |

- `EventId` is `paymob_evt_` and a hash of the transaction id, event type and status, so a retry has the same id.
- `ProviderPaymentId` is the order id. `MerchantReference` is the order's `merchant_order_id`.
- `OccurredAt` is the transaction's `created_at`. **Paymob writes it in local time with no offset**: a transaction received at 21:32 UTC said `23:32:14.247910` (Cairo, UTC+2). PayGate reads it in the region's time zone: Cairo, Riyadh, Dubai or Muscat. Only Cairo is confirmed. A time that carries an offset keeps it.
- `Metadata` holds the intention's `extras`, read from `payment_key_claims.extra`.
- `RawPayload` is never set. **Paymob echoes the merchant account's phone and company email** (`order.merchant`), the payment token (`payment_key_claims.redirect_url`) and the customer's billing data in every callback and lookup. **Never log or store a raw Paymob body.**

## Test cards
From Paymob's docs. **Test cards expire.** Paymob rotates them about every 30 days, so take the current ones from the docs (Developers → Test cards).

- An approved Mastercard and an approved Visa, each with any future expiry and CVV `123`.
- A declined card, and cards that stop at 3-D Secure.
- The test wallet number and its OTP and PIN (from the docs).

Kiosk and BNPL can't be paid in the sandbox, so only their mapping and refusals are covered by unit tests.

## Checked in the sandbox
Egypt, test card integration, Mastercard `…2346` with 3-D Secure, on 2026-12-08:

| Step | Seen |
|---|---|
| `POST api/auth/tokens` | **201** with `token` and `profile` (not 200) |
| `GET api/ecommerce/integrations` | lists the account's integrations: an easy way to find the ids |
| `POST v1/intention/` | 201 with `intention_order_id` and `client_secret` |
| Pay on Unified Checkout | `success`, `txn_response_code: APPROVED`, `is_3d_secure: true` |
| Processed callback (POST) | `?hmac=` in the query, `type: TRANSACTION`, `obj` with `payment_key_claims.extra` = the intention's `extras` plus `merchant_order_id`. Sent by `python-requests`, about 17 s after `created_at` |
| Response callback (GET) | the same fields flat, `order` for the order id, the **same** `hmac` as the POST |
| `GetPaymentAsync` by order id and by merchant reference | `Succeeded`, card, MasterCard, `2346` |
| Refund 3.00 of 10.00 | Paymob made a child transaction; the inquiry then returned that child, and PayGate followed `parent_transaction`: `PartiallyRefunded`, refunded 3.00 |
| Refund with no amount | refunded the remaining 7.00: `Refunded` |
| Refund again | refused by PayGate before calling Paymob |
| Void, same day | `success+is_voided`, `Canceled`. The callback was the payment's own transaction again with `is_voided: true` |

## Still open
- **P5a-01 (in part):** record a wallet payment, a declined card, a pending kiosk payment, and a refund's callback. Replace the remaining hand-written fixtures with recorded ones.
- **P5a-02:** pin how `null` is written into the HMAC string. It needs a callback where a signed field is `null`; a wallet payment, which has no card `pan`, is the likely one.
- Whether the other regions also write local times.
- Whether `transaction_inquiry` on a retried order returns the latest *try* or the latest *operation*.
- Whether a refund ever comes back pending.
- Whether Paymob refuses a reused `special_reference`.
- Whether `is_capture` and `is_auth` on the parent are reliable after a capture.
- `PaymobSandboxTests` runs with `PAYMOB_SECRET_KEY`, `PAYMOB_PUBLIC_KEY`, `PAYMOB_API_KEY`, `PAYMOB_HMAC_SECRET` and `PAYMOB_CARD_INTEGRATION_ID` (passed on 2026-12-08). Add them as repository secrets for the nightly run.
