namespace PayGate.Paymob.Tests;

using PayGate.Paymob.Transport;

public sealed class PaymobAuthTokenCacheTests
{
    private static CancellationToken Token => TestContext.Current.CancellationToken;

    [Fact]
    public async Task Concurrent_callers_share_one_fetch_Async()
    {
        using var cache = new PaymobAuthTokenCache(new ManualClock());
        int fetches = 0;
        var gate = new TaskCompletionSource();

        async Task<PaymentResult<string>> FetchAsync(CancellationToken ct)
        {
            Interlocked.Increment(ref fetches);
            await gate.Task.WaitAsync(ct);
            return "token-1";
        }

        var callers = Enumerable.Range(0, 8).Select(_ => cache.GetAsync("key", FetchAsync, Token)).ToList();
        gate.SetResult();
        var tokens = await Task.WhenAll(callers);

        fetches.ShouldBe(1);
        tokens.ShouldAllBe(t => t.Value == "token-1");
    }

    [Fact]
    public async Task A_token_is_renewed_before_paymob_lets_it_lapse_Async()
    {
        var clock = new ManualClock();
        using var cache = new PaymobAuthTokenCache(clock);
        int fetches = 0;
        Task<PaymentResult<string>> FetchAsync(CancellationToken ct) => Task.FromResult(PaymentResult.Success($"token-{++fetches}"));

        (await cache.GetAsync("key", FetchAsync, Token)).Value.ShouldBe("token-1");
        clock.Advance(PaymobAuthTokenCache.Lifetime - TimeSpan.FromSeconds(1));
        (await cache.GetAsync("key", FetchAsync, Token)).Value.ShouldBe("token-1");
        clock.Advance(TimeSpan.FromSeconds(1));
        (await cache.GetAsync("key", FetchAsync, Token)).Value.ShouldBe("token-2");

        PaymobAuthTokenCache.Lifetime.ShouldBeLessThan(TimeSpan.FromMinutes(60));
    }

    [Fact]
    public async Task A_failed_fetch_is_not_kept_Async()
    {
        using var cache = new PaymobAuthTokenCache(new ManualClock());
        int fetches = 0;
        Task<PaymentResult<string>> FetchAsync(CancellationToken ct) => Task.FromResult(++fetches == 1
            ? PaymentResult.Failure<string>(new PaymentError { Code = PaymentErrorCode.ProviderUnavailable, Message = "down" })
            : PaymentResult.Success("token-2"));

        (await cache.GetAsync("key", FetchAsync, Token)).IsFailure.ShouldBeTrue();
        (await cache.GetAsync("key", FetchAsync, Token)).Value.ShouldBe("token-2");
    }

    [Fact]
    public async Task A_refused_token_and_a_changed_key_get_a_new_token_Async()
    {
        using var cache = new PaymobAuthTokenCache(new ManualClock());
        int fetches = 0;
        Task<PaymentResult<string>> FetchAsync(CancellationToken ct) => Task.FromResult(PaymentResult.Success($"token-{++fetches}"));

        await cache.GetAsync("key", FetchAsync, Token);
        cache.Invalidate("not-the-current-token");
        (await cache.GetAsync("key", FetchAsync, Token)).Value.ShouldBe("token-1");

        cache.Invalidate("token-1");
        (await cache.GetAsync("key", FetchAsync, Token)).Value.ShouldBe("token-2");
        (await cache.GetAsync("rotated-key", FetchAsync, Token)).Value.ShouldBe("token-3");
    }

    private sealed class ManualClock : TimeProvider
    {
        private DateTimeOffset _now = new(2026, 11, 24, 9, 0, 0, TimeSpan.Zero);

        public override DateTimeOffset GetUtcNow() => _now;

        public void Advance(TimeSpan by) => _now += by;
    }
}
