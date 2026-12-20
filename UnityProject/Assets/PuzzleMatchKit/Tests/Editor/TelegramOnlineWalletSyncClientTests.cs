using System;
using System.Reflection;

using NUnit.Framework;

using UnityEngine;
using UnityEngine.Networking;

using GameVanilla.Game.Telegram;

namespace GameVanilla.Game.Telegram.Tests
{
    [TestFixture]
    public sealed class TelegramOnlineWalletSyncClientTests
    {
        private bool hadBalanceCache;
        private string originalBalanceCache;
        private bool hadVersionCache;
        private string originalVersionCache;

        [SetUp]
        public void SetUp()
        {
            hadBalanceCache = PlayerPrefs.HasKey(TelegramOnlineWallet.BalanceCacheKey);
            originalBalanceCache = hadBalanceCache
                ? PlayerPrefs.GetString(TelegramOnlineWallet.BalanceCacheKey)
                : null;
            hadVersionCache = PlayerPrefs.HasKey(TelegramOnlineWallet.VersionCacheKey);
            originalVersionCache = hadVersionCache
                ? PlayerPrefs.GetString(TelegramOnlineWallet.VersionCacheKey)
                : null;

            PlayerPrefs.DeleteKey(TelegramOnlineWallet.BalanceCacheKey);
            PlayerPrefs.DeleteKey(TelegramOnlineWallet.VersionCacheKey);
            PlayerPrefs.Save();
        }

        [TearDown]
        public void TearDown()
        {
            RestoreKey(TelegramOnlineWallet.BalanceCacheKey, hadBalanceCache, originalBalanceCache);
            RestoreKey(TelegramOnlineWallet.VersionCacheKey, hadVersionCache, originalVersionCache);
            PlayerPrefs.Save();
        }

        [TestCase("{\"wallet\":{\"balance\":150,\"version\":1}}", 150L, 1L)]
        [TestCase("{\"wallet\":{\"balance\":0,\"version\":0}}", 0L, 0L)]
        [TestCase("{\"wallet\":{\"version\":1,\"balance\":150}}", 150L, 1L)]
        public void ProcessResponse_ValidSnapshotAppliesConfirmedBalance(string body, long balance, long version)
        {
            var wallet = new TelegramOnlineWallet();

            var result = ProcessResponse(wallet, 200, body, false);

            Assert.AreEqual(TelegramOnlineWalletSyncStatus.Synced, result.Status);
            Assert.AreEqual(TelegramOnlineWalletSnapshotResult.Applied, result.SnapshotResult);
            Assert.IsTrue(wallet.TryGetConfirmedBalance(out var confirmedBalance));
            Assert.AreEqual(balance, confirmedBalance);
            Assert.AreEqual(version, wallet.CachedVersion);
        }

        [TestCase("{\"wallet\":null}")]
        [TestCase("{\"other\":{\"balance\":150,\"version\":1}}")]
        [TestCase("{\"wallet\":{}}")]
        [TestCase("{\"wallet\":{\"balance\":150}}")]
        [TestCase("{\"wallet\":{\"version\":1}}")]
        [TestCase("{\"wallet\":{\"balance\":null,\"version\":1}}")]
        [TestCase("{\"wallet\":{\"balance\":150,\"version\":null}}")]
        [TestCase("{\"wallet\":{\"balance\":\"150\",\"version\":1}}")]
        [TestCase("{\"wallet\":{\"balance\":150,\"version\":\"1\"}}")]
        [TestCase("{\"wallet\":{\"balance\":-1,\"version\":1}}")]
        [TestCase("{\"wallet\":{\"balance\":150,\"version\":-1}}")]
        [TestCase("{\"wallet\":{\"balance\":1.5,\"version\":1}}")]
        [TestCase("{\"wallet\":{\"balance\":150,\"version\":1.5}}")]
        [TestCase("{\"wallet\":{\"balance\":9007199254740992,\"version\":1}}")]
        [TestCase("{\"wallet\":{\"balance\":150,\"version\":9007199254740992}}")]
        [TestCase("{\"wallet\":{\"balance\":9223372036854775808,\"version\":1}}")]
        [TestCase("{\"wallet\":{\"balance\":150,\"version\":9223372036854775808}}")]
        [TestCase("not json")]
        [TestCase("")]
        public void ProcessResponse_InvalidBodyDoesNotApplySnapshot(string body)
        {
            var wallet = new TelegramOnlineWallet();
            var notifications = 0;
            wallet.OnOnlineBalanceChanged += (balance, version) => notifications++;

            var result = ProcessResponse(wallet, 200, body, false);

            Assert.AreEqual(TelegramOnlineWalletSyncStatus.InvalidResponse, result.Status);
            Assert.IsFalse(wallet.IsInitialized);
            Assert.IsFalse(wallet.TryGetConfirmedBalance(out var confirmedBalance));
            Assert.AreEqual(0, confirmedBalance);
            Assert.AreEqual(0, notifications);
        }

        [Test]
        public void ProcessResponse_HttpErrorDoesNotApplySnapshot()
        {
            var wallet = new TelegramOnlineWallet();
            var result = ProcessResponse(wallet, 503, "{\"wallet\":{\"balance\":150,\"version\":1}}", false);

            Assert.AreEqual(TelegramOnlineWalletSyncStatus.HttpError, result.Status);
            Assert.AreEqual(503, result.HttpStatusCode);
            Assert.IsFalse(wallet.IsInitialized);
            Assert.IsFalse(wallet.TryGetConfirmedBalance(out var confirmedBalance));
            Assert.AreEqual(0, confirmedBalance);
            Assert.AreEqual(TelegramOnlineWalletSyncState.Error, wallet.SyncState);
        }

        [Test]
        public void ProcessResponse_NetworkErrorLeavesCacheUnconfirmed()
        {
            PlayerPrefs.SetString(TelegramOnlineWallet.BalanceCacheKey, "725");
            PlayerPrefs.SetString(TelegramOnlineWallet.VersionCacheKey, "12");
            var wallet = new TelegramOnlineWallet();

            var result = ProcessResponse(wallet, 0, null, true);

            Assert.AreEqual(TelegramOnlineWalletSyncStatus.NetworkError, result.Status);
            Assert.IsFalse(wallet.IsInitialized);
            Assert.AreEqual(TelegramOnlineWalletSyncState.Offline, wallet.SyncState);
            Assert.IsFalse(wallet.TryGetConfirmedBalance(out var confirmedBalance));
            Assert.AreEqual(0, confirmedBalance);
            Assert.AreEqual(725, wallet.CachedBalance);
        }

        [Test]
        public void ProcessResponse_ErrorAfterPriorSnapshotDoesNotReportItAsFresh()
        {
            var wallet = new TelegramOnlineWallet();
            wallet.ApplyServerSnapshot(CreateSnapshot(725, 12));

            var result = ProcessResponse(wallet, 503, "{\"wallet\":{\"balance\":900,\"version\":13}}", false);

            Assert.AreEqual(TelegramOnlineWalletSyncStatus.HttpError, result.Status);
            Assert.IsFalse(result.IsSuccess);
            Assert.IsTrue(wallet.TryGetConfirmedBalance(out var confirmedBalance));
            Assert.AreEqual(725, confirmedBalance);
            Assert.AreEqual(12, wallet.CachedVersion);
            Assert.AreEqual(TelegramOnlineWalletSyncState.Error, wallet.SyncState);
        }

        [TestCase(null, "Worker base URL is not configured.")]
        [TestCase("", "Worker base URL is not configured.")]
        [TestCase("https://YOUR-WORKER-NAME.YOUR-SUBDOMAIN.workers.dev",
            "Worker base URL still contains a placeholder.")]
        public void RequestSync_WithUnconfiguredUrlReturnsNotConfigured(string workerBaseUrl, string expectedError)
        {
            var host = new GameObject("TelegramOnlineWalletSyncClientTest");
            try
            {
                var client = host.AddComponent<TelegramOnlineWalletSyncClient>();
                client.ConfigureWorker(new TelegramStarsWorkerClientConfiguration(workerBaseUrl));
                var wallet = new TelegramOnlineWallet();
                TelegramOnlineWalletSyncResult result = null;

                var accepted = client.RequestSync(wallet, value => result = value);

                Assert.IsFalse(accepted);
                Assert.IsFalse(client.IsBusy);
                Assert.AreEqual(TelegramOnlineWalletSyncStatus.NotConfigured, result.Status);
                Assert.AreEqual(expectedError, result.Error);
                Assert.AreEqual(TelegramOnlineWalletSyncState.Error, wallet.SyncState);
                Assert.IsFalse(wallet.IsInitialized);
            }
            finally
            {
                UnityEngine.Object.DestroyImmediate(host);
            }
        }

        [Test]
        public void RequestSync_RejectsConcurrentRequest()
        {
            var host = new GameObject("TelegramOnlineWalletSyncClientTest");
            try
            {
                var client = host.AddComponent<TelegramOnlineWalletSyncClient>();
                var wallet = new TelegramOnlineWallet();
                SetPrivateField(client, "requestInProgress", true);
                TelegramOnlineWalletSyncResult result = null;

                var accepted = client.RequestSync(wallet, value => result = value);

                Assert.IsFalse(accepted);
                Assert.AreEqual(TelegramOnlineWalletSyncStatus.Busy, result.Status);
                Assert.IsFalse(wallet.IsInitialized);
                Assert.AreEqual(TelegramOnlineWalletSyncState.NotInitialized, wallet.SyncState);
                SetPrivateField(client, "requestInProgress", false);
            }
            finally
            {
                UnityEngine.Object.DestroyImmediate(host);
            }
        }

        [Test]
        public void BridgeWithoutRawInitDataIsRejected()
        {
            TelegramWebAppInitDataResult bridgeResult = null;
            TelegramWebAppBridge.RequestInitData(result => bridgeResult = result);

            Assert.NotNull(bridgeResult);
            Assert.AreNotEqual(TelegramWebAppInitDataStatus.Success, bridgeResult.Status);
            Assert.IsNull(bridgeResult.InitData);

            var arguments = new object[] { bridgeResult, null };
            var accepted = (bool)InvokePrivateStatic("TryGetRawInitData", arguments);

            Assert.IsFalse(accepted);
            Assert.IsNull(arguments[1]);

            var wallet = new TelegramOnlineWallet();
            var failure = (TelegramOnlineWalletSyncResult)InvokePrivateStatic("FailBridge",
                new object[] { wallet, bridgeResult });

            Assert.AreEqual(TelegramOnlineWalletSyncStatus.BridgeError, failure.Status);
            Assert.IsFalse(wallet.IsInitialized);
            Assert.IsFalse(wallet.TryGetConfirmedBalance(out var confirmedBalance));
            Assert.AreEqual(0, confirmedBalance);
            Assert.AreEqual(TelegramOnlineWalletSyncState.Offline, wallet.SyncState);
        }

        [Test]
        public void TryBuildWalletSyncUri_UsesOnlyTheWalletSyncPath()
        {
            var arguments = new object[] { "https://worker.test/api/", null, null };

            var built = (bool)InvokePrivateStatic("TryBuildWalletSyncUri", arguments);

            Assert.IsTrue(built, arguments[2] as string);
            var uri = (Uri)arguments[1];
            Assert.AreEqual("https", uri.Scheme);
            Assert.AreEqual("worker.test", uri.Host);
            Assert.AreEqual("/wallet/sync", uri.AbsolutePath);
            Assert.AreEqual(string.Empty, uri.Query);
        }

        [Test]
        public void TryBuildWalletSyncUri_RejectsPlaceholderConfiguration()
        {
            var arguments = new object[]
            {
                "https://YOUR-WORKER-NAME.YOUR-SUBDOMAIN.workers.dev",
                null,
                null
            };

            var built = (bool)InvokePrivateStatic("TryBuildWalletSyncUri", arguments);

            Assert.IsFalse(built);
            Assert.IsNull(arguments[1]);
            Assert.IsNotNull(arguments[2]);
        }

        [Test]
        public void CreateRequest_UsesGetAuthorizationOnlyAndDisablesRedirects()
        {
            var uri = new Uri("https://worker.test/wallet/sync");
            var request = (UnityWebRequest)InvokePrivateStatic("CreateRequest",
                new object[] { uri, "raw-init-data" });
            try
            {
                Assert.AreEqual(UnityWebRequest.kHttpVerbGET, request.method);
                Assert.AreEqual(uri.AbsoluteUri, request.url);
                Assert.AreEqual("tma raw-init-data", request.GetRequestHeader("Authorization"));
                Assert.AreEqual(20, request.timeout);
                Assert.AreEqual(0, request.redirectLimit);
                Assert.AreEqual(string.Empty, new Uri(request.url).Query);
            }
            finally
            {
                request.Dispose();
            }
        }

        private static TelegramOnlineWalletSyncResult ProcessResponse(TelegramOnlineWallet wallet,
            long statusCode, string body, bool transportError)
        {
            return (TelegramOnlineWalletSyncResult)InvokePrivateStatic("ProcessResponse",
                new object[] { wallet, statusCode, body, transportError });
        }

        private static object InvokePrivateStatic(string methodName, object[] arguments)
        {
            var method = typeof(TelegramOnlineWalletSyncClient).GetMethod(
                methodName,
                BindingFlags.Static | BindingFlags.NonPublic);
            Assert.NotNull(method, methodName);
            return method.Invoke(null, arguments);
        }

        private static void SetPrivateField(object target, string fieldName, object value)
        {
            var field = target.GetType().GetField(fieldName, BindingFlags.Instance | BindingFlags.NonPublic);
            Assert.NotNull(field, fieldName);
            field.SetValue(target, value);
        }

        private static TelegramOnlineWalletSnapshot CreateSnapshot(long balance, long version)
        {
            var constructor = typeof(TelegramOnlineWalletSnapshot).GetConstructor(
                BindingFlags.Instance | BindingFlags.NonPublic,
                null,
                new[] { typeof(long), typeof(long) },
                null);
            Assert.NotNull(constructor);
            return (TelegramOnlineWalletSnapshot)constructor.Invoke(new object[] { balance, version });
        }

        private static void RestoreKey(string key, bool hadKey, string originalValue)
        {
            if (hadKey)
            {
                PlayerPrefs.SetString(key, originalValue);
            }
            else
            {
                PlayerPrefs.DeleteKey(key);
            }
        }
    }
}
