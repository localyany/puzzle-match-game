using System;
using System.Collections;
using System.Globalization;
using System.Text.RegularExpressions;

using UnityEngine;
using UnityEngine.Networking;

namespace GameVanilla.Game.Telegram
{
    public enum TelegramOnlineWalletSyncStatus
    {
        Synced,
        Busy,
        NotConfigured,
        BridgeError,
        NetworkError,
        HttpError,
        InvalidResponse,
        SnapshotRejected,
        Cancelled,
        UnexpectedError
    }

    public sealed class TelegramOnlineWalletSyncResult
    {
        internal TelegramOnlineWalletSyncResult(TelegramOnlineWalletSyncStatus status, int httpStatusCode,
            TelegramOnlineWalletSnapshotResult? snapshotResult, string error)
        {
            Status = status;
            HttpStatusCode = httpStatusCode;
            SnapshotResult = snapshotResult;
            Error = error;
        }

        public TelegramOnlineWalletSyncStatus Status { get; }
        public int HttpStatusCode { get; }
        public TelegramOnlineWalletSnapshotResult? SnapshotResult { get; }
        public string Error { get; }
        public bool IsSuccess => Status == TelegramOnlineWalletSyncStatus.Synced;
    }

    /// <summary>
    /// Read-only client for the authenticated GET /wallet/sync endpoint.
    /// It never grants or spends Online Coins.
    /// </summary>
    public sealed class TelegramOnlineWalletSyncClient : MonoBehaviour
    {
        private const string WalletSyncPath = "/wallet/sync";
        private const string AuthorizationHeaderName = "Authorization";
        private const string AuthorizationPrefix = "tma ";
        private const int RequestTimeoutSeconds = 20;
        private const int MaxResponseBodyLength = 64 * 1024;
        private const long MaxSafeJsonInteger = 9007199254740991L;

        private static readonly Regex WalletResponsePattern = new Regex(
            @"^\s*\{\s*""wallet""\s*:\s*\{\s*(?:""balance""\s*:\s*(?<balanceFirst>0|[1-9][0-9]*)\s*,\s*""version""\s*:\s*(?<versionFirst>0|[1-9][0-9]*)|""version""\s*:\s*(?<versionSecond>0|[1-9][0-9]*)\s*,\s*""balance""\s*:\s*(?<balanceSecond>0|[1-9][0-9]*))\s*\}\s*\}\s*$",
            RegexOptions.CultureInvariant);

        private bool requestInProgress;
        private bool waitingForInitData;
        private int currentRequestId;
        private int nextRequestId;
        private TelegramOnlineWallet pendingWallet;
        private Action<TelegramOnlineWalletSyncResult> pendingCallback;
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

        /// <summary>
        /// Starts one authenticated wallet synchronization on the Unity main thread.
        /// Accepted requests complete through callback. Synchronous rejections also invoke
        /// the callback and return false.
        /// </summary>
        public bool RequestSync(TelegramOnlineWallet wallet, Action<TelegramOnlineWalletSyncResult> callback)
        {
            if (callback == null)
            {
                throw new ArgumentNullException(nameof(callback));
            }

            if (requestInProgress)
            {
                callback(Failed(TelegramOnlineWalletSyncStatus.Busy, 0,
                    "Another Online Wallet synchronization is already in progress."));
                return false;
            }

            if (wallet == null)
            {
                throw new ArgumentNullException(nameof(wallet));
            }

            Uri endpoint;
            string configError;
            if (!TryBuildWalletSyncUri(workerConfiguration.WorkerBaseUrl, out endpoint, out configError))
            {
                wallet.MarkError(configError);
                callback(Failed(TelegramOnlineWalletSyncStatus.NotConfigured, 0,
                    configError ?? "Worker base URL is not configured."));
                return false;
            }

            var requestId = ++nextRequestId;
            currentRequestId = requestId;
            pendingWallet = wallet;
            pendingCallback = callback;
            pendingEndpoint = endpoint;
            waitingForInitData = true;
            requestInProgress = true;
            activeCoroutine = null;
            DisposeActiveWebRequest();
            wallet.BeginSync();

            bool bridgeAccepted;
            try
            {
                bridgeAccepted = TelegramWebAppBridge.RequestInitData(OnTelegramInitDataReceived);
            }
            catch (Exception)
            {
                CompleteRequestIfCurrent(requestId, FailBridge(wallet, null));
                return false;
            }

            if (requestInProgress && currentRequestId == requestId && waitingForInitData && !bridgeAccepted)
            {
                CompleteRequestIfCurrent(requestId, FailBridge(wallet, null));
                return false;
            }

            return requestInProgress && currentRequestId == requestId;
        }

        public void CancelPendingRequest()
        {
            if (!requestInProgress)
            {
                return;
            }

            var requestId = currentRequestId;
            var wallet = pendingWallet;
            AbortActiveTransport();
            if (wallet != null)
            {
                wallet.MarkOffline();
            }

            CompleteRequestIfCurrent(requestId, Failed(TelegramOnlineWalletSyncStatus.Cancelled, 0,
                "The Online Wallet synchronization was cancelled."));
        }

        private void OnDisable()
        {
            CancelPendingRequest();
        }

        private void OnDestroy()
        {
            CancelPendingRequest();
        }

        private void OnTelegramInitDataReceived(TelegramWebAppInitDataResult bridgeResult)
        {
            if (!requestInProgress || !waitingForInitData)
            {
                return;
            }

            var requestId = currentRequestId;
            var wallet = pendingWallet;
            var endpoint = pendingEndpoint;
            waitingForInitData = false;
            pendingEndpoint = null;

            string initData;
            if (!TryGetRawInitData(bridgeResult, out initData))
            {
                CompleteRequestIfCurrent(requestId, FailBridge(wallet, bridgeResult));
                return;
            }

            UnityWebRequest webRequest = null;
            try
            {
                webRequest = CreateRequest(endpoint, initData);
            }
            catch (Exception)
            {
                if (webRequest != null)
                {
                    webRequest.Dispose();
                }

                wallet.MarkError("Could not create the Online Wallet request.");
                CompleteRequestIfCurrent(requestId, Failed(TelegramOnlineWalletSyncStatus.UnexpectedError, 0,
                    "Could not create the Online Wallet request."));
                return;
            }
            finally
            {
                initData = null;
            }

            activeWebRequest = webRequest;
            Coroutine coroutine = null;
            try
            {
                coroutine = StartCoroutine(SendWalletSyncRequest(requestId, wallet, webRequest));
            }
            catch (Exception)
            {
                AbortActiveTransport();
                wallet.MarkError("Could not start the Online Wallet request.");
                CompleteRequestIfCurrent(requestId, Failed(TelegramOnlineWalletSyncStatus.UnexpectedError, 0,
                    "Could not start the Online Wallet request."));
                return;
            }

            if (!requestInProgress || currentRequestId != requestId)
            {
                return;
            }

            if (coroutine == null)
            {
                AbortActiveTransport();
                wallet.MarkError("Could not start the Online Wallet request.");
                CompleteRequestIfCurrent(requestId, Failed(TelegramOnlineWalletSyncStatus.UnexpectedError, 0,
                    "Could not start the Online Wallet request."));
                return;
            }

            activeCoroutine = coroutine;
        }

        private IEnumerator SendWalletSyncRequest(int requestId, TelegramOnlineWallet wallet,
            UnityWebRequest webRequest)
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
                CompleteRequestIfCurrent(requestId,
                    ProcessResponse(wallet, 0, null, true));
                yield break;
            }

            yield return operation;

            TelegramOnlineWalletSyncResult result;
            try
            {
                var responseCode = webRequest.responseCode;
                var statusCode = responseCode > int.MaxValue ? 0 : (int)responseCode;
                var transportError = responseCode == 0 ||
                                     webRequest.result == UnityWebRequest.Result.ConnectionError ||
                                     webRequest.result == UnityWebRequest.Result.DataProcessingError;
                var body = webRequest.downloadHandler != null ? webRequest.downloadHandler.text : null;
                result = ProcessResponse(wallet, statusCode, body, transportError);
            }
            catch (Exception)
            {
                wallet.MarkError("Online Wallet response processing failed.");
                result = Failed(TelegramOnlineWalletSyncStatus.UnexpectedError, 0,
                    "Online Wallet response processing failed.");
            }
            finally
            {
                DisposeActiveWebRequest();
            }

            CompleteRequestIfCurrent(requestId, result);
        }

        internal static TelegramOnlineWalletSyncResult ProcessResponse(TelegramOnlineWallet wallet,
            long httpStatusCode, string responseBody, bool transportError)
        {
            if (wallet == null)
            {
                throw new ArgumentNullException(nameof(wallet));
            }

            if (transportError || httpStatusCode <= 0)
            {
                wallet.MarkOffline();
                return Failed(TelegramOnlineWalletSyncStatus.NetworkError, 0,
                    "The Online Wallet request failed due to a network or transport error.");
            }

            if (httpStatusCode != 200)
            {
                wallet.MarkError("The Worker returned HTTP " + httpStatusCode + ".");
                return Failed(TelegramOnlineWalletSyncStatus.HttpError,
                    httpStatusCode > int.MaxValue ? 0 : (int)httpStatusCode,
                    "The Worker returned an HTTP error (" + httpStatusCode + ").");
            }

            TelegramOnlineWalletSnapshot snapshot;
            string parseError;
            if (!TryParseWalletSyncResponse(responseBody, out snapshot, out parseError))
            {
                wallet.MarkError(parseError);
                return Failed(TelegramOnlineWalletSyncStatus.InvalidResponse, 200, parseError);
            }

            var snapshotResult = wallet.ApplyServerSnapshot(snapshot);
            if (snapshotResult == TelegramOnlineWalletSnapshotResult.Applied ||
                snapshotResult == TelegramOnlineWalletSnapshotResult.AppliedCacheWriteFailed ||
                snapshotResult == TelegramOnlineWalletSnapshotResult.Idempotent)
            {
                return new TelegramOnlineWalletSyncResult(TelegramOnlineWalletSyncStatus.Synced, 200,
                    snapshotResult, null);
            }

            return new TelegramOnlineWalletSyncResult(TelegramOnlineWalletSyncStatus.SnapshotRejected, 200,
                snapshotResult, "The wallet rejected the server snapshot.");
        }

        internal static bool TryBuildWalletSyncUri(string workerBaseUrl, out Uri requestUri, out string error)
        {
            requestUri = null;
            Uri baseUri;
            if (!TelegramStarsWorkerClient.TryValidateWorkerBaseUrl(workerBaseUrl, out baseUri, out error))
            {
                return false;
            }

            requestUri = new Uri(baseUri, WalletSyncPath);
            error = null;
            return true;
        }

        internal static bool TryGetRawInitData(TelegramWebAppInitDataResult bridgeResult, out string initData)
        {
            initData = null;
            if (bridgeResult == null || !bridgeResult.IsSuccess ||
                string.IsNullOrWhiteSpace(bridgeResult.InitData))
            {
                return false;
            }

            initData = bridgeResult.InitData;
            return true;
        }

        internal static bool TryParseWalletSyncResponse(string responseBody,
            out TelegramOnlineWalletSnapshot snapshot, out string error)
        {
            snapshot = null;
            if (string.IsNullOrWhiteSpace(responseBody) || responseBody.Length > MaxResponseBodyLength)
            {
                error = "The wallet response is empty or too large.";
                return false;
            }

            var match = WalletResponsePattern.Match(responseBody);
            if (!match.Success)
            {
                error = "The wallet response does not match the expected JSON contract.";
                return false;
            }

            var balanceText = match.Groups["balanceFirst"].Success
                ? match.Groups["balanceFirst"].Value
                : match.Groups["balanceSecond"].Value;
            var versionText = match.Groups["versionFirst"].Success
                ? match.Groups["versionFirst"].Value
                : match.Groups["versionSecond"].Value;

            long balance;
            long version;
            if (!long.TryParse(balanceText, NumberStyles.None, CultureInfo.InvariantCulture, out balance) ||
                !long.TryParse(versionText, NumberStyles.None, CultureInfo.InvariantCulture, out version) ||
                balance > MaxSafeJsonInteger ||
                version > MaxSafeJsonInteger)
            {
                error = "The wallet response contains values outside the supported numeric range.";
                return false;
            }

            snapshot = new TelegramOnlineWalletSnapshot(balance, version);
            error = null;
            return true;
        }

        internal static UnityWebRequest CreateRequest(Uri endpoint, string initData)
        {
            if (endpoint == null)
            {
                throw new ArgumentNullException(nameof(endpoint));
            }

            if (string.IsNullOrWhiteSpace(initData))
            {
                throw new ArgumentException("Raw Telegram initData is required.", nameof(initData));
            }

            UnityWebRequest request = null;
            try
            {
                request = UnityWebRequest.Get(endpoint.AbsoluteUri);
                request.SetRequestHeader(AuthorizationHeaderName, AuthorizationPrefix + initData);
                request.timeout = RequestTimeoutSeconds;
                request.redirectLimit = 0;
                return request;
            }
            catch
            {
                if (request != null)
                {
                    request.Dispose();
                }

                throw;
            }
        }

        private static TelegramOnlineWalletSyncResult FailBridge(TelegramOnlineWallet wallet,
            TelegramWebAppInitDataResult bridgeResult)
        {
            var offline = bridgeResult == null ||
                          bridgeResult.Status == TelegramWebAppInitDataStatus.NotSupported ||
                          bridgeResult.Status == TelegramWebAppInitDataStatus.TelegramUnavailable ||
                          bridgeResult.Status == TelegramWebAppInitDataStatus.InitDataEmpty;
            const string error = "Telegram WebApp initData is unavailable.";
            if (wallet != null)
            {
                if (offline)
                {
                    wallet.MarkOffline();
                }
                else
                {
                    wallet.MarkError(error);
                }
            }

            return Failed(TelegramOnlineWalletSyncStatus.BridgeError, 0, error);
        }

        private static TelegramOnlineWalletSyncResult Failed(TelegramOnlineWalletSyncStatus status,
            int httpStatusCode, string error)
        {
            return new TelegramOnlineWalletSyncResult(status, httpStatusCode, null, error);
        }

        private void CompleteRequestIfCurrent(int requestId, TelegramOnlineWalletSyncResult result)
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
                    // The coroutine may already have completed.
                }
            }

            DisposeActiveWebRequest();
        }

        private void DisposeActiveWebRequest()
        {
            var request = activeWebRequest;
            activeWebRequest = null;
            if (request != null)
            {
                try
                {
                    request.Dispose();
                }
                catch (Exception)
                {
                    // Cleanup must not leave the client busy.
                }
            }
        }

        private void ClearRequestState()
        {
            requestInProgress = false;
            waitingForInitData = false;
            pendingWallet = null;
            pendingCallback = null;
            pendingEndpoint = null;
            activeCoroutine = null;
        }
    }
}
