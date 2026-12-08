namespace PayGate.Paymob.Transport;

using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Text.Json;
using System.Text.Json.Serialization.Metadata;
using PayGate.Providers;

/// <summary>How a Paymob call authenticates.</summary>
internal enum PaymobAuth
{
    /// <summary>No credentials: the token request itself, which carries the API key in its body.</summary>
    None,

    /// <summary><c>Authorization: Token {secret key}</c>: the Intention API.</summary>
    SecretKey,

    /// <summary><c>Authorization: Bearer {auth token}</c>: inquiry, transactions, refund and void.</summary>
    Bearer,
}

/// <summary>
/// Sends requests for one Paymob account through its PayGate HTTP client (no write retries, redacted logging, timeouts), adds
/// Paymob's credentials and reads the JSON. It never logs or keeps a body: Paymob echoes billing data and payment keys.
/// </summary>
internal sealed class PaymobApiClient(
    PaymentAccount account,
    IHttpClientFactory httpClientFactory,
    IPaymentCredentialsProvider<PaymobAccountOptions> credentials,
    TimeProvider timeProvider) : IDisposable
{
    private const string _tokenPath = "api/auth/tokens";

    private readonly PaymobAuthTokenCache _tokens = new(timeProvider);

    public PaymentAccount Account { get; } = account;

    /// <summary>Sends a call and reads Paymob's answer.</summary>
    /// <param name="auth">How the call authenticates.</param>
    /// <param name="method">The HTTP method.</param>
    /// <param name="path">The path, relative to the host, such as <c>v1/intention/</c>.</param>
    /// <param name="body">The request body, or <see langword="null"/>.</param>
    /// <param name="bodyType">The body's JSON metadata; required with a body.</param>
    /// <param name="responseType">The 2xx body's JSON metadata.</param>
    /// <param name="changesNothing">
    /// Whether the call only reads, although Paymob makes it a POST (inquiry, token). PayGate's pipeline then treats it as a
    /// read: it may be retried, and a timeout is <see cref="PaymentErrorCode.ProviderUnavailable"/>, not
    /// <see cref="PaymentErrorCode.OutcomeUnknown"/>.
    /// </param>
    /// <param name="cancellationToken">Cancels the call.</param>
    /// <returns>
    /// Paymob's answer for every 2xx and 4xx (other than 408 and 429), with the body read; otherwise the transport error from
    /// <see cref="PaymentHttp.SendAsync"/>, or a <see cref="PaymentErrorCode.Configuration"/> error before anything is sent.
    /// </returns>
    public async Task<PaymentResult<PaymobResponse<TResponse>>> SendAsync<TRequest, TResponse>(
        PaymobAuth auth,
        HttpMethod method,
        string path,
        TRequest? body,
        JsonTypeInfo<TRequest>? bodyType,
        JsonTypeInfo<TResponse> responseType,
        bool changesNothing,
        CancellationToken cancellationToken)
        where TRequest : class
        where TResponse : class
    {
        ArgumentNullException.ThrowIfNull(responseType);

        var options = await credentials.GetCredentialsAsync(Account, cancellationToken).ConfigureAwait(false);
        var problems = PaymobAccountOptionsValidator.Check(options);
        if (problems.Count > 0)
        {
            return PaymentResult.Failure<PaymobResponse<TResponse>>(new PaymentError
            {
                Code = PaymentErrorCode.Configuration,
                Message = $"The Paymob account '{Account}' is not usable: {string.Join(" ", problems)}",
            });
        }

        if (auth != PaymobAuth.Bearer)
        {
            string? key = auth == PaymobAuth.SecretKey ? options.SecretKey : null;
            return await SendOnceAsync(options, key is null ? null : $"Token {key}", method, path, body, bodyType, responseType, changesNothing, cancellationToken)
                .ConfigureAwait(false);
        }

        var token = await TokenAsync(options, cancellationToken).ConfigureAwait(false);
        if (token.IsFailure)
        {
            return PaymentResult.Failure<PaymobResponse<TResponse>>(token.Error);
        }

        var sent = await SendOnceAsync(options, $"Bearer {token.Value}", method, path, body, bodyType, responseType, changesNothing, cancellationToken)
            .ConfigureAwait(false);
        if (sent.IsFailure || sent.Value.StatusCode != HttpStatusCode.Unauthorized)
        {
            return sent;
        }

        // A refused token (revoked, or the clock drifted) did nothing at Paymob, so even a write is safe to send again once.
        _tokens.Invalidate(token.Value);
        token = await TokenAsync(options, cancellationToken).ConfigureAwait(false);
        return token.IsFailure
            ? PaymentResult.Failure<PaymobResponse<TResponse>>(token.Error)
            : await SendOnceAsync(options, $"Bearer {token.Value}", method, path, body, bodyType, responseType, changesNothing, cancellationToken)
                .ConfigureAwait(false);
    }

    public void Dispose() => _tokens.Dispose();

    private Task<PaymentResult<string>> TokenAsync(PaymobAccountOptions options, CancellationToken cancellationToken) =>
        _tokens.GetAsync(options.ApiKey, ct => FetchTokenAsync(options, ct), cancellationToken);

    private async Task<PaymentResult<string>> FetchTokenAsync(PaymobAccountOptions options, CancellationToken cancellationToken)
    {
        var sent = await SendOnceAsync(
            options,
            null,
            HttpMethod.Post,
            _tokenPath,
            new PaymobAuthRequest { ApiKey = options.ApiKey },
            PaymobJsonContext.Default.PaymobAuthRequest,
            PaymobJsonContext.Default.PaymobAuthResponse,
            changesNothing: true,
            cancellationToken).ConfigureAwait(false);
        if (sent.IsFailure)
        {
            return sent.Error;
        }

        var response = sent.Value;
        if (!response.IsSuccess)
        {
            return response.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden or HttpStatusCode.BadRequest
                ? new PaymentError
                {
                    Code = PaymentErrorCode.Authentication,
                    Message = $"Paymob refused the API key with {(int)response.StatusCode}. Check ApiKey, and that it belongs to the account's Region.",
                    ProviderCode = ((int)response.StatusCode).ToString(CultureInfo.InvariantCulture),
                    ProviderMessage = response.Error?.Message,
                }
                : PaymobMapping.Error("Getting a Paymob auth token", response.StatusCode, response.Error, afterSuccessfulRead: false);
        }

        return string.IsNullOrEmpty(response.Body.Token)
            ? new PaymentError { Code = PaymentErrorCode.ProviderError, Message = "Paymob answered the token request without a token." }
            : response.Body.Token;
    }

    private async Task<PaymentResult<PaymobResponse<TResponse>>> SendOnceAsync<TRequest, TResponse>(
        PaymobAccountOptions options,
        string? authorization,
        HttpMethod method,
        string path,
        TRequest? body,
        JsonTypeInfo<TRequest>? bodyType,
        JsonTypeInfo<TResponse> responseType,
        bool changesNothing,
        CancellationToken cancellationToken)
        where TRequest : class
        where TResponse : class
    {
        using var request = new HttpRequestMessage(method, new Uri(options.ApiBaseUrl, path));
        if (authorization is not null)
        {
            request.Headers.TryAddWithoutValidation("Authorization", authorization);
        }

        if (changesNothing && method != HttpMethod.Get)
        {
            // Paymob ignores the header. PayGate's pipeline reads it as "safe to send twice", which a POST that only reads is.
            request.Headers.TryAddWithoutValidation(PaymentHttp.IdempotencyKeyHeader, Guid.NewGuid().ToString("N"));
        }

        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
        if (body is not null)
        {
            ArgumentNullException.ThrowIfNull(bodyType);
            request.Content = new ByteArrayContent(JsonSerializer.SerializeToUtf8Bytes(body, bodyType))
            {
                Headers = { ContentType = new MediaTypeHeaderValue("application/json") { CharSet = "utf-8" } },
            };
        }

        var client = httpClientFactory.CreateClient(PaymentHttp.ClientName(Account));
        var sent = await PaymentHttp.SendAsync(client, request, cancellationToken).ConfigureAwait(false);
        if (sent.IsFailure)
        {
            return PaymentResult.Failure<PaymobResponse<TResponse>>(sent.Error);
        }

        using var response = sent.Value;
        string text = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
        var status = response.StatusCode;

        if (!response.IsSuccessStatusCode)
        {
            return PaymentResult.Success(new PaymobResponse<TResponse>(status, null, PaymobError.Parse(text)));
        }

        try
        {
            var value = string.IsNullOrWhiteSpace(text) ? null : JsonSerializer.Deserialize(text, responseType);
            if (value is not null)
            {
                return PaymentResult.Success(new PaymobResponse<TResponse>(status, value, null));
            }
        }
        catch (JsonException)
        {
            // Reported below without the body, which may hold personal data.
        }

        string call = $"{method} {request.RequestUri?.AbsolutePath}";
        return PaymentResult.Failure<PaymobResponse<TResponse>>(PaymentHttp.IsRetryable(request)
            ? new PaymentError
            {
                Code = PaymentErrorCode.ProviderError,
                Message = $"{call} returned {(int)status} with a body PayGate could not read.",
                ProviderCode = ((int)status).ToString(CultureInfo.InvariantCulture),
            }
            : PaymentError.OutcomeUnknown(
                $"{call} returned {(int)status} with a body PayGate could not read, so whether it took effect is unknown. " +
                "Look the payment up before trying again."));
    }
}

/// <summary>Paymob's answer to a call that reached it.</summary>
/// <typeparam name="T">The 2xx body type.</typeparam>
/// <param name="StatusCode">The HTTP status.</param>
/// <param name="Body">The 2xx body, or <see langword="null"/> for a 4xx.</param>
/// <param name="Error">The 4xx body, or <see langword="null"/> for a 2xx.</param>
internal sealed record PaymobResponse<T>(HttpStatusCode StatusCode, T? Body, PaymobError? Error)
    where T : class
{
    [System.Diagnostics.CodeAnalysis.MemberNotNullWhen(true, nameof(Body))]
    public bool IsSuccess => Body is not null;
}

/// <summary>
/// A 4xx body. Paymob answers <c>{"detail":…}</c>, <c>{"message":…}</c>, or field errors such as
/// <c>{"billing_data":{"phone_number":["This field is required."]}}</c>. Only the first message and the field it names are
/// kept, never the rest of the body.
/// </summary>
/// <param name="Message">The message.</param>
/// <param name="Field">The request field the message is about, such as <c>billing_data.phone_number</c>, for a field error.</param>
internal sealed record PaymobError(string? Message, string? Field)
{
    private const int _maxDepth = 4;

    public static PaymobError Parse(string? text)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            return new PaymobError(null, null);
        }

        try
        {
            using var document = JsonDocument.Parse(text);
            var root = document.RootElement;
            if (root.ValueKind == JsonValueKind.Object)
            {
                foreach (string name in new[] { "detail", "message", "error" })
                {
                    if (root.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String)
                    {
                        return new PaymobError(value.GetString(), null);
                    }
                }
            }

            return FirstMessage(root, null, 0) is var (field, message) ? new PaymobError(message, field) : new PaymobError(null, null);
        }
        catch (JsonException)
        {
            return new PaymobError(null, null);
        }
    }

    private static (string? Field, string Message)? FirstMessage(JsonElement element, string? path, int depth)
    {
        if (depth > _maxDepth)
        {
            return null;
        }

        switch (element.ValueKind)
        {
            case JsonValueKind.String:
                return (path, element.GetString()!);
            case JsonValueKind.Array:
                foreach (var item in element.EnumerateArray())
                {
                    if (FirstMessage(item, path, depth + 1) is { } found)
                    {
                        return found;
                    }
                }

                return null;
            case JsonValueKind.Object:
                foreach (var property in element.EnumerateObject())
                {
                    string next = path is null ? property.Name : $"{path}.{property.Name}";
                    if (FirstMessage(property.Value, next, depth + 1) is { } found)
                    {
                        return found;
                    }
                }

                return null;
            default:
                return null;
        }
    }
}
