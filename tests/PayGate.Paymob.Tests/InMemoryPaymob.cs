namespace PayGate.Paymob.Tests;

using System.Net;
using System.Text;
using System.Text.Json.Nodes;
using PayGate.Testing;
using PayGate.Webhooks;

/// <summary>
/// A stateful stand-in for Paymob, answering in the shapes of tests/fixtures/paymob/api. It knows intentions, the orders they
/// open, payment transactions, refunds and voids (as child transactions), the inquiry and the auth token, so the conformance
/// suite can drive a whole payment.
/// </summary>
internal sealed class InMemoryPaymob : HttpMessageHandler
{
    private readonly Dictionary<long, Order> _orders = [];
    private readonly Dictionary<long, JsonObject> _transactions = [];
    private readonly Lock _lock = new();
    private long _next = 100_000;
    private bool _hangNextWrite;

    /// <summary>Every intention, refund and void that reached Paymob, oldest first. Paymob has no idempotency key, so each is null.</summary>
    public List<string?> WriteAttempts { get; } = [];

    public void Pay(long orderId)
    {
        lock (_lock)
        {
            AddPayment(orderId, success: true, pending: false);
        }
    }

    /// <summary>Gives the order a payment whose flags contradict each other: paid and still pending.</summary>
    public void ReportContradiction(long orderId)
    {
        lock (_lock)
        {
            AddPayment(orderId, success: true, pending: true);
        }
    }

    public void HangNextWrite()
    {
        lock (_lock)
        {
            _hangNextWrite = true;
        }
    }

    /// <summary>The processed callback Paymob sends for a paid order, built by PayGate.Testing.</summary>
    public WebhookRequest PaidWebhook(long orderId, string hmacSecret)
    {
        Order order;
        lock (_lock)
        {
            order = _orders[orderId];
        }

        return new PaymobCallbackBuilder(hmacSecret).Build(new PaymobTransactionCallback
        {
            OrderId = orderId,
            MerchantReference = order.Reference,
            Amount = Money.FromMinorUnits(order.AmountCents, Currency.FromCode(order.Currency)),
            TransactionId = order.PaymentId,
        });
    }

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        string? body = request.Content is null ? null : await request.Content.ReadAsStringAsync(cancellationToken);
        string path = request.RequestUri!.AbsolutePath.Trim('/');
        bool isWrite = path is "v1/intention" or "api/acceptance/void_refund/refund" or "api/acceptance/void_refund/void";

        bool hang;
        lock (_lock)
        {
            if (isWrite)
            {
                WriteAttempts.Add(null);
            }

            hang = isWrite && _hangNextWrite;
            _hangNextWrite &= !hang;
        }

        if (hang)
        {
            // The write reached Paymob and its answer was lost.
            await Task.Delay(Timeout.Infinite, cancellationToken);
        }

        lock (_lock)
        {
            if (path != "api/auth/tokens" && request.Headers.Authorization is null)
            {
                return Answer(HttpStatusCode.Unauthorized, new JsonObject { ["detail"] = "Authentication credentials were not provided." });
            }

            return (request.Method.Method, path.Split('/')) switch
            {
                ("POST", ["api", "auth", "tokens"]) => Answer(HttpStatusCode.Created, new JsonObject { ["token"] = $"token-{Next()}" }),
                ("POST", ["v1", "intention"]) => Create(JsonNode.Parse(body!)!),
                ("POST", ["api", "ecommerce", "orders", "transaction_inquiry"]) => Inquire(JsonNode.Parse(body!)!),
                ("GET", ["api", "acceptance", "transactions", var id]) => _transactions.TryGetValue(long.Parse(id, System.Globalization.CultureInfo.InvariantCulture), out var t)
                    ? Answer(HttpStatusCode.OK, Copy(t))
                    : NotFound(),
                ("GET", ["api", "ecommerce", "orders", var id]) => ReadOrder(long.Parse(id, System.Globalization.CultureInfo.InvariantCulture)),
                ("POST", ["api", "acceptance", "void_refund", "refund"]) => Refund(JsonNode.Parse(body!)!),
                ("POST", ["api", "acceptance", "void_refund", "void"]) => Void(JsonNode.Parse(body!)!),
                _ => Answer(HttpStatusCode.NotFound, new JsonObject { ["detail"] = $"No route {request.Method} /{path}" }),
            };
        }
    }

    private static HttpResponseMessage Answer(HttpStatusCode status, JsonObject body) => new(status)
    {
        Content = new StringContent(body.ToJsonString(), Encoding.UTF8, "application/json"),
    };

    private static HttpResponseMessage NotFound() => Answer(HttpStatusCode.NotFound, new JsonObject { ["detail"] = "Not found." });

    private static long Long(JsonNode? node) => long.Parse(node!.ToJsonString(), System.Globalization.CultureInfo.InvariantCulture);

    private static JsonObject Copy(JsonObject node) => JsonNode.Parse(node.ToJsonString())!.AsObject();

    private long Next() => ++_next;

    private HttpResponseMessage Create(JsonNode request)
    {
        long orderId = Next();
        _orders[orderId] = new Order
        {
            Id = orderId,
            Reference = request["special_reference"]!.GetValue<string>(),
            AmountCents = Long(request["amount"]),
            Currency = request["currency"]!.GetValue<string>(),
        };
        return Answer(HttpStatusCode.Created, new JsonObject
        {
            ["id"] = $"pi_test_{orderId}",
            ["intention_order_id"] = orderId,
            ["client_secret"] = $"egy_csk_test_{orderId}",
            ["status"] = "intended",
            ["special_reference"] = _orders[orderId].Reference,
        });
    }

    private HttpResponseMessage Inquire(JsonNode request)
    {
        var order = request["order_id"] is { } id
            ? _orders.GetValueOrDefault(Long(id))
            : _orders.Values.FirstOrDefault(o => o.Reference == request["merchant_order_id"]?.GetValue<string>());

        // Paymob answers with the order's latest transaction, which may be a refund or void of the payment.
        return order?.Latest is { } latest ? Answer(HttpStatusCode.OK, Copy(_transactions[latest])) : NotFound();
    }

    private HttpResponseMessage ReadOrder(long id) =>
        _orders.TryGetValue(id, out var order)
            ? Answer(HttpStatusCode.OK, new JsonObject
            {
                ["id"] = order.Id,
                ["merchant_order_id"] = order.Reference,
                ["amount_cents"] = order.AmountCents,
                ["currency"] = order.Currency,
                ["payment_status"] = order.PaymentId is null ? "UNPAID" : "PAID",
            })
            : NotFound();

    private HttpResponseMessage Refund(JsonNode request)
    {
        long parentId = Long(request["transaction_id"]);
        long amount = Long(request["amount_cents"]);
        if (!_transactions.TryGetValue(parentId, out var parent))
        {
            return NotFound();
        }

        long refunded = Long(parent["refunded_amount_cents"]) + amount;
        if (refunded > Long(parent["amount_cents"]))
        {
            return Answer(HttpStatusCode.BadRequest, new JsonObject { ["message"] = "Refund amount exceeds the transaction amount" });
        }

        parent["refunded_amount_cents"] = refunded;
        parent["is_refunded"] = true;
        var child = Child(parent, amount, isRefund: true);
        return Answer(HttpStatusCode.OK, Copy(child));
    }

    private HttpResponseMessage Void(JsonNode request)
    {
        long parentId = Long(request["transaction_id"]);
        if (!_transactions.TryGetValue(parentId, out var parent))
        {
            return NotFound();
        }

        parent["is_voided"] = true;
        var child = Child(parent, Long(parent["amount_cents"]), isRefund: false);
        return Answer(HttpStatusCode.OK, Copy(child));
    }

    private void AddPayment(long orderId, bool success, bool pending)
    {
        var order = _orders[orderId];
        long id = Next();
        _transactions[id] = Transaction(id, order, order.AmountCents, success, pending);
        order.PaymentId = id;
        order.Latest = id;
    }

    private JsonObject Child(JsonObject parent, long amount, bool isRefund)
    {
        long parentId = Long(parent["id"]);
        var order = _orders[Long(parent["order"]!["id"])];
        long id = Next();
        var child = Transaction(id, order, amount, success: true, pending: false);
        child["has_parent_transaction"] = true;
        child["parent_transaction"] = parentId;
        child[isRefund ? "is_refund" : "is_void"] = true;
        _transactions[id] = child;
        order.Latest = id;
        return child;
    }

    private static JsonObject Transaction(long id, Order order, long amount, bool success, bool pending) => new()
    {
        ["id"] = id,
        ["pending"] = pending,
        ["amount_cents"] = amount,
        ["success"] = success,
        ["is_auth"] = false,
        ["is_capture"] = false,
        ["is_standalone_payment"] = true,
        ["is_voided"] = false,
        ["is_refunded"] = false,
        ["is_3d_secure"] = true,
        ["integration_id"] = PaymobHarness.CardIntegration,
        ["has_parent_transaction"] = false,
        ["parent_transaction"] = null,
        ["is_refund"] = false,
        ["is_void"] = false,
        ["refunded_amount_cents"] = 0,
        ["captured_amount"] = 0,
        ["order"] = new JsonObject
        {
            ["id"] = order.Id,
            ["merchant_order_id"] = order.Reference,
            ["amount_cents"] = order.AmountCents,
            ["currency"] = order.Currency,
        },
        ["created_at"] = "2026-11-24T11:00:31.582913",
        ["currency"] = order.Currency,
        ["source_data"] = new JsonObject { ["pan"] = "2346", ["type"] = "card", ["sub_type"] = "MasterCard" },
        ["error_occured"] = false,
        ["owner"] = 302852,
        ["data"] = new JsonObject { ["message"] = success ? "Approved" : "Do not honour" },
    };

    private sealed class Order
    {
        public required long Id { get; init; }

        public required string Reference { get; init; }

        public required long AmountCents { get; init; }

        public required string Currency { get; init; }

        public long? PaymentId { get; set; }

        public long? Latest { get; set; }
    }
}
