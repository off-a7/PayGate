namespace PayGate.Paymob.Tests;

using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using PayGate.Webhooks;

/// <summary>Reads the hand-written Paymob traffic in tests/fixtures/paymob, copied next to the test assembly.</summary>
internal static class Fixtures
{
    /// <summary>The HMAC secret every callback fixture is signed with.</summary>
    public const string HmacSecret = "paymob-fixture-hmac-not-a-secret";

    /// <summary>The signed fields, written out again here so the tests don't check the library against itself.</summary>
    private static readonly string[] _fields =
    [
        "amount_cents", "created_at", "currency", "error_occured", "has_parent_transaction", "id", "integration_id",
        "is_3d_secure", "is_auth", "is_capture", "is_refunded", "is_standalone_payment", "is_voided", "order.id", "owner",
        "pending", "source_data.pan", "source_data.sub_type", "source_data.type", "success",
    ];

    public static JsonObject Load(string relativePath)
    {
        string path = Path.Combine(AppContext.BaseDirectory, "fixtures", "paymob", relativePath);
        return JsonNode.Parse(File.ReadAllText(path))!.AsObject();
    }

    public static string ApiResponse(string name) => Load($"api/{name}.json")["response"]!.ToJsonString();

    public static int ApiStatus(string name) => Load($"api/{name}.json")["status"]!.GetValue<int>();

    /// <summary>A fixture's transaction with some fields changed, as an API answer.</summary>
    public static string Transaction(string name, Action<JsonObject> change)
    {
        var response = Load($"api/{name}.json")["response"]!.AsObject();
        change(response);
        return response.ToJsonString();
    }

    public static JsonObject WebhookBody(string name) => Load($"webhooks/{name}.json")["body"]!.AsObject();

    /// <summary>A processed callback as PayGate receives it, with its fixture signature.</summary>
    public static WebhookRequest Webhook(string name) =>
        Webhook(WebhookBody(name), Load($"webhooks/{name}.json")["query"]!["hmac"]!.GetValue<string>());

    /// <summary>A processed callback changed by a test, signed again with <see cref="HmacSecret"/> unless told otherwise.</summary>
    public static WebhookRequest Webhook(string name, Action<JsonObject> change, bool resign = true)
    {
        var body = WebhookBody(name);
        change(body["obj"]!.AsObject());
        string hmac = resign ? Sign(body["obj"]!.AsObject()) : Load($"webhooks/{name}.json")["query"]!["hmac"]!.GetValue<string>();
        return Webhook(body, hmac);
    }

    public static WebhookRequest Webhook(JsonObject body, string? hmac, string method = "POST") => new()
    {
        Account = PaymobHarness.Account,
        Method = method,
        Query = hmac is null
            ? new Dictionary<string, IReadOnlyList<string>>()
            : new Dictionary<string, IReadOnlyList<string>> { ["hmac"] = [hmac] },
        Body = Encoding.UTF8.GetBytes(body.ToJsonString()),
        ReceivedAt = new DateTimeOffset(2026, 11, 24, 9, 0, 0, TimeSpan.Zero),
    };

    /// <summary>Paymob's scheme, written out again: the fields in order, nested by dots, booleans lowercase, null as empty (provisional).</summary>
    public static string Sign(JsonObject obj)
    {
        var signed = new StringBuilder();
        foreach (string field in _fields)
        {
            JsonNode? node = obj;
            foreach (string part in field.Split('.'))
            {
                node = node![part];
            }

            signed.Append(node is null ? string.Empty : node.GetValueKind() == JsonValueKind.String ? node.GetValue<string>() : node.ToJsonString());
        }

        return Hmac(signed.ToString());
    }

    public static string Hmac(string data) =>
        Convert.ToHexStringLower(HMACSHA512.HashData(Encoding.UTF8.GetBytes(HmacSecret), Encoding.UTF8.GetBytes(data)));

    /// <summary>A response callback's query as PayGate receives it.</summary>
    public static Dictionary<string, string> ReturnQuery(string name) =>
        Load($"returns/{name}.json")["query"]!.AsArray().ToDictionary(p => p![0]!.GetValue<string>(), p => p![1]!.GetValue<string>());

    public static ReturnCallbackRequest Return(Dictionary<string, string> query) => new()
    {
        Account = PaymobHarness.Account,
        Query = query.ToDictionary(p => p.Key, p => (IReadOnlyList<string>)[p.Value]),
    };

    public static WebhookRequest ResponseCallback(Dictionary<string, string> query) => new()
    {
        Account = PaymobHarness.Account,
        Method = "GET",
        Query = query.ToDictionary(p => p.Key, p => (IReadOnlyList<string>)[p.Value]),
        ReceivedAt = new DateTimeOffset(2026, 11, 24, 9, 0, 0, TimeSpan.Zero),
    };
}
