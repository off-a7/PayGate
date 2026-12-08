namespace PayGate.Sample.WebApi.Tests;

using System.Net;
using System.Net.Http.Json;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using PayGate.Paymob;
using PayGate.Sample.WebApi.Payments;

/// <summary>The sample switched to Paymob by configuration alone, as its README describes. Nothing here reaches Paymob.</summary>
public sealed class SamplePaymobTests : IAsyncDisposable
{
    private readonly SampleApp _app = new();
    private readonly WebApplicationFactory<Program> _paymob;

    public SamplePaymobTests()
    {
        _paymob = _app.WithWebHostBuilder(builder =>
        {
            builder.UseSetting("Payments:Account", "paymob");
            builder.UseSetting("Payments:Paymob:SecretKey", "egy_sk_test_sample");
            builder.UseSetting("Payments:Paymob:PublicKey", "egy_pk_test_sample");
            builder.UseSetting("Payments:Paymob:ApiKey", "api-key");
            builder.UseSetting("Payments:Paymob:HmacSecret", "hmac-secret");
            builder.UseSetting("Payments:Paymob:IntegrationIds:Card", "4123456");
            builder.UseSetting("Payments:Paymob:IntegrationIds:Wallet", "4123457");
        });
    }

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    public async ValueTask DisposeAsync()
    {
        await _paymob.DisposeAsync();
        await _app.DisposeAsync();
    }

    [Fact]
    public void Integration_ids_bind_from_configuration_by_method_name()
    {
        var options = _paymob.Services.GetRequiredService<IOptionsMonitor<PaymobAccountOptions>>().Get("paymob");

        options.IntegrationIds.ShouldBe(new Dictionary<PaymentMethodType, int>
        {
            [PaymentMethodType.Card] = 4123456,
            [PaymentMethodType.Wallet] = 4123457,
        }, ignoreOrder: true);
        options.Region.ShouldBe(PaymobRegion.Egypt);
    }

    [Fact]
    public async Task A_checkout_without_the_customer_paymob_needs_is_a_400_that_says_what_is_missing_Async()
    {
        using var client = _paymob.CreateClient(new WebApplicationFactoryClientOptions { AllowAutoRedirect = false });
        using var created = await client.PostAsJsonAsync("/orders", new CreateOrderRequest("Manga box set", 1000m), SampleApp.Json, Token);
        var order = (await created.Content.ReadFromJsonAsync<OrderResponse>(SampleApp.Json, Token))!;

        using var response = await client.PostAsJsonAsync(
            $"/orders/{order.Id}/checkout",
            new CheckoutRequest(null, new CheckoutCustomer("Mona Adel", "mona@example.com", null)),
            SampleApp.Json,
            Token);

        response.StatusCode.ShouldBe(HttpStatusCode.BadRequest);
        var problem = (await response.Content.ReadFromJsonAsync<ProblemDetails>(SampleApp.Json, Token))!;
        problem.Detail.ShouldNotBeNull().ShouldContain("Customer.Phone");
    }
}
