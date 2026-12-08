namespace PayGate.Paymob.Tests;

using PayGate.Webhooks;

public sealed class PaymobReturnTests : IDisposable
{
    private readonly PaymobHarness _harness = new();

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    public void Dispose() => _harness.Dispose();

    [Fact]
    public async Task A_signed_return_says_which_order_and_what_it_claims_Async()
    {
        var result = await _harness.ReturnParser.ParseAsync(Fixtures.Return(Fixtures.ReturnQuery("response-paid")), Token);

        result.Verification.ShouldBe(ReturnCallbackVerification.Valid);
        result.ProviderPaymentId.ShouldBe("217503754");
        result.MerchantReference.ShouldBe("ORD-42-R1");
        result.IndicatedStatus.ShouldBe(PaymentStatus.Succeeded);
    }

    [Fact]
    public async Task A_declined_return_indicates_failed_Async()
    {
        var result = await _harness.ReturnParser.ParseAsync(Fixtures.Return(Fixtures.ReturnQuery("response-declined")), Token);

        result.Verification.ShouldBe(ReturnCallbackVerification.Valid);
        result.IndicatedStatus.ShouldBe(PaymentStatus.Failed);
    }

    [Theory]
    [InlineData("success", "true")]
    [InlineData("order", "1")]
    public async Task A_tampered_return_claims_nothing_Async(string field, string value)
    {
        var query = Fixtures.ReturnQuery("response-declined");
        query[field] = value;

        var result = await _harness.ReturnParser.ParseAsync(Fixtures.Return(query), Token);

        result.Verification.ShouldBe(ReturnCallbackVerification.Invalid);
        result.IndicatedStatus.ShouldBeNull();
        result.ProviderPaymentId.ShouldBeNull();
    }

    [Fact]
    public async Task A_return_without_hmac_is_invalid_Async()
    {
        var query = Fixtures.ReturnQuery("response-paid");
        query.Remove("hmac");

        var result = await _harness.ReturnParser.ParseAsync(Fixtures.Return(query), Token);

        result.Verification.ShouldBe(ReturnCallbackVerification.Invalid);
    }
}
