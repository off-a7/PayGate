namespace PayGate.Paymob.Tests;

using System.Text.Json.Nodes;
using Microsoft.Extensions.DependencyInjection;

public sealed class PaymobGatewayTests : IDisposable
{
    private static readonly DateTimeOffset _now = new(2026, 11, 24, 9, 0, 0, TimeSpan.Zero);
    private readonly PaymobHarness _harness = new(timeProvider: new FixedTimeProvider(_now));

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    public void Dispose() => _harness.Dispose();

    [Fact]
    public async Task Create_sends_an_intention_with_the_secret_key_and_returns_unified_checkout_Async()
    {
        _harness.Handler.RespondWithFixture("intention-created");

        var result = await _harness.Gateway.CreatePaymentAsync(PaymobHarness.Request(), Token);

        result.IsSuccess.ShouldBeTrue(result.ToString());
        result.Value.ProviderPaymentId.ShouldBe("217503754");
        result.Value.Status.ShouldBe(PaymentStatus.Pending);
        result.Value.ExpiresAt.ShouldBe(_now.AddMinutes(30));
        result.Value.NextAction.ShouldBeOfType<RedirectAction>().Url.AbsoluteUri.ShouldBe(
            "https://accept.paymob.com/unifiedcheckout/?publicKey=egy_pk_test_fixture0000000000000000&clientSecret=egy_csk_test_4c1f2a3b4c5d6e7f8a9b0c1d2e3f4a5b");

        var sent = _harness.Handler.Requests.ShouldHaveSingleItem();
        sent.Method.ShouldBe(HttpMethod.Post);
        sent.Uri.AbsoluteUri.ShouldBe("https://accept.paymob.com/v1/intention/");
        sent.Headers["Authorization"].ShouldBe($"Token {PaymobHarness.SecretKey}");
        sent.Headers.ShouldNotContainKey("Idempotency-Key");

        var body = JsonNode.Parse(sent.Body!)!;
        body["amount"]!.GetValue<long>().ShouldBe(10000);
        body["currency"]!.GetValue<string>().ShouldBe("EGP");
        body["payment_methods"]!.AsArray().Select(n => n!.GetValue<int>()).ShouldBe([PaymobHarness.CardIntegration, PaymobHarness.WalletIntegration]);
        body["special_reference"]!.GetValue<string>().ShouldBe("ORD-42-R1");
        body["expiration"]!.GetValue<int>().ShouldBe(1800);
        body["notification_url"]!.GetValue<string>().ShouldBe("https://shop.example/webhooks/paymob");
        body["redirection_url"]!.GetValue<string>().ShouldBe("https://shop.example/payments/return");
        body["extras"]!["orderId"]!.GetValue<string>().ShouldBe("42");

        var item = body["items"]!.AsArray().ShouldHaveSingleItem()!;
        item["name"]!.GetValue<string>().ShouldBe("Mug");
        item["amount"]!.GetValue<long>().ShouldBe(5000);
        item["quantity"]!.GetValue<int>().ShouldBe(2);

        var billing = body["billing_data"]!;
        billing["first_name"]!.GetValue<string>().ShouldBe("Mona");
        billing["last_name"]!.GetValue<string>().ShouldBe("Adel Hassan");
        billing["email"]!.GetValue<string>().ShouldBe("mona@example.com");
        billing["phone_number"]!.GetValue<string>().ShouldBe("+201001234567");
        billing["city"]!.GetValue<string>().ShouldBe("NA");
    }

    [Fact]
    public async Task Create_for_the_client_sdk_returns_the_client_secret_and_public_key_Async()
    {
        _harness.Handler.RespondWithFixture("intention-created");

        var result = await _harness.Gateway.CreatePaymentAsync(
            PaymobHarness.Request() with { ProviderOptions = new PaymobPaymentOptions { UseClientSdk = true } },
            Token);

        var action = result.Value.NextAction.ShouldBeOfType<ClientSdkAction>();
        action.ClientSecret.ShouldBe("egy_csk_test_4c1f2a3b4c5d6e7f8a9b0c1d2e3f4a5b");
        action.PublicKey.ShouldBe(PaymobHarness.PublicKey);
    }

    [Theory]
    [InlineData("name", "Customer.Name")]
    [InlineData("email", "Customer.Email")]
    [InlineData("phone", "Customer.Phone")]
    public async Task A_customer_without_name_email_or_phone_is_refused_before_paymob_is_called_Async(string missing, string field)
    {
        var customer = PaymobHarness.Request().Customer!;
        customer = missing switch
        {
            "name" => customer with { Name = null },
            "email" => customer with { Email = " " },
            _ => customer with { Phone = null },
        };

        var result = await _harness.Gateway.CreatePaymentAsync(PaymobHarness.Request() with { Customer = customer }, Token);

        result.Error!.Code.ShouldBe(PaymentErrorCode.Validation);
        result.Error!.Message.ShouldContain(field);
        _harness.Handler.Requests.ShouldBeEmpty();
    }

    [Fact]
    public async Task Line_items_that_do_not_add_up_to_the_amount_are_refused_Async()
    {
        var request = PaymobHarness.Request() with { LineItems = [new LineItem { Name = "Mug", UnitPrice = new Money(40m, Currency.Egp), Quantity = 2 }] };

        var result = await _harness.Gateway.CreatePaymentAsync(request, Token);

        result.Error!.Code.ShouldBe(PaymentErrorCode.Validation);
        result.Error!.Message.ShouldContain("add up to");
        _harness.Handler.Requests.ShouldBeEmpty();
    }

    [Fact]
    public async Task A_request_without_line_items_sends_one_for_the_whole_amount_Async()
    {
        _harness.Handler.RespondWithFixture("intention-created");

        await _harness.Gateway.CreatePaymentAsync(PaymobHarness.Request() with { LineItems = [] }, Token);

        var item = JsonNode.Parse(_harness.Handler.Requests.Single().Body!)!["items"]!.AsArray().ShouldHaveSingleItem()!;
        item["name"]!.GetValue<string>().ShouldBe("Order 42");
        item["amount"]!.GetValue<long>().ShouldBe(10000);
        item["quantity"]!.GetValue<int>().ShouldBe(1);
    }

    [Fact]
    public async Task Requested_methods_send_their_integration_ids_only_Async()
    {
        _harness.Handler.RespondWithFixture("intention-created");

        await _harness.Gateway.CreatePaymentAsync(
            PaymobHarness.Request() with { AllowedPaymentMethods = new HashSet<PaymentMethodType> { PaymentMethodType.Wallet } },
            Token);

        JsonNode.Parse(_harness.Handler.Requests.Single().Body!)!["payment_methods"]!.AsArray()
            .Select(n => n!.GetValue<int>()).ShouldBe([PaymobHarness.WalletIntegration]);
    }

    [Fact]
    public async Task A_method_the_account_has_no_integration_for_is_not_supported_Async()
    {
        var result = await _harness.Gateway.CreatePaymentAsync(
            PaymobHarness.Request() with { AllowedPaymentMethods = new HashSet<PaymentMethodType> { PaymentMethodType.Card, PaymentMethodType.CashReference } },
            Token);

        result.Error!.Code.ShouldBe(PaymentErrorCode.NotSupported);
        result.Error!.Message.ShouldContain("CashReference");
        _harness.Handler.Requests.ShouldBeEmpty();
    }

    [Fact]
    public async Task Exact_integration_ids_in_the_provider_options_win_Async()
    {
        _harness.Handler.RespondWithFixture("intention-created");

        await _harness.Gateway.CreatePaymentAsync(
            PaymobHarness.Request() with { ProviderOptions = new PaymobPaymentOptions { IntegrationIds = [777] } },
            Token);

        JsonNode.Parse(_harness.Handler.Requests.Single().Body!)!["payment_methods"]!.AsArray()
            .Select(n => n!.GetValue<int>()).ShouldBe([777]);
    }

    [Fact]
    public async Task A_field_error_from_paymob_names_the_field_Async()
    {
        _harness.Handler.RespondWithFixture("intention-missing-phone");

        var result = await _harness.Gateway.CreatePaymentAsync(PaymobHarness.Request(), Token);

        result.Error!.Code.ShouldBe(PaymentErrorCode.Validation);
        result.Error!.ProviderMessage.ShouldBe("billing_data.phone_number: This field is required.");
    }

    [Fact]
    public async Task An_integration_paymob_rejects_points_at_the_integration_ids_Async()
    {
        _harness.Handler.RespondWithFixture("intention-bad-integration");

        var result = await _harness.Gateway.CreatePaymentAsync(PaymobHarness.Request(), Token);

        result.Error!.Code.ShouldBe(PaymentErrorCode.Validation);
        result.Error!.Message.ShouldContain("Check IntegrationIds");
    }

    [Fact]
    public async Task Refused_keys_are_an_authentication_error_Async()
    {
        _harness.Handler.RespondWithFixture("intention-unauthorized");

        var result = await _harness.Gateway.CreatePaymentAsync(PaymobHarness.Request(), Token);

        result.Error!.Code.ShouldBe(PaymentErrorCode.Authentication);
    }

    [Fact]
    public async Task A_create_that_times_out_is_outcome_unknown_and_is_not_retried_Async()
    {
        _harness.Handler.Hang();

        var result = await _harness.Gateway.CreatePaymentAsync(PaymobHarness.Request(), Token);

        result.Error!.Code.ShouldBe(PaymentErrorCode.OutcomeUnknown);
        _harness.Handler.Requests.Count.ShouldBe(1);
    }

    [Fact]
    public async Task A_lookup_gets_a_token_then_asks_paymob_about_the_order_Async()
    {
        _harness.Handler.RespondWithFixture("auth-token").RespondWithFixture("inquiry-paid");

        var result = await _harness.Gateway.GetPaymentAsync(PaymentLookup.ByProviderPaymentId("217503754"), Token);

        var details = result.Value;
        details.ProviderPaymentId.ShouldBe("217503754");
        details.ProviderTransactionId.ShouldBe("192036465");
        details.MerchantReference.ShouldBe("ORD-42-R1");
        details.Status.ShouldBe(PaymentStatus.Succeeded);
        details.RawStatus.ShouldBe("success");
        details.Amount.ShouldBe(new Money(100m, Currency.Egp));
        details.RefundedAmount.IsZero.ShouldBeTrue();
        details.PaymentMethod.ShouldBe(new PaymentMethodInfo { Type = PaymentMethodType.Card, Brand = "MasterCard", Last4 = "2346" });
        var data = details.GetProviderData<PaymobPaymentData>()!;
        data.OrderId.ShouldBe(217503754);
        data.TransactionId.ShouldBe(192036465);
        data.ResponseCode.ShouldBe("APPROVED");

        var (auth, inquiry) = (_harness.To("api/auth/tokens").Single(), _harness.To("api/ecommerce/orders/transaction_inquiry").Single());
        JsonNode.Parse(auth.Body!)!["api_key"]!.GetValue<string>().ShouldBe(PaymobHarness.ApiKey);
        auth.Headers.ShouldNotContainKey("Authorization");
        inquiry.Headers["Authorization"].ShouldBe("Bearer ZXlKaGJHY2lPaUpJVXpVeE1pSXNJbl.fixture-token");
        JsonNode.Parse(inquiry.Body!)!["order_id"]!.GetValue<long>().ShouldBe(217503754);

        // Both are POSTs that change nothing, so PayGate's pipeline may treat them as reads.
        inquiry.Headers.ShouldContainKey("Idempotency-Key");
    }

    [Fact]
    public async Task The_token_is_reused_until_it_is_due_for_renewal_Async()
    {
        _harness.Handler.RespondWithFixture("auth-token").RespondWithFixture("inquiry-paid");

        await _harness.Gateway.GetPaymentAsync(PaymentLookup.ByProviderPaymentId("217503754"), Token);
        await _harness.Gateway.GetPaymentAsync(PaymentLookup.ByProviderPaymentId("217503754"), Token);

        _harness.To("api/auth/tokens").Count.ShouldBe(1);
        _harness.To("api/ecommerce/orders/transaction_inquiry").Count.ShouldBe(2);
    }

    [Fact]
    public async Task A_refused_token_is_renewed_once_and_the_call_sent_again_Async()
    {
        _harness.Handler
            .RespondWithFixture("auth-token")
            .Respond(401, """{"detail":"Invalid token."}""")
            .RespondWithFixture("auth-token")
            .RespondWithFixture("inquiry-paid");

        var result = await _harness.Gateway.GetPaymentAsync(PaymentLookup.ByProviderPaymentId("217503754"), Token);

        result.IsSuccess.ShouldBeTrue(result.ToString());
        _harness.To("api/auth/tokens").Count.ShouldBe(2);
    }

    [Fact]
    public async Task A_refused_api_key_is_an_authentication_error_Async()
    {
        _harness.Handler.RespondWithFixture("auth-refused");

        var result = await _harness.Gateway.GetPaymentAsync(PaymentLookup.ByProviderPaymentId("217503754"), Token);

        result.Error!.Code.ShouldBe(PaymentErrorCode.Authentication);
        result.Error!.Message.ShouldContain("ApiKey");
    }

    [Fact]
    public async Task A_refund_as_the_latest_transaction_is_followed_to_its_payment_Async()
    {
        _harness.Handler.RespondWithFixture("auth-token").RespondWithFixture("inquiry-refund-child").RespondWithFixture("transaction-partially-refunded");

        var details = (await _harness.Gateway.GetPaymentAsync(PaymentLookup.ByProviderPaymentId("217503754"), Token)).Value;

        details.Status.ShouldBe(PaymentStatus.PartiallyRefunded);
        details.RefundedAmount.ShouldBe(new Money(25m, Currency.Egp));
        details.ProviderTransactionId.ShouldBe("192036465");
        _harness.Handler.Requests.Last().Uri.AbsolutePath.ShouldBe("/api/acceptance/transactions/192036465");
    }

    [Fact]
    public async Task An_order_no_one_has_paid_reads_as_pending_Async()
    {
        _harness.Handler.RespondWithFixture("auth-token").RespondWithFixture("inquiry-not-found").RespondWithFixture("order-unpaid");

        var details = (await _harness.Gateway.GetPaymentAsync(PaymentLookup.ByProviderPaymentId("217503754"), Token)).Value;

        details.Status.ShouldBe(PaymentStatus.Pending);
        details.RawStatus.ShouldBe("UNPAID");
        details.Amount.ShouldBe(new Money(100m, Currency.Egp));
        details.MerchantReference.ShouldBe("ORD-42-R1");
    }

    [Fact]
    public async Task A_declined_payment_reports_why_Async()
    {
        _harness.Handler.RespondWithFixture("auth-token").RespondWithFixture("inquiry-declined");

        var details = (await _harness.Gateway.GetPaymentAsync(PaymentLookup.ByProviderPaymentId("217503754"), Token)).Value;

        details.Status.ShouldBe(PaymentStatus.Failed);
        details.RawStatus.ShouldBe("none");
        details.Failure.ShouldBe(new PaymentFailureReason { Code = PaymentErrorCode.Declined, ProviderCode = "DECLINED", Message = "Do not honour" });
    }

    [Fact]
    public async Task A_lookup_by_merchant_reference_asks_by_merchant_order_id_Async()
    {
        _harness.Handler.RespondWithFixture("auth-token").RespondWithFixture("inquiry-paid");

        var details = (await _harness.Gateway.GetPaymentAsync(PaymentLookup.ByMerchantReference("ORD-42-R1"), Token)).Value;

        details.ProviderPaymentId.ShouldBe("217503754");
        JsonNode.Parse(_harness.To("api/ecommerce/orders/transaction_inquiry").Single().Body!)!["merchant_order_id"]!.GetValue<string>().ShouldBe("ORD-42-R1");
    }

    [Fact]
    public async Task A_reference_with_no_transaction_is_not_found_Async()
    {
        _harness.Handler.RespondWithFixture("auth-token").RespondWithFixture("inquiry-not-found");

        var result = await _harness.Gateway.GetPaymentAsync(PaymentLookup.ByMerchantReference("ORD-42-R1"), Token);

        result.Error!.Code.ShouldBe(PaymentErrorCode.NotFound);
    }

    [Fact]
    public async Task A_provider_payment_id_that_is_not_an_order_id_is_not_found_without_calling_paymob_Async()
    {
        var result = await _harness.Gateway.GetPaymentAsync(PaymentLookup.ByProviderPaymentId("pi_test_123"), Token);

        result.Error!.Code.ShouldBe(PaymentErrorCode.NotFound);
        _harness.Handler.Requests.ShouldBeEmpty();
    }

    [Fact]
    public async Task A_refund_is_confirmed_by_reading_the_payment_again_Async()
    {
        _harness.Handler
            .RespondWithFixture("auth-token")
            .RespondWithFixture("inquiry-paid")
            .RespondWithFixture("refund-succeeded")
            .RespondWithFixture("inquiry-refund-child")
            .RespondWithFixture("transaction-partially-refunded");

        var result = await _harness.Gateway.RefundAsync(
            new RefundRequest { ProviderPaymentId = "217503754", Amount = new Money(25m, Currency.Egp) },
            Token);

        result.Value.Status.ShouldBe(RefundStatus.Succeeded);
        result.Value.Amount.ShouldBe(new Money(25m, Currency.Egp));
        result.Value.ProviderRefundId.ShouldBe("192037001");

        var refund = _harness.To("api/acceptance/void_refund/refund").Single();
        refund.Headers.ShouldNotContainKey("Idempotency-Key");
        var body = JsonNode.Parse(refund.Body!)!;
        body["transaction_id"]!.GetValue<long>().ShouldBe(192036465);
        body["amount_cents"]!.GetValue<long>().ShouldBe(2500);
    }

    [Fact]
    public async Task A_refund_paymob_accepted_but_does_not_show_yet_is_pending_Async()
    {
        _harness.Handler
            .RespondWithFixture("auth-token")
            .RespondWithFixture("inquiry-paid")
            .RespondWithFixture("refund-succeeded")
            .RespondWithFixture("inquiry-paid");

        var result = await _harness.Gateway.RefundAsync(new RefundRequest { ProviderPaymentId = "217503754" }, Token);

        result.Value.Status.ShouldBe(RefundStatus.Pending);
        result.Value.Amount.ShouldBe(new Money(100m, Currency.Egp));
    }

    [Fact]
    public async Task A_refund_of_more_than_is_left_is_refused_before_paymob_is_asked_to_refund_Async()
    {
        _harness.Handler.RespondWithFixture("auth-token").RespondWithFixture("inquiry-paid");

        var result = await _harness.Gateway.RefundAsync(
            new RefundRequest { ProviderPaymentId = "217503754", Amount = new Money(150m, Currency.Egp) },
            Token);

        result.Error!.Code.ShouldBe(PaymentErrorCode.Validation);
        _harness.To("api/acceptance/void_refund/refund").ShouldBeEmpty();
    }

    [Fact]
    public async Task A_kiosk_payment_cannot_be_refunded_Async()
    {
        _harness.Handler
            .RespondWithFixture("auth-token")
            .Respond(200, Fixtures.Transaction("inquiry-paid", t => t["source_data"]!["type"] = "aman"));

        var result = await _harness.Gateway.RefundAsync(new RefundRequest { ProviderPaymentId = "217503754" }, Token);

        result.Error!.Code.ShouldBe(PaymentErrorCode.NotSupported);
    }

    [Fact]
    public async Task A_refund_paymob_refuses_is_a_validation_error_Async()
    {
        _harness.Handler.RespondWithFixture("auth-token").RespondWithFixture("inquiry-paid").RespondWithFixture("refund-refused");

        var result = await _harness.Gateway.RefundAsync(new RefundRequest { ProviderPaymentId = "217503754" }, Token);

        result.Error!.Code.ShouldBe(PaymentErrorCode.Validation);
        result.Error!.ProviderMessage.ShouldBe("Refund amount exceeds the transaction amount");
    }

    [Fact]
    public async Task A_refund_that_times_out_is_outcome_unknown_and_is_not_retried_Async()
    {
        _harness.Handler.RespondWithFixture("auth-token").RespondWithFixture("inquiry-paid").Hang();

        var result = await _harness.Gateway.RefundAsync(new RefundRequest { ProviderPaymentId = "217503754" }, Token);

        result.Error!.Code.ShouldBe(PaymentErrorCode.OutcomeUnknown);
        _harness.To("api/acceptance/void_refund/refund").Count.ShouldBe(1);
    }

    [Fact]
    public async Task A_refund_for_another_transaction_is_refused_Async()
    {
        _harness.Handler.RespondWithFixture("auth-token").RespondWithFixture("inquiry-paid");

        var result = await _harness.Gateway.RefundAsync(
            new RefundRequest { ProviderPaymentId = "217503754", ProviderTransactionId = "1" },
            Token);

        result.Error!.Code.ShouldBe(PaymentErrorCode.Validation);
    }

    [Fact]
    public async Task A_void_is_confirmed_by_reading_the_payment_again_Async()
    {
        _harness.Handler
            .RespondWithFixture("auth-token")
            .RespondWithFixture("inquiry-paid")
            .RespondWithFixture("void-succeeded")
            .RespondWithFixture("void-succeeded")
            .RespondWithFixture("transaction-voided");

        _harness.Gateway.TryGetFeature<IPaymentCancelFeature>(out var cancel).ShouldBeTrue();
        var result = await cancel!.CancelAsync(new PaymentCancelRequest { ProviderPaymentId = "217503754" }, Token);

        result.Value.Status.ShouldBe(PaymentStatus.Canceled);
        JsonNode.Parse(_harness.To("api/acceptance/void_refund/void").Single().Body!)!["transaction_id"]!.GetValue<long>().ShouldBe(192036465);
    }

    [Fact]
    public async Task An_unpaid_order_cannot_be_voided_Async()
    {
        _harness.Handler.RespondWithFixture("auth-token").RespondWithFixture("inquiry-not-found");

        _harness.Gateway.TryGetFeature<IPaymentCancelFeature>(out var cancel).ShouldBeTrue();
        var result = await cancel!.CancelAsync(new PaymentCancelRequest { ProviderPaymentId = "217503754" }, Token);

        result.Error!.Code.ShouldBe(PaymentErrorCode.Validation);
        _harness.To("api/acceptance/void_refund/void").ShouldBeEmpty();
    }

    [Fact]
    public async Task Another_region_calls_its_own_host_Async()
    {
        using var harness = new PaymobHarness(o =>
        {
            o.Region = PaymobRegion.SaudiArabia;
            o.SecretKey = "sau_sk_test_fixture";
            o.PublicKey = "sau_pk_test_fixture";
        });
        harness.Handler.RespondWithFixture("intention-created");

        await harness.Gateway.CreatePaymentAsync(PaymobHarness.Request(), Token);

        harness.Handler.Requests.Single().Uri.Host.ShouldBe("ksa.paymob.com");
    }

    [Fact]
    public async Task Settings_that_became_unusable_fail_before_anything_is_sent_Async()
    {
        var unusable = new PaymobAccountOptions { SecretKey = PaymobHarness.SecretKey, PublicKey = PaymobHarness.PublicKey };
        using var harness = new PaymobHarness(services: s => s.AddSingleton<IPaymentCredentialsProvider<PaymobAccountOptions>>(new StaticCredentials(unusable)));

        var result = await harness.Gateway.GetPaymentAsync(PaymentLookup.ByProviderPaymentId("217503754"), Token);

        result.Error!.Code.ShouldBe(PaymentErrorCode.Configuration);
        harness.Handler.Requests.ShouldBeEmpty();
        result.Error!.Message.ShouldNotContain(PaymobHarness.SecretKey);
    }

    [Fact]
    public void Capabilities_say_what_paymob_supports()
    {
        var capabilities = _harness.Gateway.Capabilities;

        capabilities.SupportedNextActions.ShouldBe([NextActionKind.Redirect, NextActionKind.ClientSdk], ignoreOrder: true);
        capabilities.LookupByMerchantReference.ShouldBeTrue();
        capabilities.IdempotentWrites.ShouldBeFalse();
        capabilities.PartialRefund.ShouldBeTrue();
        capabilities.MultipleRefunds.ShouldBeTrue();
    }

    private sealed class StaticCredentials(PaymobAccountOptions options) : IPaymentCredentialsProvider<PaymobAccountOptions>
    {
        public ValueTask<PaymobAccountOptions> GetCredentialsAsync(PaymentAccount account, CancellationToken cancellationToken = default) =>
            ValueTask.FromResult(options);
    }
}
