// Grows with the public API: each phase adds calls here so the packages are exercised under
// strict consumer settings, not just referenced.
using PayGate;
using PayGate.AspNetCore;
using PayGate.Kashier;
using PayGate.Paymob;
using PayGate.Providers;
using PayGate.Testing;
using PayGate.Webhooks;

var builder = WebApplication.CreateBuilder(args);
builder.Services.AddControllers();
builder.Services.AddPayGate()
    .AddEventHandler<ConsumerEventHandler>()
    .AddWebhookEndpoints(options => options.MaxBodyBytes = 128 * 1024)
    .AddPayGateFake(options => options.Flow = FakeFlow.DisplayReference)
    .AddKashier(options => builder.Configuration.GetSection("Payments:Kashier").Bind(options))
    .AddPaymob(options => builder.Configuration.GetSection("Payments:Paymob").Bind(options))
    .ConfigureWebhooks(new PaymentAccount(FakePaymentGateway.ProviderId), options => options.ConfirmWithProvider = true);

var app = builder.Build();
app.MapPayGateWebhooks().AllowAnonymous();
app.MapControllers();

app.MapGet("/", (IPaymentGatewayResolver resolver) =>
{
    var amount = new Money(150m, Currency.Egp);
    bool hasKashier = resolver.TryGetGateway(new PaymentAccount(PaymentProviderId.Kashier), out _);
    return $"PayGate consumer check: {WireFormat.ToDecimalString(amount)}, kashier registered: {hasKashier}";
});

app.MapPost("/kashier", async (IPaymentGatewayResolver resolver, CancellationToken cancellationToken) =>
{
    var kashier = resolver.GetGateway(new PaymentAccount(PaymentProviderId.Kashier));
    var created = await kashier.CreatePaymentAsync(
        new CreatePaymentRequest
        {
            MerchantReference = "consumer-check-kashier",
            Amount = new Money(150m, Currency.Egp),
            ReturnUrl = new Uri("https://shop.example/payments/return"),
            ProviderOptions = new KashierPaymentOptions { Display = "ar", MaxFailureAttempts = 1 },
        },
        cancellationToken);
    if (created.IsFailure)
    {
        return Results.Problem(created.Error.Message);
    }

    var details = await kashier.GetPaymentAsync(PaymentLookup.ByProviderPaymentId(created.Value.ProviderPaymentId), cancellationToken);
    string? orderId = details.IsSuccess ? details.Value.GetProviderData<KashierPaymentData>()?.OrderId : null;
    bool canCancel = kashier.TryGetFeature<IPaymentCancelFeature>(out _);
    return Results.Ok(new { orderId, canCancel });
});

app.MapGet("/kashier/return", async (HttpRequest request, IPayGateReturnCallbacks returns, CancellationToken cancellationToken) =>
{
    var claim = await returns.ParseAsync(request, new PaymentAccount(PaymentProviderId.Kashier), cancellationToken);
    return Results.Ok(new { claim.Verification, claim.MerchantReference, claim.IndicatedStatus });
});

app.MapPost("/kashier/webhook", async (IConfiguration configuration, IWebhookProcessor processor, CancellationToken cancellationToken) =>
{
    var builder = new KashierWebhookBuilder(configuration["Payments:Kashier:PaymentApiKey"] ?? "not-configured");
    var webhook = builder.Build(new KashierWebhook { Event = "pay", MerchantReference = "consumer-check-kashier", Amount = new Money(150m, Currency.Egp) });
    var result = await processor.ProcessAsync(webhook, cancellationToken);
    return Results.StatusCode(result.Ack.StatusCode);
});

app.MapPost("/paymob", async (IPaymentGatewayResolver resolver, CancellationToken cancellationToken) =>
{
    var paymob = resolver.GetGateway(new PaymentAccount(PaymentProviderId.Paymob));
    var created = await paymob.CreatePaymentAsync(
        new CreatePaymentRequest
        {
            MerchantReference = "consumer-check-paymob",
            Amount = new Money(150m, Currency.Egp),
            Customer = new Customer { Name = "Consumer Check", Email = "check@example.com", Phone = "+201000000000" },
            ReturnUrl = new Uri("https://shop.example/payments/return"),
            ProviderOptions = new PaymobPaymentOptions
            {
                UseClientSdk = true,
                BillingAddress = new PaymobBillingAddress { City = "Cairo", Country = "EG" },
            },
        },
        cancellationToken);
    if (created.IsFailure)
    {
        return Results.Problem(created.Error.Message);
    }

    var details = await paymob.GetPaymentAsync(PaymentLookup.ByProviderPaymentId(created.Value.ProviderPaymentId), cancellationToken);
    long? transactionId = details.IsSuccess ? details.Value.GetProviderData<PaymobPaymentData>()?.TransactionId : null;
    return Results.Ok(new { transactionId, host = PaymobAccountOptions.GetBaseUrl(PaymobRegion.Egypt) });
});

app.MapPost("/paymob/webhook", async (IConfiguration configuration, IWebhookProcessor processor, CancellationToken cancellationToken) =>
{
    var callbacks = new PaymobCallbackBuilder(configuration["Payments:Paymob:HmacSecret"] ?? "not-configured");
    var webhook = callbacks.Build(new PaymobTransactionCallback { OrderId = 1, MerchantReference = "consumer-check-paymob", Amount = new Money(150m, Currency.Egp) });
    var result = await processor.ProcessAsync(webhook, cancellationToken);
    return Results.StatusCode(result.Ack.StatusCode);
});

app.MapPost("/fake", async (FakePaymentGateway fake, IWebhookProcessor processor, CancellationToken cancellationToken) =>
{
    var request = new CreatePaymentRequest { MerchantReference = "consumer-check", Amount = new Money(150m, Currency.Egp) };
    var session = await fake.CreatePaymentAsync(request, cancellationToken);
    fake.Succeed(session.Value.ProviderPaymentId);

    var webhook = new FakeWebhookBuilder(fake).ForPayment(session.Value.ProviderPaymentId);
    var result = await processor.ProcessAsync(webhook, cancellationToken);
    return Results.StatusCode(result.Ack.StatusCode);
});

await app.RunAsync();

internal sealed class ConsumerEventHandler : IPaymentEventHandler
{
    public ValueTask<WebhookHandlingOutcome> HandleAsync(PaymentEvent paymentEvent, CancellationToken cancellationToken = default) =>
        ValueTask.FromResult(WebhookHandlingOutcome.Processed);
}
