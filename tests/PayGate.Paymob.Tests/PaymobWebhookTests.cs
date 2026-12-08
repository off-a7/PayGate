namespace PayGate.Paymob.Tests;

using System.Text;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using PayGate.Webhooks;

public sealed class PaymobWebhookTests : IDisposable
{
    private readonly PaymobHarness _harness = new();

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    public void Dispose() => _harness.Dispose();

    [Fact]
    public async Task A_paid_callback_verifies_against_its_golden_signature_and_becomes_a_payment_event_Async()
    {
        var parsed = await _harness.Verifier.VerifyAndParseAsync(Fixtures.Webhook("processed-paid"), Token);

        parsed.Kind.ShouldBe(WebhookParseKind.Verified);
        var paymentEvent = parsed.Events.ShouldHaveSingleItem();
        paymentEvent.Type.ShouldBe(PaymentEventType.PaymentSucceeded);
        paymentEvent.Status.ShouldBe(PaymentStatus.Succeeded);
        paymentEvent.ProviderPaymentId.ShouldBe("217503754");
        paymentEvent.ProviderTransactionId.ShouldBe("192036465");
        paymentEvent.MerchantReference.ShouldBe("ORD-42-R1");
        paymentEvent.Amount.ShouldBe(new Money(100m, Currency.Egp));
        paymentEvent.RefundAmount.ShouldBeNull();
        paymentEvent.RawStatus.ShouldBe("success");
        // created_at is Cairo local time: 11:00 in Cairo is 09:00 UTC.
        paymentEvent.OccurredAt.ShouldBe(new DateTimeOffset(2026, 11, 24, 9, 0, 31, 582, 913, TimeSpan.Zero));
        paymentEvent.OccurredAtIsReceiptTime.ShouldBeFalse();
        paymentEvent.Metadata.ShouldBe(new Dictionary<string, string> { ["orderId"] = "42" });
        paymentEvent.RawPayload.ShouldBeNull();
    }

    [Fact]
    public async Task A_null_signed_value_is_signed_as_the_empty_string_Async()
    {
        // PROVISIONAL (P5a-02): pins PayGate's reading until a sandbox recording confirms it.
        var parsed = await _harness.Verifier.VerifyAndParseAsync(Fixtures.Webhook("processed-wallet-null-pan"), Token);

        parsed.Kind.ShouldBe(WebhookParseKind.Verified);
    }

    [Theory]
    [InlineData("processed-declined", PaymentEventType.PaymentFailed, PaymentStatus.Failed)]
    [InlineData("processed-pending-kiosk", PaymentEventType.PaymentPending, PaymentStatus.Pending)]
    [InlineData("processed-void-child", PaymentEventType.PaymentCanceled, PaymentStatus.Canceled)]
    [InlineData("processed-refund-child", PaymentEventType.RefundSucceeded, PaymentStatus.PartiallyRefunded)]
    public async Task Each_callback_maps_to_its_event_Async(string fixture, PaymentEventType type, PaymentStatus status)
    {
        var parsed = await _harness.Verifier.VerifyAndParseAsync(Fixtures.Webhook(fixture), Token);

        var paymentEvent = parsed.Events.ShouldHaveSingleItem();
        paymentEvent.Type.ShouldBe(type);
        paymentEvent.Status.ShouldBe(status);
        paymentEvent.ProviderPaymentId.ShouldBe("217503754");
    }

    [Fact]
    public async Task A_refund_child_carries_this_refund_amount_Async()
    {
        var paymentEvent = (await _harness.Verifier.VerifyAndParseAsync(Fixtures.Webhook("processed-refund-child"), Token)).Events.Single();

        paymentEvent.RefundAmount.ShouldBe(new Money(25m, Currency.Egp));
        paymentEvent.Amount.ShouldBeNull();
        paymentEvent.RawStatus.ShouldBe("refund/success");
    }

    [Theory]
    [InlineData("amount_cents", "20000")]
    [InlineData("success", "false")]
    [InlineData("is_voided", "true")]
    [InlineData("order.id", "1")]
    [InlineData("source_data.pan", "0000")]
    [InlineData("created_at", "2027-01-01T00:00:00.000000")]
    public async Task A_changed_signed_field_is_rejected_Async(string field, string value)
    {
        var webhook = Fixtures.Webhook("processed-paid", obj =>
        {
            var target = obj;
            string[] parts = field.Split('.');
            foreach (string part in parts[..^1])
            {
                target = target[part]!.AsObject();
            }

            target[parts[^1]] = System.Text.Json.Nodes.JsonValue.Create(value);
        }, resign: false);

        var parsed = await _harness.Verifier.VerifyAndParseAsync(webhook, Token);

        parsed.Kind.ShouldBe(WebhookParseKind.InvalidSignature);
        parsed.Events.ShouldBeEmpty();
    }

    [Fact]
    public async Task Fields_paymob_does_not_sign_can_change_without_breaking_the_signature_Async()
    {
        // This is why AddPaymob confirms each callback with Paymob: is_refund, is_void and the reference are not signed.
        var webhook = Fixtures.Webhook("processed-paid", obj => obj["order"]!["merchant_order_id"] = "ORD-OTHER", resign: false);

        var parsed = await _harness.Verifier.VerifyAndParseAsync(webhook, Token);

        parsed.Kind.ShouldBe(WebhookParseKind.Verified);
    }

    [Fact]
    public async Task A_callback_without_hmac_is_rejected_Async()
    {
        var parsed = await _harness.Verifier.VerifyAndParseAsync(Fixtures.Webhook(Fixtures.WebhookBody("processed-paid"), null), Token);

        parsed.Kind.ShouldBe(WebhookParseKind.InvalidSignature);
    }

    [Fact]
    public async Task A_callback_missing_a_signed_field_is_rejected_Async()
    {
        var webhook = Fixtures.Webhook("processed-paid", obj => obj.Remove("owner"));

        var parsed = await _harness.Verifier.VerifyAndParseAsync(webhook, Token);

        parsed.Kind.ShouldBe(WebhookParseKind.InvalidSignature);
        parsed.Reason.ShouldBe("The callback has no owner, which Paymob signs.");
    }

    [Fact]
    public async Task Another_secret_does_not_verify_Async()
    {
        using var harness = new PaymobHarness(o => o.HmacSecret = "another-secret");

        var parsed = await harness.Verifier.VerifyAndParseAsync(Fixtures.Webhook("processed-paid"), Token);

        parsed.Kind.ShouldBe(WebhookParseKind.InvalidSignature);
    }

    [Fact]
    public async Task An_uppercase_signature_verifies_Async()
    {
        string hmac = Fixtures.Load("webhooks/processed-paid.json")["query"]!["hmac"]!.GetValue<string>().ToUpperInvariant();

        var parsed = await _harness.Verifier.VerifyAndParseAsync(Fixtures.Webhook(Fixtures.WebhookBody("processed-paid"), hmac), Token);

        parsed.Kind.ShouldBe(WebhookParseKind.Verified);
    }

    [Fact]
    public async Task A_token_callback_is_acknowledged_and_ignored_Async()
    {
        var parsed = await _harness.Verifier.VerifyAndParseAsync(Fixtures.Webhook("token"), Token);

        parsed.Kind.ShouldBe(WebhookParseKind.Ignored);
    }

    [Fact]
    public async Task A_body_that_is_not_json_is_malformed_Async()
    {
        var webhook = Fixtures.Webhook("processed-paid") with { Body = Encoding.UTF8.GetBytes("hmac=abc") };

        var parsed = await _harness.Verifier.VerifyAndParseAsync(webhook, Token);

        parsed.Kind.ShouldBe(WebhookParseKind.Malformed);
    }

    [Fact]
    public async Task The_response_callback_verifies_with_its_flat_field_names_Async()
    {
        var parsed = await _harness.Verifier.VerifyAndParseAsync(Fixtures.ResponseCallback(Fixtures.ReturnQuery("response-paid")), Token);

        parsed.Kind.ShouldBe(WebhookParseKind.Verified);
        var paymentEvent = parsed.Events.ShouldHaveSingleItem();
        paymentEvent.ProviderPaymentId.ShouldBe("217503754");
        paymentEvent.MerchantReference.ShouldBe("ORD-42-R1");
        paymentEvent.Type.ShouldBe(PaymentEventType.PaymentSucceeded);
    }

    [Fact]
    public async Task The_same_transaction_keeps_its_event_id_across_both_callbacks_Async()
    {
        var processed = await _harness.Verifier.VerifyAndParseAsync(Fixtures.Webhook("processed-paid"), Token);
        var response = await _harness.Verifier.VerifyAndParseAsync(Fixtures.ResponseCallback(Fixtures.ReturnQuery("response-paid")), Token);
        var refund = await _harness.Verifier.VerifyAndParseAsync(Fixtures.Webhook("processed-refund-child"), Token);

        processed.Events.Single().EventId.ShouldBe(response.Events.Single().EventId);
        processed.Events.Single().EventId.ShouldStartWith("paymob_evt_");
        refund.Events.Single().EventId.ShouldNotBe(processed.Events.Single().EventId);
    }

    [Fact]
    public void AddPaymob_confirms_callbacks_with_paymob()
    {
        var options = _harness.Provider.GetRequiredService<IOptionsMonitor<WebhookOptions>>().Get("paymob");

        options.ConfirmWithProvider.ShouldBeTrue();
    }
}
