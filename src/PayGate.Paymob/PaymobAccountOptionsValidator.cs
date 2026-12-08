namespace PayGate.Paymob;

using Microsoft.Extensions.Options;

/// <summary>Checks a Paymob account's settings when the app starts, and again whenever a call reads them.</summary>
internal sealed class PaymobAccountOptionsValidator : IValidateOptions<PaymobAccountOptions>
{
    private const string _paymobDomain = "paymob.com";

    public ValidateOptionsResult Validate(string? name, PaymobAccountOptions options)
    {
        var failures = Check(options);
        return failures.Count == 0
            ? ValidateOptionsResult.Success
            : ValidateOptionsResult.Fail(failures.Select(f => $"Paymob account '{name}': {f}"));
    }

    /// <summary>Returns every problem with the settings; empty when they are usable.</summary>
    internal static List<string> Check(PaymobAccountOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        var failures = new List<string>();

        Require(nameof(options.SecretKey), options.SecretKey, failures);
        Require(nameof(options.PublicKey), options.PublicKey, failures);
        Require(nameof(options.ApiKey), options.ApiKey, failures);
        Require(nameof(options.HmacSecret), options.HmacSecret, failures);

        CheckMode(nameof(options.SecretKey), options.SecretKey, "sk", options.Environment, failures);
        CheckMode(nameof(options.PublicKey), options.PublicKey, "pk", options.Environment, failures);

        if (!Enum.IsDefined(options.Region))
        {
            failures.Add($"Region '{options.Region}' is not a Paymob region.");
        }

        if (options.IntegrationIds.Count == 0)
        {
            failures.Add(
                "IntegrationIds needs at least one payment method, such as \"IntegrationIds\": { \"Card\": 4123456 }. " +
                "The ids are under Developers > Payment Integrations in the Paymob dashboard.");
        }

        foreach (var (method, id) in options.IntegrationIds)
        {
            if (method == PaymentMethodType.Other || !Enum.IsDefined(method))
            {
                failures.Add($"IntegrationIds has '{method}', which is not a payment method PayGate offers.");
            }

            if (id <= 0)
            {
                failures.Add($"IntegrationIds.{method} must be a positive integration id.");
            }
        }

        if (options.IntentionLifetime <= TimeSpan.Zero)
        {
            failures.Add("IntentionLifetime must be positive.");
        }

        CheckHost(options.BaseUrlOverride, failures);
        return failures;
    }

    private static void Require(string setting, string value, List<string> failures)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            failures.Add($"{setting} is required.");
        }
    }

    /// <summary>
    /// Paymob's most common setup mistake is test keys with live settings or the reverse: the calls then fail with an
    /// unhelpful 401 or 404. Keys that carry <c>_test_</c> or <c>_live_</c> must match the environment.
    /// </summary>
    private static void CheckMode(string setting, string key, string kind, PaymentEnvironment environment, List<string> failures)
    {
        if (string.IsNullOrWhiteSpace(key))
        {
            return;
        }

        bool test = key.Contains($"_{kind}_test_", StringComparison.Ordinal);
        bool live = key.Contains($"_{kind}_live_", StringComparison.Ordinal);
        if (environment == PaymentEnvironment.Sandbox && live)
        {
            failures.Add($"{setting} is a live key, but Environment is Sandbox. Use the test keys, or set Environment to Live.");
        }
        else if (environment == PaymentEnvironment.Live && test)
        {
            failures.Add($"{setting} is a test key, but Environment is Live. Use the live keys, or set Environment to Sandbox.");
        }
    }

    private static void CheckHost(Uri? url, List<string> failures)
    {
        if (url is null)
        {
            return;
        }

        if (!url.IsAbsoluteUri || url.Scheme is not ("https" or "http"))
        {
            failures.Add("BaseUrlOverride must be an absolute http or https URL.");
            return;
        }

        bool isPaymob = url.Host.Equals(_paymobDomain, StringComparison.OrdinalIgnoreCase)
            || url.Host.EndsWith("." + _paymobDomain, StringComparison.OrdinalIgnoreCase);
        if (isPaymob && url.Scheme != "https")
        {
            failures.Add("BaseUrlOverride must use https for a Paymob host.");
        }
    }
}
