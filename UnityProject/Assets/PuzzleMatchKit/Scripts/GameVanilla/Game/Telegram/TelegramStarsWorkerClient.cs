using System;
using System.Collections;

using UnityEngine;
using UnityEngine.Networking;

namespace GameVanilla.Game.Telegram
{
    /// <summary>
    /// Default URL configuration for Telegram Stars and Online Wallet Worker clients.
    /// </summary>
    public static class TelegramStarsWorkerConfiguration
    {
        public const string WorkerBaseUrl = "https://puzzle-match-telegram-stars.local-yany.workers.dev";
    }

    public sealed class TelegramStarsWorkerClientConfiguration
    {
        public static readonly TelegramStarsWorkerClientConfiguration Default =
            new TelegramStarsWorkerClientConfiguration(TelegramStarsWorkerConfiguration.WorkerBaseUrl);

        public string WorkerBaseUrl { get; }

        public TelegramStarsWorkerClientConfiguration(string workerBaseUrl)
        {
            WorkerBaseUrl = workerBaseUrl;
        }
    }

    public enum TelegramStarsWorkerStatus
    {
        Paid,
        NotPaid,
        NotFound,
        Unauthorized,
        Forbidden,
        ServerError,
        NetworkError,
        InvalidResponse,
        InvalidOrderId,
        BridgeError,
        Busy,
        NotConfigured,
        UnexpectedError,
        Cancelled
    }

    /// <summary>
    /// Validated paid order data returned by GET /payment-status.
    /// This is read-only payment information; the client does not grant any rewards.
    /// </summary>
    public sealed class TelegramStarsPaidOrder
    {
        internal TelegramStarsPaidOrder(string orderId, string productId, string currency, int priceStars,
            string grantType, int grantAmount, string status)
        {
            OrderId = orderId;
            ProductId = productId;
            Currency = currency;
            PriceStars = priceStars;
            GrantType = grantType;
            GrantAmount = grantAmount;
            Status = status;
        }

        public string OrderId { get; }
        public string ProductId { get; }
        public string Currency { get; }
        public int PriceStars { get; }
        public string GrantType { get; }
        public int GrantAmount { get; }
        public string Status { get; }
    }

    /// <summary>
    /// Structured result of a Telegram Stars Worker payment-status request.
    /// Never contains Telegram initData or the Authorization header.
    /// </summary>
    public sealed class TelegramStarsWorkerResult
    {
        private TelegramStarsWorkerResult(TelegramStarsWorkerStatus status, string orderId, int httpStatusCode,
            string orderStatus, TelegramStarsPaidOrder paidOrder, string error)
        {
            Status = status;
            OrderId = orderId;
            HttpStatusCode = httpStatusCode;
            OrderStatus = orderStatus;
            PaidOrder = paidOrder;
            Error = error;
        }

        public TelegramStarsWorkerStatus Status { get; }
        public string OrderId { get; }
        public int HttpStatusCode { get; }

        /// <summary>
        /// Validated server order status for Paid and NotPaid results; null for errors.
        /// </summary>
        public string OrderStatus { get; }

        /// <summary>
        /// Validated paid order details. Non-null only when Status is Paid.
        /// </summary>
        public TelegramStarsPaidOrder PaidOrder { get; }

        public string Error { get; }

        public bool IsPaid => Status == TelegramStarsWorkerStatus.Paid && PaidOrder != null;

        public bool HasValidStatusResponse =>
            Status == TelegramStarsWorkerStatus.Paid ||
            Status == TelegramStarsWorkerStatus.NotPaid;

        internal static TelegramStarsWorkerResult Paid(string orderId, int httpStatusCode,
            TelegramStarsPaidOrder paidOrder)
        {
            return new TelegramStarsWorkerResult(TelegramStarsWorkerStatus.Paid, orderId, httpStatusCode,
                paidOrder.Status, paidOrder, null);
        }

        internal static TelegramStarsWorkerResult NotPaid(string orderId, int httpStatusCode, string orderStatus)
        {
            return new TelegramStarsWorkerResult(TelegramStarsWorkerStatus.NotPaid, orderId, httpStatusCode,
                orderStatus, null, null);
        }

        internal static TelegramStarsWorkerResult Failed(TelegramStarsWorkerStatus status, string orderId,
            int httpStatusCode, string error)
        {
            if (status == TelegramStarsWorkerStatus.Paid)
            {
                status = TelegramStarsWorkerStatus.UnexpectedError;
                error = "A paid result must come from a validated payment-status response.";
            }

            return new TelegramStarsWorkerResult(status, orderId, httpStatusCode, null, null, error);
        }

        public override string ToString()
        {
            return nameof(TelegramStarsWorkerResult) + "(" + Status + ", http=" + HttpStatusCode +
                   ", orderId=" + (OrderId ?? "<null>") + ")";
        }
    }

    [Serializable]
    internal sealed class TelegramStarsPaymentStatusResponseDto
    {
        public TelegramStarsPaymentOrderDto order = null;
    }

    [Serializable]
    internal sealed class TelegramStarsPaymentOrderDto
    {
        public string orderId = null;
        public string productId = null;
        public TelegramStarsPaymentGrantDto grant = null;
        public string currency = null;
        public int priceStars = 0;
        public string status = null;
    }

    [Serializable]
    internal sealed class TelegramStarsPaymentGrantDto
    {
        public string type = null;
        public int amount = 0;
    }

    /// <summary>
    /// Read-only client for GET /payment-status of the Telegram Stars Worker.
    /// It obtains initData on demand through TelegramWebAppBridge, sends an authorized GET,
    /// validates the response, and releases the request and initData after completion.
    /// The client never grants rewards and never calls other Worker endpoints.
    /// </summary>
    public sealed class TelegramStarsWorkerClient : MonoBehaviour
    {
        private const string PaymentStatusPath = "/payment-status";
        private const string AuthorizationHeaderName = "Authorization";
        private const string AuthorizationPrefix = "tma ";
        private const string ExpectedCurrency = "XTR";
        private const string PaidOrderStatus = "paid";
        private const string PendingOrderStatus = "pending";
        private const string DeliveredOrderStatus = "delivered";
        private const int RequestTimeoutSeconds = 20;
        private const int MaxResponseBodyLength = 64 * 1024;

        private static readonly string[] PlaceholderMarkers =
        {
            "YOUR-WORKER-NAME",
            "YOUR-SUBDOMAIN",
            "ВАШ-WORKER"
        };

        private bool requestInProgress;
        private bool waitingForInitData;
        private int currentRequestId;
        private int nextRequestId;
        private Action<TelegramStarsWorkerResult> pendingCallback;
        private string pendingOrderId;
        private Uri pendingEndpoint;
        private Coroutine activeCoroutine;
        private UnityWebRequest activeWebRequest;
        private TelegramStarsWorkerClientConfiguration workerConfiguration =
            TelegramStarsWorkerClientConfiguration.Default;

        public bool IsBusy => requestInProgress;

        public void ConfigureWorker(TelegramStarsWorkerClientConfiguration configuration)
        {
            if (configuration == null)
            {
                throw new ArgumentNullException(nameof(configuration));
            }

            if (requestInProgress)
            {
                throw new InvalidOperationException("Cannot configure the Worker while a request is in progress.");
            }

            workerConfiguration = configuration;
        }

        public static bool IsConfigured
        {
            get
            {
                Uri baseUri;
                string error;
                return TryValidateWorkerBaseUrl(TelegramStarsWorkerConfiguration.WorkerBaseUrl, out baseUri, out error);
            }
        }

        /// <summary>
        /// Requests the payment status for the given order.
        /// Exactly one callback invocation is made for every accepted call. Rejections made before
        /// any state is stored (Busy, InvalidOrderId, NotConfigured) invoke the callback synchronously.
        /// </summary>
        /// <returns>
        /// True when the request was accepted and is waiting for bridge/HTTP completion;
        /// false when it was rejected or failed synchronously.
        /// </returns>
        public bool RequestPaymentStatus(string orderId, Action<TelegramStarsWorkerResult> callback)
        {
            if (callback == null)
            {
                throw new ArgumentNullException(nameof(callback));
            }

            if (requestInProgress)
            {
                callback(TelegramStarsWorkerResult.Failed(TelegramStarsWorkerStatus.Busy, orderId, 0,
                    "Another payment status request is already in progress."));
                return false;
            }

            if (!IsValidOrderId(orderId))
            {
                callback(TelegramStarsWorkerResult.Failed(TelegramStarsWorkerStatus.InvalidOrderId, orderId, 0,
                    "orderId is missing or invalid."));
                return false;
            }

            Uri endpoint;
            string configError;
            if (!TryBuildPaymentStatusUri(workerConfiguration.WorkerBaseUrl, orderId,
                    out endpoint, out configError))
            {
                callback(TelegramStarsWorkerResult.Failed(TelegramStarsWorkerStatus.NotConfigured, orderId, 0,
                    configError ?? "Worker base URL is not configured."));
                return false;
            }

            var requestId = ++nextRequestId;
            currentRequestId = requestId;
            pendingOrderId = orderId;
            pendingEndpoint = endpoint;
            pendingCallback = callback;
            waitingForInitData = true;
            requestInProgress = true;
            activeCoroutine = null;
            DisposeActiveWebRequest();

            bool bridgeAccepted;
            try
            {
                bridgeAccepted = TelegramWebAppBridge.RequestInitData(OnTelegramInitDataReceived);
            }
            catch (Exception)
            {
                AbortActiveTransport();
                CompleteRequestIfCurrent(requestId, TelegramStarsWorkerResult.Failed(
                    TelegramStarsWorkerStatus.BridgeError, orderId, 0,
                    "Could not request Telegram initData from the bridge."));
                return false;
            }

            if (requestInProgress && currentRequestId == requestId && waitingForInitData && !bridgeAccepted)
            {
                CompleteRequestIfCurrent(requestId, TelegramStarsWorkerResult.Failed(
                    TelegramStarsWorkerStatus.BridgeError, orderId, 0,
                    "Telegram initData could not be obtained from the bridge."));
                return false;
            }

            return requestInProgress && currentRequestId == requestId;
        }

        /// <summary>
        /// Cancels an in-flight request and invokes its callback once with Cancelled.
        /// Does nothing when no request is active.
        /// </summary>
        public void CancelPendingRequest()
        {
            CancelPendingRequestInternal();
        }

        private void OnDisable()
        {
            CancelPendingRequestInternal();
        }

        private void OnDestroy()
        {
            CancelPendingRequestInternal();
        }

        private void OnTelegramInitDataReceived(TelegramWebAppInitDataResult bridgeResult)
        {
            if (!requestInProgress || !waitingForInitData)
            {
                // A stale or duplicate bridge callback: discard any initData immediately.
                return;
            }

            var requestId = currentRequestId;
            var orderId = pendingOrderId;
            var endpoint = pendingEndpoint;
            pendingEndpoint = null;
            waitingForInitData = false;

            if (bridgeResult == null)
            {
                CompleteRequestIfCurrent(requestId, TelegramStarsWorkerResult.Failed(
                    TelegramStarsWorkerStatus.BridgeError, orderId, 0,
                    "The Telegram bridge returned no initData result."));
                return;
            }

            if (!bridgeResult.IsSuccess)
            {
                var status = bridgeResult.Status == TelegramWebAppInitDataStatus.Busy
                    ? TelegramStarsWorkerStatus.Busy
                    : TelegramStarsWorkerStatus.BridgeError;
                if (requestInProgress && currentRequestId == requestId)
                {
                    CompleteRequestIfCurrent(requestId, TelegramStarsWorkerResult.Failed(
                        status, orderId, 0, GetBridgeErrorMessage(bridgeResult.Status)));
                }

                return;
            }

            var initData = bridgeResult.InitData;
            if (string.IsNullOrWhiteSpace(initData))
            {
                CompleteRequestIfCurrent(requestId, TelegramStarsWorkerResult.Failed(
                    TelegramStarsWorkerStatus.BridgeError, orderId, 0,
                    "Telegram WebApp initData is unavailable or empty."));
                return;
            }

            UnityWebRequest webRequest = null;
            try
            {
                webRequest = UnityWebRequest.Get(endpoint.AbsoluteUri);
                webRequest.SetRequestHeader(AuthorizationHeaderName, AuthorizationPrefix + initData);
                webRequest.timeout = RequestTimeoutSeconds;
                // Do not forward the Authorization header to a redirected location.
                webRequest.redirectLimit = 0;
            }
            catch (Exception)
            {
                initData = null;
                if (webRequest != null)
                {
                    webRequest.Dispose();
                }

                if (requestInProgress && currentRequestId == requestId)
                {
                    CompleteRequestIfCurrent(requestId, TelegramStarsWorkerResult.Failed(
                        TelegramStarsWorkerStatus.UnexpectedError, orderId, 0,
                        "Could not create the payment status request."));
                }

                return;
            }

            // initData is now held only by the request header until the request is disposed.
            initData = null;
            activeWebRequest = webRequest;

            Coroutine coroutine = null;
            try
            {
                coroutine = StartCoroutine(SendPaymentStatusRequest(requestId, orderId, webRequest));
            }
            catch (Exception)
            {
                AbortActiveTransport();
                if (requestInProgress && currentRequestId == requestId)
                {
                    CompleteRequestIfCurrent(requestId, TelegramStarsWorkerResult.Failed(
                        TelegramStarsWorkerStatus.UnexpectedError, orderId, 0,
                        "Could not start the payment status request."));
                }

                return;
            }

            if (!requestInProgress || currentRequestId != requestId)
            {
                return;
            }

            if (coroutine == null)
            {
                AbortActiveTransport();
                CompleteRequestIfCurrent(requestId, TelegramStarsWorkerResult.Failed(
                    TelegramStarsWorkerStatus.UnexpectedError, orderId, 0,
                    "Could not start the payment status request."));
                return;
            }

            activeCoroutine = coroutine;
        }

        private IEnumerator SendPaymentStatusRequest(int requestId, string orderId, UnityWebRequest webRequest)
        {
            UnityWebRequestAsyncOperation operation;
            try
            {
                operation = webRequest.SendWebRequest();
            }
            catch (Exception)
            {
                operation = null;
            }

            if (operation == null)
            {
                DisposeActiveWebRequest();
                CompleteRequestIfCurrent(requestId, TelegramStarsWorkerResult.Failed(
                    TelegramStarsWorkerStatus.NetworkError, orderId, 0,
                    "Could not start the payment status request."));
                yield break;
            }

            yield return operation;

            TelegramStarsWorkerResult result;
            try
            {
                result = BuildResultFromCompletedRequest(orderId, webRequest);
            }
            catch (Exception)
            {
                result = TelegramStarsWorkerResult.Failed(TelegramStarsWorkerStatus.UnexpectedError, orderId, 0,
                    "Payment status response processing failed.");
            }
            finally
            {
                DisposeActiveWebRequest();
            }

            CompleteRequestIfCurrent(requestId, result);
        }

        private static TelegramStarsWorkerResult BuildResultFromCompletedRequest(string orderId,
            UnityWebRequest webRequest)
        {
            var responseCode = webRequest.responseCode;
            var statusCode = responseCode > int.MaxValue ? 0 : (int)responseCode;

            if (responseCode == 0 ||
                webRequest.result == UnityWebRequest.Result.ConnectionError ||
                webRequest.result == UnityWebRequest.Result.DataProcessingError)
            {
                return TelegramStarsWorkerResult.Failed(TelegramStarsWorkerStatus.NetworkError, orderId, statusCode,
                    "The payment status request failed due to a network or transport error.");
            }

            var body = webRequest.downloadHandler != null ? webRequest.downloadHandler.text : null;
            return ParsePaymentStatusResponse(orderId, statusCode, body);
        }

        private void CompleteRequestIfCurrent(int requestId, TelegramStarsWorkerResult result)
        {
            if (!requestInProgress || requestId != currentRequestId)
            {
                return;
            }

            var callback = pendingCallback;
            ClearRequestState();

            if (callback != null)
            {
                callback(result);
            }
        }

        private void CancelPendingRequestInternal()
        {
            if (!requestInProgress)
            {
                return;
            }

            var requestId = currentRequestId;
            var orderId = pendingOrderId;
            AbortActiveTransport();
            CompleteRequestIfCurrent(requestId, TelegramStarsWorkerResult.Failed(
                TelegramStarsWorkerStatus.Cancelled, orderId, 0,
                "The payment status request was cancelled."));
        }

        private void AbortActiveTransport()
        {
            var coroutine = activeCoroutine;
            activeCoroutine = null;
            if (coroutine != null)
            {
                try
                {
                    StopCoroutine(coroutine);
                }
                catch (Exception)
                {
                    // The coroutine may already have finished; cleanup continues below.
                }
            }

            DisposeActiveWebRequest();
        }

        private void DisposeActiveWebRequest()
        {
            var request = activeWebRequest;
            activeWebRequest = null;
            if (request == null)
            {
                return;
            }

            try
            {
                request.Dispose();
            }
            catch (Exception)
            {
                // Disposal is best-effort cleanup and must not leave the client Busy.
            }
        }

        private void ClearRequestState()
        {
            requestInProgress = false;
            waitingForInitData = false;
            pendingCallback = null;
            pendingOrderId = null;
            pendingEndpoint = null;
            activeCoroutine = null;
        }

        /// <summary>
        /// Validates an orderId using the same rules as the local reward journal.
        /// </summary>
        public static bool IsValidOrderId(string orderId)
        {
            return TelegramRewardJournal.IsValidOrderId(orderId);
        }

        /// <summary>
        /// Builds https://<worker-base>/payment-status?order_id=<url-encoded orderId>.
        /// The base URL must be an absolute HTTPS URL without a placeholder, credentials, query,
        /// or fragment. Returns false for invalid configuration or an invalid orderId.
        /// </summary>
        public static bool TryBuildPaymentStatusUri(string workerBaseUrl, string orderId, out Uri requestUri,
            out string error)
        {
            requestUri = null;

            if (!IsValidOrderId(orderId))
            {
                error = "orderId is missing or invalid.";
                return false;
            }

            Uri baseUri;
            if (!TryValidateWorkerBaseUrl(workerBaseUrl, out baseUri, out error))
            {
                return false;
            }

            var endpoint = baseUri.AbsoluteUri.TrimEnd('/') + PaymentStatusPath +
                           "?order_id=" + Uri.EscapeDataString(orderId);
            if (!Uri.TryCreate(endpoint, UriKind.Absolute, out requestUri))
            {
                requestUri = null;
                error = "The worker payment status URL could not be constructed.";
                return false;
            }

            error = null;
            return true;
        }

        /// <summary>
        /// Maps an HTTP status code and response body to a structured result.
        /// HTTP 200 is never treated as paid without a valid paid order payload.
        /// </summary>
        public static TelegramStarsWorkerResult ParsePaymentStatusResponse(string requestedOrderId,
            int httpStatusCode, string responseBody)
        {
            if (!IsValidOrderId(requestedOrderId))
            {
                return TelegramStarsWorkerResult.Failed(TelegramStarsWorkerStatus.InvalidOrderId, requestedOrderId,
                    0, "orderId is missing or invalid.");
            }

            if (httpStatusCode <= 0)
            {
                return TelegramStarsWorkerResult.Failed(TelegramStarsWorkerStatus.NetworkError, requestedOrderId, 0,
                    "No HTTP response was received from the worker.");
            }

            switch (httpStatusCode)
            {
                case 200:
                    return ParsePaymentStatusBody(requestedOrderId, responseBody);
                case 401:
                    return TelegramStarsWorkerResult.Failed(TelegramStarsWorkerStatus.Unauthorized, requestedOrderId,
                        401, "The worker rejected Telegram authorization.");
                case 403:
                    return TelegramStarsWorkerResult.Failed(TelegramStarsWorkerStatus.Forbidden, requestedOrderId,
                        403, "The worker rejected the request origin.");
                case 404:
                    return TelegramStarsWorkerResult.Failed(TelegramStarsWorkerStatus.NotFound, requestedOrderId,
                        404, "The order was not found for this Telegram user.");
            }

            if (httpStatusCode >= 500 && httpStatusCode <= 599)
            {
                return TelegramStarsWorkerResult.Failed(TelegramStarsWorkerStatus.ServerError, requestedOrderId,
                    httpStatusCode, "The worker returned a server error (" + httpStatusCode + ").");
            }

            if (httpStatusCode >= 200 && httpStatusCode <= 299)
            {
                return TelegramStarsWorkerResult.Failed(TelegramStarsWorkerStatus.InvalidResponse, requestedOrderId,
                    httpStatusCode, "The worker returned an unexpected success status (" + httpStatusCode + ").");
            }

            return TelegramStarsWorkerResult.Failed(TelegramStarsWorkerStatus.UnexpectedError, requestedOrderId,
                httpStatusCode, "The worker returned an unexpected HTTP status (" + httpStatusCode + ").");
        }

        private static TelegramStarsWorkerResult ParsePaymentStatusBody(string requestedOrderId, string responseBody)
        {
            if (string.IsNullOrWhiteSpace(responseBody))
            {
                return InvalidResponse(requestedOrderId, 200, "The payment status response body is empty.");
            }

            if (responseBody.Length > MaxResponseBodyLength)
            {
                return InvalidResponse(requestedOrderId, 200, "The payment status response body is too large.");
            }

            TelegramStarsPaymentStatusResponseDto response;
            try
            {
                response = JsonUtility.FromJson<TelegramStarsPaymentStatusResponseDto>(responseBody);
            }
            catch (Exception)
            {
                return InvalidResponse(requestedOrderId, 200, "The payment status response is not valid JSON.");
            }

            if (response == null || response.order == null)
            {
                return InvalidResponse(requestedOrderId, 200,
                    "The payment status response does not contain an order object.");
            }

            var order = response.order;
            if (string.IsNullOrEmpty(order.orderId) ||
                !string.Equals(order.orderId, requestedOrderId, StringComparison.Ordinal))
            {
                return InvalidResponse(requestedOrderId, 200,
                    "The payment status response orderId does not match the requested order.");
            }

            if (!IsValidOrderStatus(order.status))
            {
                return InvalidResponse(requestedOrderId, 200,
                    "The payment status response does not contain a valid order status.");
            }

            if (!string.Equals(order.status, PaidOrderStatus, StringComparison.Ordinal))
            {
                // Do not read or expose grant fields from a non-paid response.
                return TelegramStarsWorkerResult.NotPaid(requestedOrderId, 200, order.status);
            }

            if (!MatchesWorkerCatalog(order))
            {
                return InvalidResponse(requestedOrderId, 200,
                    "The paid order response does not match the Worker product catalog.");
            }

            var paidOrder = new TelegramStarsPaidOrder(order.orderId, order.productId, order.currency,
                order.priceStars, order.grant.type, order.grant.amount, order.status);
            return TelegramStarsWorkerResult.Paid(requestedOrderId, 200, paidOrder);
        }

        private static TelegramStarsWorkerResult InvalidResponse(string orderId, int httpStatusCode, string error)
        {
            return TelegramStarsWorkerResult.Failed(TelegramStarsWorkerStatus.InvalidResponse, orderId,
                httpStatusCode, error);
        }

        private static bool IsValidOrderStatus(string status)
        {
            switch (status)
            {
                case PendingOrderStatus:
                case PaidOrderStatus:
                case DeliveredOrderStatus:
                    return true;
                default:
                    return false;
            }
        }

        private static bool MatchesWorkerCatalog(TelegramStarsPaymentOrderDto order)
        {
            if (order == null || order.grant == null)
            {
                return false;
            }

            switch (order.productId)
            {
                case "coins_150":
                    return MatchesCatalogProduct(order, "coins", 150, 1);
                case "coins_400":
                    return MatchesCatalogProduct(order, "coins", 400, 2);
                case "coins_950":
                    return MatchesCatalogProduct(order, "coins", 950, 3);
                case "coins_1200":
                    return MatchesCatalogProduct(order, "coins", 1200, 5);
                case "coins_3600":
                    return MatchesCatalogProduct(order, "coins", 3600, 8);
                default:
                    return false;
            }
        }

        private static bool MatchesCatalogProduct(TelegramStarsPaymentOrderDto order, string expectedGrantType,
            int expectedGrantAmount, int expectedPriceStars)
        {
            return string.Equals(order.grant.type, expectedGrantType, StringComparison.Ordinal) &&
                   order.grant.amount == expectedGrantAmount &&
                   string.Equals(order.currency, ExpectedCurrency, StringComparison.Ordinal) &&
                   order.priceStars == expectedPriceStars;
        }

        internal static bool TryValidateWorkerBaseUrl(string workerBaseUrl, out Uri baseUri, out string error)
        {
            baseUri = null;

            if (string.IsNullOrWhiteSpace(workerBaseUrl))
            {
                error = "Worker base URL is not configured.";
                return false;
            }

            var trimmed = workerBaseUrl.Trim();
            if (ContainsPlaceholder(trimmed))
            {
                error = "Worker base URL still contains a placeholder.";
                return false;
            }

            Uri candidate;
            if (!Uri.TryCreate(trimmed, UriKind.Absolute, out candidate) ||
                !string.Equals(candidate.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase) ||
                string.IsNullOrEmpty(candidate.Host) ||
                !string.IsNullOrEmpty(candidate.UserInfo) ||
                !string.IsNullOrEmpty(candidate.Query) ||
                !string.IsNullOrEmpty(candidate.Fragment))
            {
                error = "Worker base URL must be an absolute HTTPS URL without credentials, query, or fragment.";
                return false;
            }

            baseUri = candidate;
            error = null;
            return true;
        }

        private static bool ContainsPlaceholder(string value)
        {
            for (var i = 0; i < PlaceholderMarkers.Length; i++)
            {
                if (value.IndexOf(PlaceholderMarkers[i], StringComparison.OrdinalIgnoreCase) >= 0)
                {
                    return true;
                }
            }

            return value.IndexOf('<') >= 0 ||
                   value.IndexOf('>') >= 0 ||
                   value.IndexOf('{') >= 0 ||
                   value.IndexOf('}') >= 0;
        }

        private static string GetBridgeErrorMessage(TelegramWebAppInitDataStatus status)
        {
            switch (status)
            {
                case TelegramWebAppInitDataStatus.Busy:
                    return "The Telegram bridge is busy with another initData request.";
                case TelegramWebAppInitDataStatus.TelegramUnavailable:
                    return "window.Telegram.WebApp is unavailable.";
                case TelegramWebAppInitDataStatus.InitDataEmpty:
                    return "Telegram.WebApp.initData is unavailable or empty.";
                case TelegramWebAppInitDataStatus.InvalidArguments:
                    return "The Telegram bridge received invalid target arguments.";
                case TelegramWebAppInitDataStatus.SendFailed:
                    return "Unity SendMessage could not be called from the Telegram bridge.";
                case TelegramWebAppInitDataStatus.NotSupported:
                    return "Telegram WebApp initData is only available in a WebGL player.";
                default:
                    return "The Telegram bridge returned an unexpected error.";
            }
        }
    }
}
