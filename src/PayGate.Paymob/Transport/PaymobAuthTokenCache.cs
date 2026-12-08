namespace PayGate.Paymob.Transport;

/// <summary>
/// Keeps one account's Paymob auth token in memory. Paymob's tokens last an hour; this one is renewed after
/// <see cref="Lifetime"/>, so a call never starts with a token about to lapse. Concurrent callers that find no usable token
/// share one fetch. The token is never persisted or logged.
/// </summary>
internal sealed class PaymobAuthTokenCache(TimeProvider timeProvider) : IDisposable
{
    /// <summary>How long a token is used. Paymob's last 60 minutes.</summary>
    internal static readonly TimeSpan Lifetime = TimeSpan.FromMinutes(50);

    private readonly SemaphoreSlim _gate = new(1, 1);
    private Entry? _current;

    /// <summary>Returns the cached token for this API key, or fetches one.</summary>
    /// <param name="apiKey">The API key the token must belong to. A changed key (rotated settings) gets a new token.</param>
    /// <param name="fetch">Gets a new token from Paymob.</param>
    /// <param name="cancellationToken">Cancels the wait and the fetch.</param>
    /// <returns>The token, or the fetch's error.</returns>
    public async Task<PaymentResult<string>> GetAsync(
        string apiKey,
        Func<CancellationToken, Task<PaymentResult<string>>> fetch,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(fetch);
        if (Usable(apiKey) is { } token)
        {
            return token;
        }

        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            // Another caller may have fetched one while this one waited.
            if (Usable(apiKey) is { } fetchedMeanwhile)
            {
                return fetchedMeanwhile;
            }

            var fetched = await fetch(cancellationToken).ConfigureAwait(false);
            if (fetched.IsSuccess)
            {
                Volatile.Write(ref _current, new Entry(fetched.Value, apiKey, timeProvider.GetUtcNow() + Lifetime));
            }

            return fetched;
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>Drops a token Paymob refused, unless a newer one already replaced it.</summary>
    /// <param name="token">The refused token.</param>
    public void Invalidate(string token) =>
        Interlocked.CompareExchange(ref _current, null, Volatile.Read(ref _current) is { } entry && entry.Token == token ? entry : null);

    public void Dispose() => _gate.Dispose();

    private string? Usable(string apiKey) =>
        Volatile.Read(ref _current) is { } entry && entry.ApiKey == apiKey && entry.ExpiresAt > timeProvider.GetUtcNow()
            ? entry.Token
            : null;

    /// <summary>A class, not a record, so no generated <c>ToString</c> can print the token or key.</summary>
    private sealed class Entry(string token, string apiKey, DateTimeOffset expiresAt)
    {
        public string Token { get; } = token;

        public string ApiKey { get; } = apiKey;

        public DateTimeOffset ExpiresAt { get; } = expiresAt;
    }
}
