namespace PayGate.Paymob.Tests;

using PayGate.Testing;
using PayGate.Webhooks;

/// <summary>PayGate.Testing's Paymob builder, checked against the real verifier and return parser.</summary>
public sealed class PaymobCallbackBuilderTests : IDisposable
{
    private static readonly Money _amount = new(100m, Currency.Egp);
    private readonly PaymobHarness _harness = new();
    private readonly PaymobCallbackBuilder _builder = new(Fixtures.HmacSecret, timeProvider: new FixedTimeProvider(new DateTimeOffset(2026, 11, 24, 9, 0, 0, TimeSpan.Zero)));

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    public void Dispose() => _harness.Dispose();

    [Fact]
    public async Task Each_shortcut_builds_a_callback_the_verifier_accepts_as_what_it_says_Async()
    {
        var cases = new (WebhookRequest Webhook, PaymentEventType Type)[]
        {
            (_builder.Paid(217503754, "ORD-1", _amount), PaymentEventType.PaymentSucceeded),
            (_builder.Declined(217503754, "ORD-1", _amount), PaymentEventType.PaymentFailed),
            (_builder.Pending(217503754, "ORD-1", _amount), PaymentEventType.PaymentPending),
            (_builder.Refunded(217503754, "ORD-1", new Money(25m, Currency.Egp)), PaymentEventType.RefundSucceeded),
            (_builder.Voided(217503754, "ORD-1", _amount), PaymentEventType.PaymentCanceled),
        };

        foreach (var (webhook, type) in cases)
        {
            var parsed = await _harness.Verifier.VerifyAndParseAsync(webhook, Token);

            parsed.Kind.ShouldBe(WebhookParseKind.Verified, type.ToString());
            var paymentEvent = parsed.Events.Single();
            paymentEvent.Type.ShouldBe(type);
            paymentEvent.ProviderPaymentId.ShouldBe("217503754");
            paymentEvent.MerchantReference.ShouldBe("ORD-1");
        }
    }

    [Fact]
    public async Task Building_the_same_callback_twice_gives_the_same_event_id_Async()
    {
        var first = await _harness.Verifier.VerifyAndParseAsync(_builder.Paid(217503754, "ORD-1", _amount), Token);
        var again = await _harness.Verifier.VerifyAndParseAsync(_builder.Paid(217503754, "ORD-1", _amount), Token);

        first.Events.Single().EventId.ShouldBe(again.Events.Single().EventId);
    }

    [Fact]
    public async Task A_tampered_callback_is_rejected_Async()
    {
        var parsed = await _harness.Verifier.VerifyAndParseAsync(PaymobCallbackBuilder.Tampered(_builder.Paid(217503754, "ORD-1", _amount)), Token);

        parsed.Kind.ShouldBe(WebhookParseKind.InvalidSignature);
    }

    [Fact]
    public async Task A_wallet_callback_with_no_card_number_verifies_Async()
    {
        var webhook = _builder.Build(new PaymobTransactionCallback
        {
            OrderId = 217503754,
            MerchantReference = "ORD-1",
            Amount = _amount,
            SourceType = "wallet",
            SourceSubType = "wallet",
            Pan = null,
        });

        var parsed = await _harness.Verifier.VerifyAndParseAsync(webhook, Token);

        parsed.Kind.ShouldBe(WebhookParseKind.Verified);
    }

    [Fact]
    public async Task The_return_and_the_response_callback_verify_Async()
    {
        var callback = new PaymobTransactionCallback { OrderId = 217503754, MerchantReference = "ORD-1", Amount = _amount, Success = false };

        var returned = await _harness.ReturnParser.ParseAsync(_builder.Return(callback), Token);
        var response = await _harness.Verifier.VerifyAndParseAsync(_builder.ResponseCallback(callback), Token);

        returned.Verification.ShouldBe(ReturnCallbackVerification.Valid);
        returned.IndicatedStatus.ShouldBe(PaymentStatus.Failed);
        response.Events.Single().Type.ShouldBe(PaymentEventType.PaymentFailed);
    }

    [Fact]
    public async Task Metadata_comes_back_on_the_event_Async()
    {
        var webhook = _builder.Build(new PaymobTransactionCallback
        {
            OrderId = 217503754,
            MerchantReference = "ORD-1",
            Amount = _amount,
            Metadata = new Dictionary<string, string> { ["orderId"] = "1" },
        });

        var parsed = await _harness.Verifier.VerifyAndParseAsync(webhook, Token);

        parsed.Events.Single().Metadata["orderId"].ShouldBe("1");
    }
}
