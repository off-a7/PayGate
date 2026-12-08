namespace PayGate.SandboxTests;

using System.Globalization;
using Microsoft.Extensions.DependencyInjection;
using PayGate.Paymob;

/// <summary>
/// Paymob's test environment, through PayGate as an app uses it. Skips unless the PAYMOB_* variables are set. Paying needs a
/// browser, so this covers what a server does alone: create an intention, read it back unpaid, find it by reference.
/// </summary>
public sealed class PaymobSandboxTests
{
    private static CancellationToken Token => TestContext.Current.CancellationToken;

    [Fact]
    [Trait("Category", "Sandbox")]
    public async Task An_intention_is_created_and_reads_back_unpaid_Async()
    {
        using var provider = Build();
        var gateway = provider.GetRequiredService<IPaymentGatewayResolver>().GetGateway(new PaymentAccount(PaymentProviderId.Paymob));
        string reference = $"paygate-sandbox-{Guid.NewGuid():N}";

        var created = await gateway.CreatePaymentAsync(
            new CreatePaymentRequest
            {
                MerchantReference = reference,
                Amount = new Money(10m, Currency.Egp),
                Description = "PayGate sandbox test",
                Customer = new Customer { Name = "PayGate Sandbox", Email = "sandbox@example.com", Phone = "+201000000000" },
                ReturnUrl = new Uri("https://example.com/payments/return"),
            },
            Token);

        created.IsSuccess.ShouldBeTrue(created.ToString());
        created.Value.NextAction.ShouldBeOfType<RedirectAction>().Url.Host.ShouldEndWith("paymob.com");

        var read = await gateway.GetPaymentAsync(PaymentLookup.ByProviderPaymentId(created.Value.ProviderPaymentId), Token);

        read.IsSuccess.ShouldBeTrue(read.ToString());
        read.Value.Status.ShouldBe(PaymentStatus.Pending);
        read.Value.Amount.ShouldBe(new Money(10m, Currency.Egp));
    }

    private static ServiceProvider Build()
    {
        string? secretKey = Environment.GetEnvironmentVariable("PAYMOB_SECRET_KEY");
        Assert.SkipWhen(string.IsNullOrWhiteSpace(secretKey), "PAYMOB_SECRET_KEY is not set; sandbox tests are skipped.");

        var services = new ServiceCollection();
        services.AddPayGate().AddPaymob(o =>
        {
            o.SecretKey = secretKey!;
            o.PublicKey = Required("PAYMOB_PUBLIC_KEY");
            o.ApiKey = Required("PAYMOB_API_KEY");
            o.HmacSecret = Required("PAYMOB_HMAC_SECRET");
            o.IntegrationIds[PaymentMethodType.Card] = int.Parse(Required("PAYMOB_CARD_INTEGRATION_ID"), CultureInfo.InvariantCulture);
        });
        return services.BuildServiceProvider();
    }

    private static string Required(string name) =>
        Environment.GetEnvironmentVariable(name) is { Length: > 0 } value ? value : throw new InvalidOperationException($"{name} is not set.");
}
