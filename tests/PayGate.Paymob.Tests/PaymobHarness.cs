namespace PayGate.Paymob.Tests;

using System.Collections.Concurrent;
using System.Net;
using System.Text;
using Microsoft.Extensions.DependencyInjection;
using PayGate.Paymob.Transport;
using PayGate.Webhooks;

/// <summary>An app with one Paymob account, registered for real, whose HTTP client talks to a recording handler or a given stand-in.</summary>
internal sealed class PaymobHarness : IDisposable
{
    public const string SecretKey = "egy_sk_test_fixture0000000000000000";
    public const string PublicKey = "egy_pk_test_fixture0000000000000000";
    public const string ApiKey = "api-key-value";
    public const int CardIntegration = 4123456;
    public const int WalletIntegration = 4123457;

    public PaymobHarness(
        Action<PaymobAccountOptions>? configure = null,
        Action<IServiceCollection>? services = null,
        HttpMessageHandler? paymob = null,
        TimeProvider? timeProvider = null)
    {
        var collection = new ServiceCollection();
        collection.AddLogging();
        if (timeProvider is not null)
        {
            collection.AddSingleton(timeProvider);
        }

        var builder = collection.AddPayGate().AddPaymob(options =>
        {
            options.SecretKey = SecretKey;
            options.PublicKey = PublicKey;
            options.ApiKey = ApiKey;
            options.HmacSecret = Fixtures.HmacSecret;
            options.IntegrationIds[PaymentMethodType.Card] = CardIntegration;
            options.IntegrationIds[PaymentMethodType.Wallet] = WalletIntegration;
            configure?.Invoke(options);
        });
        builder.ConfigureHttpClient(Account, client => client.ConfigurePrimaryHttpMessageHandler(() => paymob ?? Handler));
        builder.ConfigureHttpOptions(Account, o =>
        {
            o.ReadAttemptTimeout = TimeSpan.FromMilliseconds(300);
            o.WriteAttemptTimeout = TimeSpan.FromMilliseconds(300);
            o.TotalTimeout = TimeSpan.FromSeconds(5);
            o.RetryBaseDelay = TimeSpan.FromMilliseconds(1);
        });
        services?.Invoke(collection);
        Provider = collection.BuildServiceProvider();
    }

    public static PaymentAccount Account { get; } = new(PaymentProviderId.Paymob);

    public RecordingHandler Handler { get; } = new();

    public ServiceProvider Provider { get; }

    public PaymobApiClient Client => Provider.GetRequiredKeyedService<PaymobApiClient>(Account.ToString());

    /// <summary>The gateway an app resolves, wrapped in PayGate's instrumentation.</summary>
    public IPaymentGateway Gateway => Provider.GetRequiredService<IPaymentGatewayResolver>().GetGateway(Account);

    public IWebhookVerifier Verifier => Provider.GetServices<IWebhookVerifier>().Single(v => v.Provider == PaymentProviderId.Paymob);

    public IPaymentReturnParser ReturnParser => Provider.GetServices<IPaymentReturnParser>().Single(v => v.Provider == PaymentProviderId.Paymob);

    /// <summary>The requests that went to a path, oldest first.</summary>
    public List<RecordedRequest> To(string path) => [.. Handler.Requests.Where(r => r.Uri.AbsolutePath.TrimEnd('/') == "/" + path.Trim('/'))];

    public static CreatePaymentRequest Request() => new()
    {
        MerchantReference = "ORD-42-R1",
        Amount = new Money(100m, Currency.Egp),
        Description = "Order 42",
        Customer = new Customer { Reference = "cust-1", Name = "Mona Adel Hassan", Email = "mona@example.com", Phone = "+201001234567" },
        LineItems = [new LineItem { Name = "Mug", UnitPrice = new Money(50m, Currency.Egp), Quantity = 2 }],
        ReturnUrl = new Uri("https://shop.example/payments/return"),
        NotificationUrl = new Uri("https://shop.example/webhooks/paymob"),
        Metadata = new Dictionary<string, string> { ["orderId"] = "42" },
    };

    public void Dispose() => Provider.Dispose();
}

/// <summary>A request as the network would have seen it.</summary>
internal sealed record RecordedRequest(HttpMethod Method, Uri Uri, IReadOnlyDictionary<string, string> Headers, string? Body);

/// <summary>Records every request and plays back scripted answers in order, repeating the last one.</summary>
internal sealed class RecordingHandler : HttpMessageHandler
{
    private readonly Queue<Func<CancellationToken, Task<HttpResponseMessage>>> _steps = new();
    private Func<CancellationToken, Task<HttpResponseMessage>> _last = _ => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK));

    public ConcurrentQueue<RecordedRequest> Requests { get; } = new();

    public RecordingHandler Respond(int status, string body) => Then(_ => Task.FromResult(new HttpResponseMessage((HttpStatusCode)status)
    {
        Content = new StringContent(body, Encoding.UTF8, "application/json"),
    }));

    public RecordingHandler RespondWithFixture(string name) => Respond(Fixtures.ApiStatus(name), Fixtures.ApiResponse(name));

    public RecordingHandler Hang() => Then(async cancellationToken =>
    {
        await Task.Delay(Timeout.Infinite, cancellationToken);
        throw new InvalidOperationException("Unreachable.");
    });

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        var headers = request.Headers
            .Concat(request.Content?.Headers ?? Enumerable.Empty<KeyValuePair<string, IEnumerable<string>>>())
            .ToDictionary(h => h.Key, h => string.Join(", ", h.Value), StringComparer.OrdinalIgnoreCase);
        string? body = request.Content is null ? null : await request.Content.ReadAsStringAsync(cancellationToken);
        Requests.Enqueue(new RecordedRequest(request.Method, request.RequestUri!, headers, body));

        var step = _steps.Count > 0 ? _steps.Dequeue() : _last;
        _last = step;
        return await step(cancellationToken);
    }

    private RecordingHandler Then(Func<CancellationToken, Task<HttpResponseMessage>> step)
    {
        _steps.Enqueue(step);
        return this;
    }
}
