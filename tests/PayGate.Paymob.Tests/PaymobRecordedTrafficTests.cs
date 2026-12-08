namespace PayGate.Paymob.Tests;

using PayGate.Webhooks;

/// <summary>
/// Traffic recorded in Paymob's Egyptian sandbox on 2026-12-08: a card payment, its callbacks, a lookup and a void. The
/// account details are replaced and the callbacks re-signed with the fixture key (tests/fixtures/paymob/README.md). The
/// original signatures were checked against Paymob's own HMAC before that, with the same scheme PayGate uses.
/// </summary>
public sealed class PaymobRecordedTrafficTests : IDisposable
{
    private readonly PaymobHarness _harness = new();

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    public void Dispose() => _harness.Dispose();

    [Fact]
    public async Task The_recorded_paid_callback_becomes_a_payment_event_Async()
    {
        var parsed = await _harness.Verifier.VerifyAndParseAsync(Fixtures.Webhook("recorded-processed-paid"), Token);

        parsed.Kind.ShouldBe(WebhookParseKind.Verified);
        var paymentEvent = parsed.Events.ShouldHaveSingleItem();
        paymentEvent.Type.ShouldBe(PaymentEventType.PaymentSucceeded);
        paymentEvent.Status.ShouldBe(PaymentStatus.Succeeded);
        paymentEvent.ProviderPaymentId.ShouldBe("673427365");
        paymentEvent.ProviderTransactionId.ShouldBe("591215458");
        paymentEvent.MerchantReference.ShouldBe("PG-VOID-1796762881");
        paymentEvent.Amount.ShouldBe(new Money(10m, Currency.Egp));

        // Received at 21:32:31 UTC; Paymob wrote created_at as 23:32:14.247910, Cairo time.
        paymentEvent.OccurredAt.ShouldBe(new DateTimeOffset(2026, 12, 8, 21, 32, 14, 247, 910, TimeSpan.Zero));
        paymentEvent.Metadata!["orderId"].ShouldBe("void-check");
    }

    [Fact]
    public async Task A_void_arrives_as_the_payment_transaction_marked_voided_Async()
    {
        // Paymob sent the payment's own transaction again with is_voided = true, not a child transaction.
        var parsed = await _harness.Verifier.VerifyAndParseAsync(Fixtures.Webhook("recorded-processed-voided"), Token);

        var paymentEvent = parsed.Events.ShouldHaveSingleItem();
        paymentEvent.Type.ShouldBe(PaymentEventType.PaymentCanceled);
        paymentEvent.Status.ShouldBe(PaymentStatus.Canceled);
        paymentEvent.ProviderTransactionId.ShouldBe("591215458");
        paymentEvent.RawStatus.ShouldBe("success+is_voided");
    }

    [Fact]
    public async Task The_paid_and_voided_callbacks_are_different_events_Async()
    {
        var paid = await _harness.Verifier.VerifyAndParseAsync(Fixtures.Webhook("recorded-processed-paid"), Token);
        var voided = await _harness.Verifier.VerifyAndParseAsync(Fixtures.Webhook("recorded-processed-voided"), Token);

        voided.Events[0].EventId.ShouldNotBe(paid.Events[0].EventId);
    }

    [Fact]
    public async Task The_recorded_response_callback_verifies_and_is_the_same_event_as_the_processed_one_Async()
    {
        var query = Fixtures.ReturnQuery("recorded-response-paid");
        var returned = await _harness.ReturnParser.ParseAsync(Fixtures.Return(query), Token);
        returned.Verification.ShouldBe(ReturnCallbackVerification.Valid);
        returned.ProviderPaymentId.ShouldBe("673427365");
        returned.MerchantReference.ShouldBe("PG-VOID-1796762881");
        returned.IndicatedStatus.ShouldBe(PaymentStatus.Succeeded);

        var processed = await _harness.Verifier.VerifyAndParseAsync(Fixtures.Webhook("recorded-processed-paid"), Token);
        var response = await _harness.Verifier.VerifyAndParseAsync(Fixtures.ResponseCallback(query), Token);
        response.Events.ShouldHaveSingleItem().EventId.ShouldBe(processed.Events[0].EventId);
    }

    [Fact]
    public async Task The_recorded_inquiry_reads_as_a_paid_card_payment_Async()
    {
        _harness.Handler.RespondWithFixture("auth-token").RespondWithFixture("recorded-inquiry-paid");

        var details = (await _harness.Gateway.GetPaymentAsync(PaymentLookup.ByProviderPaymentId("673422396"), Token)).Value;

        details.Status.ShouldBe(PaymentStatus.Succeeded);
        details.MerchantReference.ShouldBe("PG-HMAC-1796762398");
        details.Amount.ShouldBe(new Money(10m, Currency.Egp));
        details.PaymentMethod.ShouldBe(new PaymentMethodInfo { Type = PaymentMethodType.Card, Brand = "MasterCard", Last4 = "2346" });
        details.CreatedAt.ShouldBe(new DateTimeOffset(2026, 12, 8, 20, 43, 17, 800, 956, TimeSpan.Zero));
        var data = details.GetProviderData<PaymobPaymentData>()!;
        data.TransactionId.ShouldBe(591189694);
        data.ResponseCode.ShouldBe("APPROVED");
        data.Is3DSecure.ShouldBe(true);
    }
}
