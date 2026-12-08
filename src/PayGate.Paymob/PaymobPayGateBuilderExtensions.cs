namespace PayGate.Paymob;

using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using PayGate.Paymob.Transport;
using PayGate.Paymob.Webhooks;

/// <summary>Registers Paymob accounts.</summary>
public static class PaymobPayGateBuilderExtensions
{
    /// <summary>
    /// Registers a Paymob account as <c>paymob</c>, or <c>paymob:name</c>, with its payment gateway, callback verifier and
    /// return parser. Its settings are validated when the app starts: the keys and at least one integration id must be set,
    /// and test or live keys must match the environment. Resolve the gateway with <see cref="IPaymentGatewayResolver"/>; it
    /// also offers <see cref="IPaymentCancelFeature"/> to void a payment.
    /// </summary>
    /// <remarks>
    /// The account's callbacks are confirmed with Paymob before the app sees them (<see cref="PayGate.Webhooks.WebhookOptions.ConfirmWithProvider"/>),
    /// because Paymob does not sign whether a child transaction is a refund or a void. Turn it off with a later
    /// <c>ConfigureWebhooks(account, o =&gt; o.ConfirmWithProvider = false)</c> only if the app re-reads each payment itself.
    /// </remarks>
    /// <param name="builder">The builder.</param>
    /// <param name="configure">
    /// Sets the account, for example <c>o =&gt; configuration.GetSection("Payments:Paymob").Bind(o)</c>. Keep the keys in user
    /// secrets, environment variables or a key vault.
    /// </param>
    /// <param name="accountName">The account name, for a second Paymob merchant.</param>
    /// <returns>The builder.</returns>
    /// <example>
    /// <code>
    /// builder.Services.AddPayGate()
    ///     .AddPaymob(o =&gt; builder.Configuration.GetSection("Payments:Paymob").Bind(o));
    /// </code>
    /// </example>
    public static PayGateBuilder AddPaymob(
        this PayGateBuilder builder,
        Action<PaymobAccountOptions> configure,
        string accountName = PaymentAccount.DefaultName)
    {
        ArgumentNullException.ThrowIfNull(builder);
        ArgumentNullException.ThrowIfNull(configure);

        var account = new PaymentAccount(PaymentProviderId.Paymob, accountName);
        string key = account.ToString();

        builder.AddAccountOptions(account, configure);
        builder.Services.TryAddEnumerable(ServiceDescriptor.Singleton<IValidateOptions<PaymobAccountOptions>, PaymobAccountOptionsValidator>());
        builder.AddProviderHttpClient(account);

        // One per account: it holds the account's auth token, which every gateway resolved for the account shares.
        builder.Services.AddKeyedSingleton(key, (services, _) => new PaymobApiClient(
            account,
            services.GetRequiredService<IHttpClientFactory>(),
            services.GetRequiredService<IPaymentCredentialsProvider<PaymobAccountOptions>>(),
            services.GetRequiredService<TimeProvider>()));

        // A child transaction's kind (refund or void) is unsigned, so the status an app acts on is read back from Paymob. That
        // read also gives a refund's running total. A later ConfigureWebhooks call can turn it off.
        builder.ConfigureWebhooks(account, o => o.ConfirmWithProvider = true);

        // Paymob takes the default acknowledgement: 200 for every callback PayGate accepted.
        return builder
            .AddGateway(account, services => new PaymobPaymentGateway(
                services.GetRequiredKeyedService<PaymobApiClient>(key),
                services.GetRequiredService<IPaymentCredentialsProvider<PaymobAccountOptions>>(),
                services.GetRequiredService<TimeProvider>(),
                services.GetService<ILogger<PaymobPaymentGateway>>() ?? NullLogger<PaymobPaymentGateway>.Instance))
            .AddWebhookVerifier<PaymobWebhookVerifier>()
            .AddReturnParser<PaymobReturnParser>();
    }
}
