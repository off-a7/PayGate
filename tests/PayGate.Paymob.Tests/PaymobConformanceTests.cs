namespace PayGate.Paymob.Tests;

using PayGate.Conformance;
using PayGate.Testing;
using PayGate.Webhooks;

/// <summary>Runs the conformance suite against the Paymob package, registered as an app registers it, on an in-memory Paymob.</summary>
public sealed class PaymobConformanceTests : PaymentGatewayConformanceTests, IDisposable
{
    private readonly InMemoryPaymob _paymob = new();
    private readonly PaymobHarness _harness;

    public PaymobConformanceTests()
    {
        _harness = new PaymobHarness(paymob: _paymob);
        Verifier = _harness.Verifier;
    }

    protected override IPaymentGateway Gateway => _harness.Gateway;

    protected override IWebhookVerifier Verifier { get; }

    protected override IReadOnlyList<string?> WriteAttemptKeys => _paymob.WriteAttempts;

    public void Dispose() => _harness.Dispose();

    /// <summary>Paymob refuses a payment without the customer's name, email and phone.</summary>
    protected override CreatePaymentRequest Complete(CreatePaymentRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);
        return request with { Customer = new Customer { Name = "Conformance Customer", Email = "customer@example.com", Phone = "+201001234567" } };
    }

    /// <summary>Paymob has no status field: a status it doesn't map is a contradiction in its flags, reported by name.</summary>
    protected override string ExpectedRawStatus(string rawStatus) => "success+pending";

    protected override Task MakePaidAsync(PaymentSession session)
    {
        ArgumentNullException.ThrowIfNull(session);
        _paymob.Pay(long.Parse(session.ProviderPaymentId, System.Globalization.CultureInfo.InvariantCulture));
        return Task.CompletedTask;
    }

    protected override Task MakeStatusUnknownAsync(PaymentSession session, string rawStatus)
    {
        ArgumentNullException.ThrowIfNull(session);
        _paymob.ReportContradiction(long.Parse(session.ProviderPaymentId, System.Globalization.CultureInfo.InvariantCulture));
        return Task.CompletedTask;
    }

    protected override Task TimeOutNextWriteAsync()
    {
        _paymob.HangNextWrite();
        return Task.CompletedTask;
    }

    protected override Task<WebhookRequest> SignedWebhookAsync(PaymentSession session)
    {
        ArgumentNullException.ThrowIfNull(session);
        return Task.FromResult(_paymob.PaidWebhook(long.Parse(session.ProviderPaymentId, System.Globalization.CultureInfo.InvariantCulture), Fixtures.HmacSecret));
    }

    /// <summary>Paymob signs the transaction's fields, not the body: change a signed amount and keep the hmac.</summary>
    protected override WebhookRequest Tamper(WebhookRequest webhook) => PaymobCallbackBuilder.Tampered(webhook);
}
