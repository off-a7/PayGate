namespace PayGate.Paymob.Tests;

using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using PayGate.Paymob.Transport;

public sealed class AddPaymobTests
{
    [Fact]
    public void Valid_settings_pass_startup_validation()
    {
        using var provider = Build(o => Fill(o));

        Should.NotThrow(() => provider.GetRequiredService<IStartupValidator>().Validate());
    }

    [Fact]
    public void Missing_keys_and_integrations_stop_the_app_from_starting_and_name_the_account()
    {
        using var provider = Build(_ => { });

        var error = Should.Throw<OptionsValidationException>(() => provider.GetRequiredService<IStartupValidator>().Validate());

        error.Message.ShouldContain("Paymob account 'paymob': SecretKey is required.");
        error.Message.ShouldContain("PublicKey is required.");
        error.Message.ShouldContain("ApiKey is required.");
        error.Message.ShouldContain("HmacSecret is required.");
        error.Message.ShouldContain("IntegrationIds needs at least one payment method");
    }

    [Fact]
    public void Live_keys_in_the_sandbox_stop_the_app_from_starting()
    {
        using var provider = Build(o =>
        {
            Fill(o);
            o.SecretKey = "egy_sk_live_abc";
        });

        Should.Throw<OptionsValidationException>(() => provider.GetRequiredService<IStartupValidator>().Validate())
            .Message.ShouldContain("SecretKey is a live key, but Environment is Sandbox");
    }

    [Fact]
    public void Test_keys_in_live_stop_the_app_from_starting()
    {
        using var provider = Build(o =>
        {
            Fill(o);
            o.Environment = PaymentEnvironment.Live;
        });

        string message = Should.Throw<OptionsValidationException>(() => provider.GetRequiredService<IStartupValidator>().Validate()).Message;
        message.ShouldContain("SecretKey is a test key, but Environment is Live");
        message.ShouldContain("PublicKey is a test key");
    }

    [Theory]
    [InlineData(PaymentMethodType.Other, 1, "not a payment method")]
    [InlineData(PaymentMethodType.Card, 0, "must be a positive integration id")]
    public void Bad_integration_ids_stop_the_app_from_starting(PaymentMethodType method, int id, string message)
    {
        using var provider = Build(o =>
        {
            Fill(o);
            o.IntegrationIds[method] = id;
        });

        Should.Throw<OptionsValidationException>(() => provider.GetRequiredService<IStartupValidator>().Validate()).Message.ShouldContain(message);
    }

    [Fact]
    public void A_paymob_host_override_must_use_https()
    {
        using var provider = Build(o =>
        {
            Fill(o);
            o.BaseUrlOverride = new Uri("http://accept.paymob.com/");
        });

        Should.Throw<OptionsValidationException>(() => provider.GetRequiredService<IStartupValidator>().Validate())
            .Message.ShouldContain("must use https");
    }

    [Fact]
    public void ToString_redacts_every_secret()
    {
        var options = new PaymobAccountOptions();
        Fill(options);

        string text = options.ToString();

        text.ShouldNotContain(PaymobHarness.SecretKey);
        text.ShouldNotContain(PaymobHarness.PublicKey);
        text.ShouldNotContain(PaymobHarness.ApiKey);
        text.ShouldNotContain(Fixtures.HmacSecret);
        text.ShouldContain("IntegrationIds = [Card: 4123456]");
        text.ShouldContain("Region = Egypt");
    }

    [Theory]
    [InlineData(PaymobRegion.Egypt, "https://accept.paymob.com/")]
    [InlineData(PaymobRegion.SaudiArabia, "https://ksa.paymob.com/")]
    [InlineData(PaymobRegion.UnitedArabEmirates, "https://uae.paymob.com/")]
    [InlineData(PaymobRegion.Oman, "https://oman.paymob.com/")]
    public void Each_region_has_its_host(PaymobRegion region, string host) =>
        PaymobAccountOptions.GetBaseUrl(region).AbsoluteUri.ShouldBe(host);

    [Fact]
    public void Two_merchants_are_two_accounts_with_their_own_settings_and_clients()
    {
        var services = new ServiceCollection();
        services.AddPayGate()
            .AddPaymob(o => Fill(o))
            .AddPaymob(o =>
            {
                Fill(o);
                o.IntegrationIds[PaymentMethodType.Card] = 999;
            }, "secondary");
        using var provider = services.BuildServiceProvider();

        var options = provider.GetRequiredService<IOptionsMonitor<PaymobAccountOptions>>();
        options.Get("paymob").IntegrationIds[PaymentMethodType.Card].ShouldBe(PaymobHarness.CardIntegration);
        options.Get("paymob:secondary").IntegrationIds[PaymentMethodType.Card].ShouldBe(999);
        provider.GetRequiredKeyedService<PaymobApiClient>("paymob:secondary").Account.ShouldBe(
            new PaymentAccount(PaymentProviderId.Paymob, "secondary"));
        provider.GetRequiredService<IPaymentGatewayResolver>().GetGateway(new PaymentAccount(PaymentProviderId.Paymob, "secondary"))
            .TryGetFeature<IPaymentCancelFeature>(out _).ShouldBeTrue();
    }

    private static ServiceProvider Build(Action<PaymobAccountOptions> configure)
    {
        var services = new ServiceCollection();
        services.AddPayGate().AddPaymob(configure);
        return services.BuildServiceProvider();
    }

    private static void Fill(PaymobAccountOptions options)
    {
        options.SecretKey = PaymobHarness.SecretKey;
        options.PublicKey = PaymobHarness.PublicKey;
        options.ApiKey = PaymobHarness.ApiKey;
        options.HmacSecret = Fixtures.HmacSecret;
        options.IntegrationIds[PaymentMethodType.Card] = PaymobHarness.CardIntegration;
    }
}
