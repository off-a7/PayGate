namespace PayGate.Paymob;

using System.Globalization;
using System.Net;
using Microsoft.Extensions.Logging;
using PayGate.Paymob.Transport;

/// <summary>
/// Paymob Intention API payments behind <see cref="IPaymentGateway"/>. The provider payment id is the Paymob <b>order</b> the
/// intention opens: lookups ask Paymob for that order's transaction, and refunds and voids first read it to find the
/// transaction the money moved on, so the app only keeps the order id.
/// </summary>
internal sealed partial class PaymobPaymentGateway(
    PaymobApiClient api,
    IPaymentCredentialsProvider<PaymobAccountOptions> credentials,
    TimeProvider timeProvider,
    ILogger<PaymobPaymentGateway> logger) : IPaymentGateway, IPaymentCancelFeature
{
    private const string _intentionPath = "v1/intention/";
    private const string _inquiryPath = "api/ecommerce/orders/transaction_inquiry";
    private const string _refundPath = "api/acceptance/void_refund/refund";
    private const string _voidPath = "api/acceptance/void_refund/void";
    private const string _notAvailable = "NA";

    /// <summary>A refund or void's transaction points at its payment; this many hops is more than Paymob ever nests.</summary>
    private const int _maxParentHops = 3;

    private static readonly PaymentCapabilities _capabilities = new()
    {
        SupportedNextActions = new HashSet<NextActionKind> { NextActionKind.Redirect, NextActionKind.ClientSdk },
        SupportedPaymentMethods = new HashSet<PaymentMethodType>
        {
            PaymentMethodType.Card, PaymentMethodType.Wallet, PaymentMethodType.CashReference, PaymentMethodType.Bnpl,
        },
        LookupByMerchantReference = true,
        IdempotentWrites = false,
        PartialRefund = true,
        MultipleRefunds = true,
        PaymentExpiry = true,
        PerRequestNotificationUrl = true,
        MetadataPassthrough = true,

        // Not yet recorded whether Paymob refuses a reused special_reference; an error that says so maps to DuplicateReference.
        RejectsDuplicateReference = false,
    };

    public PaymentAccount Account => api.Account;

    public PaymentCapabilities Capabilities => _capabilities;

    public bool TryGetFeature<TFeature>([System.Diagnostics.CodeAnalysis.NotNullWhen(true)] out TFeature? feature)
        where TFeature : class
    {
        feature = this as TFeature;
        return feature is not null;
    }

    public async Task<PaymentResult<PaymentSession>> CreatePaymentAsync(CreatePaymentRequest request, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);

        var options = await credentials.GetCredentialsAsync(Account, cancellationToken).ConfigureAwait(false);
        var paymob = request.ProviderOptions as PaymobPaymentOptions;
        if (request.ProviderOptions is not null && paymob is null)
        {
            return PaymentError.Validation($"ProviderOptions are for {request.ProviderOptions.Provider}, not Paymob.");
        }

        var now = timeProvider.GetUtcNow();
        if (Invalid(request, now) is { } invalid)
        {
            return invalid;
        }

        var integrations = Integrations(request, paymob, options);
        if (integrations.IsFailure)
        {
            return integrations.Error;
        }

        var items = Items(request);
        if (items.IsFailure)
        {
            return items.Error;
        }

        var customer = request.Customer!;
        var (firstName, lastName) = SplitName(customer.Name!);
        var address = paymob?.BillingAddress;
        var expiresAt = request.ExpiresAt ?? now + options.IntentionLifetime;
        var body = new PaymobIntentionRequest
        {
            Amount = request.Amount.ToMinorUnits(),
            Currency = request.Amount.Currency.Code,
            PaymentMethods = integrations.Value,
            Items = items.Value,
            BillingData = new PaymobBillingData
            {
                FirstName = firstName,
                LastName = lastName,
                Email = customer.Email!,
                PhoneNumber = customer.Phone!,
                Street = Or(address?.Street),
                Building = Or(address?.Building),
                Floor = Or(address?.Floor),
                Apartment = Or(address?.Apartment),
                City = Or(address?.City),
                State = Or(address?.State),
                Country = Or(address?.Country),
                PostalCode = Or(address?.PostalCode),
            },
            Customer = new PaymobIntentionCustomer { FirstName = firstName, LastName = lastName, Email = customer.Email! },
            SpecialReference = request.MerchantReference,
            Extras = request.Metadata.Count > 0 ? request.Metadata : null,
            NotificationUrl = request.NotificationUrl?.AbsoluteUri,
            RedirectionUrl = request.ReturnUrl?.AbsoluteUri,
            Expiration = (int)Math.Ceiling((expiresAt - now).TotalSeconds),
        };

        var sent = await api.SendAsync(
            PaymobAuth.SecretKey,
            HttpMethod.Post,
            _intentionPath,
            body,
            PaymobJsonContext.Default.PaymobIntentionRequest,
            PaymobJsonContext.Default.PaymobIntentionResponse,
            changesNothing: false,
            cancellationToken).ConfigureAwait(false);
        if (sent.IsFailure)
        {
            return sent.Error;
        }

        var response = sent.Value;
        if (!response.IsSuccess)
        {
            return PaymobMapping.Error("Creating the Paymob intention", response.StatusCode, response.Error, afterSuccessfulRead: false);
        }

        if (response.Body.IntentionOrderId is not { } orderId || string.IsNullOrEmpty(response.Body.ClientSecret))
        {
            return new PaymentError
            {
                Code = PaymentErrorCode.ProviderError,
                Message = "Paymob created the intention but returned no order id or client secret. Look the payment up by its merchant reference.",
            };
        }

        NextAction next = paymob?.UseClientSdk == true
            ? new ClientSdkAction { ClientSecret = response.Body.ClientSecret, PublicKey = options.PublicKey }
            : new RedirectAction
            {
                Url = new Uri(
                    options.ApiBaseUrl,
                    $"unifiedcheckout/?publicKey={Uri.EscapeDataString(options.PublicKey)}&clientSecret={Uri.EscapeDataString(response.Body.ClientSecret)}"),
            };

        return new PaymentSession
        {
            ProviderPaymentId = orderId.ToString(CultureInfo.InvariantCulture),
            Status = PaymentStatus.Pending,
            NextAction = next,
            ExpiresAt = expiresAt,
        };
    }

    public async Task<PaymentResult<PaymentDetails>> GetPaymentAsync(PaymentLookup lookup, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(lookup);
        var region = (await credentials.GetCredentialsAsync(Account, cancellationToken).ConfigureAwait(false)).Region;

        if (lookup.Kind == PaymentLookupKind.MerchantReference)
        {
            var found = await InquireAsync(new PaymobInquiryRequest { MerchantOrderId = lookup.Value }, cancellationToken).ConfigureAwait(false);
            if (found.IsFailure)
            {
                return found.Error;
            }

            return found.Value.Payment is { } transaction
                ? Details(transaction, null, region)
                : new PaymentError
                {
                    Code = PaymentErrorCode.NotFound,
                    Message = $"Paymob has no transaction for '{lookup.Value}'. One appears once the customer tries to pay.",
                };
        }

        var read = await ReadAsync(lookup.Value, cancellationToken).ConfigureAwait(false);
        if (read.IsFailure)
        {
            return read.Error;
        }

        var (orderId, payment) = read.Value;
        if (payment is not null)
        {
            return Details(payment, orderId, region);
        }

        // No one has tried to pay yet: the order still says what is owed.
        var order = await ReadOrderAsync(orderId, cancellationToken).ConfigureAwait(false);
        return order.IsFailure ? order.Error : Unpaid(orderId, order.Value, region);
    }

    public async Task<PaymentResult<RefundResult>> RefundAsync(RefundRequest request, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (request.Amount is { IsZero: true })
        {
            return PaymentError.Validation("A refund amount must be more than zero. Leave it unset to refund what is left.");
        }

        var read = await ReadAsync(request.ProviderPaymentId, cancellationToken).ConfigureAwait(false);
        if (read.IsFailure)
        {
            return read.Error;
        }

        if (read.Value.Payment is not { Id: { } transactionId } payment)
        {
            return PaymentError.Validation("The payment has no transaction at Paymob yet, so there is nothing to refund.");
        }

        var flags = PaymobFlags.From(payment);
        var status = PaymobMapping.Status(flags);
        if (status == PaymentStatus.Authorized)
        {
            return PaymentError.NotSupported("Paymob can't refund a payment that is only authorized. Cancel it to release the funds.");
        }

        if (status is not (PaymentStatus.Succeeded or PaymentStatus.PartiallyRefunded))
        {
            return PaymentError.Validation($"The payment is {status} at Paymob ({PaymobMapping.RawStatus(flags)}), so there is nothing to refund.");
        }

        var method = PaymobMapping.Method(payment.SourceData?.Type);
        if (!PaymobMapping.IsRefundable(method))
        {
            return PaymentError.NotSupported($"Paymob can't refund a {method} payment ({payment.SourceData?.Type}) through the API.");
        }

        if (Mismatch(request.ProviderTransactionId, transactionId) is { } mismatch)
        {
            return mismatch;
        }

        if (!Currency.TryFromCode(payment.Currency ?? payment.Order?.Currency, out var currency))
        {
            return new PaymentError { Code = PaymentErrorCode.ProviderError, Message = "Paymob returned the payment without a usable currency." };
        }

        if (request.Amount is { } amount && amount.Currency != currency)
        {
            return PaymentError.Validation($"The refund is in {amount.Currency.Code} but the payment is in {currency.Code}.");
        }

        long left = flags.AmountCents - flags.RefundedAmountCents;
        long refundCents = request.Amount?.ToMinorUnits() ?? left;
        if (refundCents > left || left <= 0)
        {
            return PaymentError.Validation(
                $"Only {Money.FromMinorUnits(Math.Max(left, 0), currency)} of the payment is left to refund at Paymob.");
        }

        var operation = await OperateAsync(
            _refundPath,
            new PaymobVoidRefundRequest { TransactionId = transactionId, AmountCents = refundCents },
            "Refunding the Paymob payment",
            cancellationToken).ConfigureAwait(false);
        if (operation.IsFailure)
        {
            return operation.Error;
        }

        // Paymob documents that a 200 alone does not prove the refund: the payment is read again for its new total.
        var refund = operation.Value;
        var after = await ReadAsync(request.ProviderPaymentId, cancellationToken).ConfigureAwait(false);
        bool confirmed = after.IsSuccess
            && after.Value.Payment is { } now
            && (now.RefundedAmountCents ?? 0) >= flags.RefundedAmountCents + refundCents;
        var refundStatus = confirmed
            ? RefundStatus.Succeeded
            : refund.Success == false && refund.Pending != true ? RefundStatus.Failed : RefundStatus.Pending;

        return new RefundResult
        {
            ProviderRefundId = refund.Id?.ToString(CultureInfo.InvariantCulture),
            Status = refundStatus,
            Amount = Money.FromMinorUnits(refundCents, currency),
            RawStatus = PaymobMapping.RawStatus(PaymobFlags.From(refund)),
        };
    }

    public async Task<PaymentResult<PaymentCancelResult>> CancelAsync(PaymentCancelRequest request, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);

        var read = await ReadAsync(request.ProviderPaymentId, cancellationToken).ConfigureAwait(false);
        if (read.IsFailure)
        {
            return read.Error;
        }

        if (read.Value.Payment is not { Id: { } transactionId } payment)
        {
            return PaymentError.Validation("The payment has no transaction at Paymob yet. An unpaid intention simply expires.");
        }

        var flags = PaymobFlags.From(payment);
        var status = PaymobMapping.Status(flags);
        if (status == PaymentStatus.Canceled)
        {
            return new PaymentCancelResult { Status = PaymentStatus.Canceled, RawStatus = PaymobMapping.RawStatus(flags) };
        }

        if (status is not (PaymentStatus.Succeeded or PaymentStatus.Authorized))
        {
            return PaymentError.Validation(
                $"The payment is {status} at Paymob ({PaymobMapping.RawStatus(flags)}). Only a paid or authorized payment can be voided.");
        }

        if (Mismatch(request.ProviderTransactionId, transactionId) is { } mismatch)
        {
            return mismatch;
        }

        var operation = await OperateAsync(
            _voidPath,
            new PaymobVoidRefundRequest { TransactionId = transactionId },
            "Voiding the Paymob payment",
            cancellationToken).ConfigureAwait(false);
        if (operation.IsFailure)
        {
            return operation.Error;
        }

        // As with refunds, the status comes from reading the payment again, not from the void's answer.
        var after = await ReadAsync(request.ProviderPaymentId, cancellationToken).ConfigureAwait(false);
        if (after.IsSuccess && after.Value.Payment is { } now)
        {
            var nowFlags = PaymobFlags.From(now);
            return new PaymentCancelResult { Status = PaymobMapping.Status(nowFlags), RawStatus = PaymobMapping.RawStatus(nowFlags) };
        }

        var voidFlags = PaymobFlags.From(operation.Value);
        return new PaymentCancelResult
        {
            Status = voidFlags.Success ? PaymentStatus.Canceled : PaymentStatus.Unknown,
            RawStatus = PaymobMapping.RawStatus(voidFlags),
        };
    }

    private static PaymentError? Invalid(CreatePaymentRequest request, DateTimeOffset now)
    {
        if (request.Amount.IsZero || request.Amount.Amount < 0)
        {
            return PaymentError.Validation("The amount must be more than zero.");
        }

        if (request.ReturnUrl is { } returnUrl && (!returnUrl.IsAbsoluteUri || returnUrl.Scheme is not ("https" or "http")))
        {
            return PaymentError.Validation("The ReturnUrl must be an absolute http or https URL.");
        }

        if (request.ExpiresAt is { } expiresAt && expiresAt <= now)
        {
            return PaymentError.Validation("ExpiresAt is in the past.");
        }

        // Paymob refuses an intention whose billing data lacks any of these, so the app hears it before the call.
        var missing = new List<string>(3);
        if (string.IsNullOrWhiteSpace(request.Customer?.Name))
        {
            missing.Add("Customer.Name");
        }

        if (string.IsNullOrWhiteSpace(request.Customer?.Email))
        {
            missing.Add("Customer.Email");
        }

        if (string.IsNullOrWhiteSpace(request.Customer?.Phone))
        {
            missing.Add("Customer.Phone");
        }

        return missing.Count == 0
            ? null
            : PaymentError.Validation($"Paymob needs the customer's name, email and phone number. Missing: {string.Join(", ", missing)}.");
    }

    private static PaymentResult<IReadOnlyList<int>> Integrations(CreatePaymentRequest request, PaymobPaymentOptions? paymob, PaymobAccountOptions options)
    {
        if (paymob?.IntegrationIds is { Count: > 0 } exact)
        {
            return PaymentResult.Success<IReadOnlyList<int>>([.. exact.Distinct()]);
        }

        if (request.AllowedPaymentMethods.Count == 0)
        {
            return PaymentResult.Success<IReadOnlyList<int>>([.. options.IntegrationIds.OrderBy(p => p.Key).Select(p => p.Value).Distinct()]);
        }

        var missing = request.AllowedPaymentMethods.Where(m => !options.IntegrationIds.ContainsKey(m)).Order().ToList();
        if (missing.Count > 0)
        {
            return PaymentError.NotSupported(
                $"The Paymob account has no integration id for {string.Join(", ", missing)}. Add it to IntegrationIds, or don't request that method.");
        }

        return PaymentResult.Success<IReadOnlyList<int>>([.. request.AllowedPaymentMethods.Order().Select(m => options.IntegrationIds[m]).Distinct()]);
    }

    /// <summary>Paymob refuses items that don't add up to the amount; with none from the app, one line stands for the payment.</summary>
    private static PaymentResult<IReadOnlyList<PaymobItem>> Items(CreatePaymentRequest request)
    {
        long total = request.Amount.ToMinorUnits();
        if (request.LineItems.Count == 0)
        {
            string name = string.IsNullOrWhiteSpace(request.Description) ? request.MerchantReference : request.Description;
            return PaymentResult.Success<IReadOnlyList<PaymobItem>>([new PaymobItem { Name = name, Amount = total, Description = name, Quantity = 1 }]);
        }

        var items = new List<PaymobItem>(request.LineItems.Count);
        long sum = 0;
        foreach (var line in request.LineItems)
        {
            if (line.UnitPrice.Currency != request.Amount.Currency)
            {
                return PaymentError.Validation($"Line item '{line.Name}' is in {line.UnitPrice.Currency.Code}, but the payment is in {request.Amount.Currency.Code}.");
            }

            if (line.Quantity < 1)
            {
                return PaymentError.Validation($"Line item '{line.Name}' needs a quantity of at least 1.");
            }

            long unit = line.UnitPrice.ToMinorUnits();
            sum += unit * line.Quantity;
            items.Add(new PaymobItem { Name = line.Name, Amount = unit, Description = line.Name, Quantity = line.Quantity });
        }

        return sum == total
            ? items
            : PaymentError.Validation(
                $"The line items add up to {Money.FromMinorUnits(sum, request.Amount.Currency)}, but the amount is {request.Amount}. Paymob refuses items that don't match.");
    }

    /// <summary>Paymob wants a first and a last name; a single name gets <c>NA</c> as its last.</summary>
    private static (string First, string Last) SplitName(string name)
    {
        string trimmed = name.Trim();
        int space = trimmed.IndexOf(' ', StringComparison.Ordinal);
        return space < 0 ? (trimmed, _notAvailable) : (trimmed[..space], trimmed[(space + 1)..].Trim());
    }

    private static string Or(string? value) => string.IsNullOrWhiteSpace(value) ? _notAvailable : value;

    private static PaymentError? Mismatch(string? requested, long transactionId) =>
        string.IsNullOrWhiteSpace(requested) || requested == transactionId.ToString(CultureInfo.InvariantCulture)
            ? null
            : PaymentError.Validation($"Transaction {requested} is not the payment's transaction at Paymob ({transactionId}).");

    private static PaymentResult<long> OrderId(string providerPaymentId) =>
        long.TryParse(providerPaymentId, NumberStyles.None, CultureInfo.InvariantCulture, out long id) && id > 0
            ? id
            : new PaymentError { Code = PaymentErrorCode.NotFound, Message = $"'{providerPaymentId}' is not a Paymob order id." };

    /// <summary>Reads an order's payment transaction; <see langword="null"/> when no one has tried to pay yet.</summary>
    private async Task<PaymentResult<(long OrderId, PaymobTransaction? Payment)>> ReadAsync(string providerPaymentId, CancellationToken cancellationToken)
    {
        var orderId = OrderId(providerPaymentId);
        if (orderId.IsFailure)
        {
            return orderId.Error;
        }

        var found = await InquireAsync(new PaymobInquiryRequest { OrderId = orderId.Value }, cancellationToken).ConfigureAwait(false);
        return found.IsFailure ? found.Error : (orderId.Value, found.Value.Payment);
    }

    /// <summary>
    /// Asks Paymob for an order's latest transaction. That may be a refund or void of the payment, so it follows
    /// <c>parent_transaction</c> to the payment itself, whose flags and totals describe the whole payment.
    /// </summary>
    private async Task<PaymentResult<Inquiry>> InquireAsync(PaymobInquiryRequest body, CancellationToken cancellationToken)
    {
        var sent = await api.SendAsync(
            PaymobAuth.Bearer,
            HttpMethod.Post,
            _inquiryPath,
            body,
            PaymobJsonContext.Default.PaymobInquiryRequest,
            PaymobJsonContext.Default.PaymobTransaction,
            changesNothing: true,
            cancellationToken).ConfigureAwait(false);
        if (sent.IsFailure)
        {
            return sent.Error;
        }

        var response = sent.Value;
        if (!response.IsSuccess)
        {
            return response.StatusCode == HttpStatusCode.NotFound
                ? new Inquiry(null)
                : PaymobMapping.Error("Asking Paymob about the order", response.StatusCode, response.Error, afterSuccessfulRead: false);
        }

        var transaction = response.Body;
        if (transaction.Id is null)
        {
            return new Inquiry(null);
        }

        for (int hop = 0; hop < _maxParentHops && transaction.HasParentTransaction == true && transaction.ParentTransaction is { } parentId; hop++)
        {
            var parent = await ReadTransactionAsync(parentId, cancellationToken).ConfigureAwait(false);
            if (parent.IsFailure)
            {
                return parent.Error;
            }

            transaction = parent.Value;
        }

        return new Inquiry(transaction);
    }

    private async Task<PaymentResult<PaymobTransaction>> ReadTransactionAsync(long transactionId, CancellationToken cancellationToken)
    {
        var sent = await api.SendAsync<PaymobInquiryRequest, PaymobTransaction>(
            PaymobAuth.Bearer,
            HttpMethod.Get,
            $"api/acceptance/transactions/{transactionId.ToString(CultureInfo.InvariantCulture)}",
            null,
            null,
            PaymobJsonContext.Default.PaymobTransaction,
            changesNothing: true,
            cancellationToken).ConfigureAwait(false);
        if (sent.IsFailure)
        {
            return sent.Error;
        }

        var response = sent.Value;
        return response.IsSuccess
            ? response.Body
            : PaymobMapping.Error($"Reading Paymob transaction {transactionId}", response.StatusCode, response.Error, afterSuccessfulRead: false);
    }

    private async Task<PaymentResult<PaymobOrder>> ReadOrderAsync(long orderId, CancellationToken cancellationToken)
    {
        var sent = await api.SendAsync<PaymobInquiryRequest, PaymobOrder>(
            PaymobAuth.Bearer,
            HttpMethod.Get,
            $"api/ecommerce/orders/{orderId.ToString(CultureInfo.InvariantCulture)}",
            null,
            null,
            PaymobJsonContext.Default.PaymobOrder,
            changesNothing: true,
            cancellationToken).ConfigureAwait(false);
        if (sent.IsFailure)
        {
            return sent.Error;
        }

        var response = sent.Value;
        if (response.IsSuccess)
        {
            return response.Body;
        }

        return response.StatusCode == HttpStatusCode.NotFound
            ? new PaymentError { Code = PaymentErrorCode.NotFound, Message = $"Paymob has no order {orderId}.", ProviderCode = "404" }
            : PaymobMapping.Error("Reading the Paymob order", response.StatusCode, response.Error, afterSuccessfulRead: false);
    }

    private async Task<PaymentResult<PaymobTransaction>> OperateAsync(string path, PaymobVoidRefundRequest body, string call, CancellationToken cancellationToken)
    {
        var sent = await api.SendAsync(
            PaymobAuth.Bearer,
            HttpMethod.Post,
            path,
            body,
            PaymobJsonContext.Default.PaymobVoidRefundRequest,
            PaymobJsonContext.Default.PaymobTransaction,
            changesNothing: false,
            cancellationToken).ConfigureAwait(false);
        if (sent.IsFailure)
        {
            return sent.Error;
        }

        var response = sent.Value;
        return response.IsSuccess
            ? response.Body
            : PaymobMapping.Error(call, response.StatusCode, response.Error, afterSuccessfulRead: true);
    }

    private PaymentResult<PaymentDetails> Details(PaymobTransaction payment, long? orderId, PaymobRegion region)
    {
        long? order = payment.Order?.Id ?? orderId;
        if (order is null || payment.AmountCents is not { } amount || !Currency.TryFromCode(payment.Currency ?? payment.Order?.Currency, out var currency))
        {
            return new PaymentError
            {
                Code = PaymentErrorCode.ProviderError,
                Message = "Paymob returned the transaction without its order, amount or currency.",
            };
        }

        var flags = PaymobFlags.From(payment);
        var status = PaymobMapping.Status(flags);
        string raw = PaymobMapping.RawStatus(flags);
        if (status == PaymentStatus.Unknown)
        {
            LogUnknownStatus(logger, Account.ToString(), raw);
        }

        var source = payment.SourceData;
        var method = source?.Type is { Length: > 0 } type
            ? new PaymentMethodInfo
            {
                Type = PaymobMapping.Method(type),
                Brand = PaymobMapping.Method(type) == PaymentMethodType.Card ? source.SubType : null,
                Last4 = PaymobMapping.Method(type) == PaymentMethodType.Card ? PaymobMapping.Last4(source.Pan) : null,
            }
            : null;

        return new PaymentDetails
        {
            ProviderPaymentId = order.Value.ToString(CultureInfo.InvariantCulture),
            ProviderTransactionId = payment.Id?.ToString(CultureInfo.InvariantCulture),
            MerchantReference = payment.Order?.MerchantOrderId,
            Status = status,
            RawStatus = raw,
            Amount = Money.FromMinorUnits(amount, currency),
            CapturedAmount = flags.IsAuth && payment.CapturedAmount is { } captured ? Money.FromMinorUnits(captured, currency) : null,
            RefundedAmount = Money.FromMinorUnits(flags.RefundedAmountCents, currency),
            PaymentMethod = method,
            Failure = status == PaymentStatus.Failed ? PaymobMapping.Failure(payment) : null,
            CreatedAt = PaymobMapping.Time(payment.CreatedAt, region),
            ProviderData = new PaymobPaymentData
            {
                OrderId = order.Value,
                TransactionId = payment.Id,
                IntegrationId = payment.IntegrationId,
                SourceType = source?.Type,
                ResponseCode = PaymobMapping.DataText(payment.Data, "txn_response_code"),
                Is3DSecure = payment.Is3DSecure,
            },
        };
    }

    private static PaymentResult<PaymentDetails> Unpaid(long orderId, PaymobOrder order, PaymobRegion region)
    {
        if (order.AmountCents is not { } amount || !Currency.TryFromCode(order.Currency, out var currency))
        {
            return new PaymentError { Code = PaymentErrorCode.ProviderError, Message = "Paymob returned the order without a usable amount and currency." };
        }

        string raw = string.IsNullOrWhiteSpace(order.PaymentStatus) ? "UNPAID" : order.PaymentStatus;
        return new PaymentDetails
        {
            ProviderPaymentId = orderId.ToString(CultureInfo.InvariantCulture),
            MerchantReference = order.MerchantOrderId,

            // Without a transaction there is nothing to have succeeded or failed: the customer hasn't paid yet.
            Status = raw.Equals("UNPAID", StringComparison.OrdinalIgnoreCase) ? PaymentStatus.Pending : PaymentStatus.Unknown,
            RawStatus = raw,
            Amount = Money.FromMinorUnits(amount, currency),
            RefundedAmount = Money.Zero(currency),
            CreatedAt = PaymobMapping.Time(order.CreatedAt, region),
            ProviderData = new PaymobPaymentData { OrderId = orderId },
        };
    }

    /// <summary>An inquiry's answer: the order's payment transaction, or <see langword="null"/> when no one has tried to pay.</summary>
    private sealed record Inquiry(PaymobTransaction? Payment);

    [LoggerMessage(EventId = 3201, Level = LogLevel.Warning, Message = "Paymob account {Account} reported transaction flags PayGate has no mapping for: {RawStatus}. It is reported as Unknown.")]
    private static partial void LogUnknownStatus(ILogger logger, string account, string rawStatus);
}
