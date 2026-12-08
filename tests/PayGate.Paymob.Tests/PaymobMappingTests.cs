namespace PayGate.Paymob.Tests;

public sealed class PaymobMappingTests
{
    // success, pending, is_auth, captured, is_voided, is_refunded, error_occured, refunded cents (of 10000) → status, raw
    [Theory]
    [InlineData(true, false, false, false, false, false, false, 0, PaymentStatus.Succeeded, "success")]
    [InlineData(false, false, false, false, false, false, false, 0, PaymentStatus.Failed, "none")]
    [InlineData(false, false, false, false, false, false, true, 0, PaymentStatus.Failed, "error_occured")]
    [InlineData(false, true, false, false, false, false, false, 0, PaymentStatus.Pending, "pending")]
    [InlineData(true, false, true, false, false, false, false, 0, PaymentStatus.Authorized, "success+is_auth")]
    [InlineData(true, false, true, true, false, false, false, 0, PaymentStatus.Succeeded, "success+is_auth+is_captured")]
    [InlineData(true, false, false, false, true, false, false, 0, PaymentStatus.Canceled, "success+is_voided")]
    [InlineData(true, false, false, false, false, true, false, 2500, PaymentStatus.PartiallyRefunded, "success+is_refunded")]
    [InlineData(true, false, false, false, false, true, false, 10000, PaymentStatus.Refunded, "success+is_refunded")]
    [InlineData(true, true, false, false, false, false, false, 0, PaymentStatus.Unknown, "success+pending")]
    [InlineData(true, false, false, false, false, false, true, 0, PaymentStatus.Unknown, "success+error_occured")]
    public void Flags_map_to_one_status(
        bool success, bool pending, bool isAuth, bool captured, bool voided, bool refunded, bool error, long refundedCents, PaymentStatus status, string raw)
    {
        var flags = new PaymobFlags(success, pending, isAuth, captured, voided, refunded, error, 10000, refundedCents);

        PaymobMapping.Status(flags).ShouldBe(status);
        PaymobMapping.RawStatus(flags).ShouldBe(raw);
    }

    [Theory]
    [InlineData("card", PaymentMethodType.Card)]
    [InlineData("wallet", PaymentMethodType.Wallet)]
    [InlineData("aman", PaymentMethodType.CashReference)]
    [InlineData("valu", PaymentMethodType.Bnpl)]
    [InlineData("something_new", PaymentMethodType.Other)]
    [InlineData(null, PaymentMethodType.Other)]
    public void Source_types_map_to_methods(string? sourceType, PaymentMethodType method) =>
        PaymobMapping.Method(sourceType).ShouldBe(method);

    [Fact]
    public void Kiosk_and_bnpl_payments_are_not_refundable()
    {
        PaymobMapping.IsRefundable(PaymentMethodType.CashReference).ShouldBeFalse();
        PaymobMapping.IsRefundable(PaymentMethodType.Bnpl).ShouldBeFalse();
        PaymobMapping.IsRefundable(PaymentMethodType.Card).ShouldBeTrue();
    }

    [Theory]
    // Recorded 2026-12-08: a transaction created at 21:32:14 UTC said created_at 23:32:14.247910 (Cairo, UTC+2 in winter).
    [InlineData("2026-12-08T23:32:14.247910", PaymobRegion.Egypt, "2026-12-08T21:32:14.2479100+00:00")]
    // Egypt keeps summer time (UTC+3) from late April to late October.
    [InlineData("2026-07-01T12:00:00", PaymobRegion.Egypt, "2026-07-01T09:00:00.0000000+00:00")]
    [InlineData("2026-12-08T12:00:00", PaymobRegion.SaudiArabia, "2026-12-08T09:00:00.0000000+00:00")]
    [InlineData("2026-12-08T12:00:00", PaymobRegion.UnitedArabEmirates, "2026-12-08T08:00:00.0000000+00:00")]
    // An explicit offset wins over the region.
    [InlineData("2026-12-08T12:00:00Z", PaymobRegion.Egypt, "2026-12-08T12:00:00.0000000+00:00")]
    [InlineData("2026-12-08T12:00:00+04:00", PaymobRegion.Egypt, "2026-12-08T08:00:00.0000000+00:00")]
    public void Times_without_an_offset_are_the_regions_local_time(string raw, PaymobRegion region, string expected) =>
        PaymobMapping.Time(raw, region)!.Value.ToUniversalTime().ToString("o", System.Globalization.CultureInfo.InvariantCulture).ShouldBe(expected);

    [Fact]
    public void An_unreadable_time_is_null() => PaymobMapping.Time("yesterday", PaymobRegion.Egypt).ShouldBeNull();
}
