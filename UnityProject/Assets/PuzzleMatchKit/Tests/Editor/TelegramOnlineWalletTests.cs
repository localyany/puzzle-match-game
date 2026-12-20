using System.Collections.Generic;
using System.Globalization;
using System.Reflection;

using NUnit.Framework;

using UnityEngine;

using GameVanilla.Game.Telegram;

namespace GameVanilla.Game.Telegram.Tests
{
    [TestFixture]
    public sealed class TelegramOnlineWalletTests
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

        [Test]
        public void NewWallet_HasUnknownUnconfirmedBalance()
        {
            var wallet = new TelegramOnlineWallet();

            Assert.AreEqual(0, wallet.CachedBalance);
            Assert.AreEqual(0, wallet.CachedVersion);
            Assert.IsFalse(wallet.IsInitialized);
            Assert.IsFalse(wallet.HasAcceptedServerSnapshot);
            Assert.IsFalse(wallet.HasCachedBalance);
            Assert.AreEqual(TelegramOnlineWalletSyncState.NotInitialized, wallet.SyncState);
        }

        [Test]
        public void LoadedCache_RemainsUnconfirmedUntilServerSnapshotIsApplied()
        {
            PlayerPrefs.SetString(TelegramOnlineWallet.BalanceCacheKey, "725");
            PlayerPrefs.SetString(TelegramOnlineWallet.VersionCacheKey, "12");

            var wallet = new TelegramOnlineWallet();

            Assert.AreEqual(725, wallet.CachedBalance);
            Assert.AreEqual(12, wallet.CachedVersion);
            Assert.IsTrue(wallet.HasCachedBalance);
            Assert.IsFalse(wallet.IsInitialized);
            Assert.IsFalse(wallet.HasAcceptedServerSnapshot);
            Assert.AreEqual(TelegramOnlineWalletSyncState.NotInitialized, wallet.SyncState);
        }

        [TestCase(null, "4")]
        [TestCase("100", null)]
        [TestCase("not-a-number", "4")]
        [TestCase("100", "not-a-number")]
        [TestCase("-1", "4")]
        [TestCase("100", "-1")]
        [TestCase("9223372036854775808", "4")]
        [TestCase("100", "9223372036854775808")]
        public void MissingOrInvalidCache_IsClearedSafely(string balance, string version)
        {
            if (balance != null)
            {
                PlayerPrefs.SetString(TelegramOnlineWallet.BalanceCacheKey, balance);
            }

            if (version != null)
            {
                PlayerPrefs.SetString(TelegramOnlineWallet.VersionCacheKey, version);
            }

            var wallet = new TelegramOnlineWallet();

            Assert.AreEqual(0, wallet.CachedBalance);
            Assert.AreEqual(0, wallet.CachedVersion);
            Assert.IsFalse(wallet.IsInitialized);
            Assert.IsFalse(wallet.HasCachedBalance);
            Assert.IsFalse(PlayerPrefs.HasKey(TelegramOnlineWallet.BalanceCacheKey));
            Assert.IsFalse(PlayerPrefs.HasKey(TelegramOnlineWallet.VersionCacheKey));
        }

        [Test]
        public void ServerSnapshot_UpdatesMemoryCacheAndNotifiesSubscribers()
        {
            var wallet = new TelegramOnlineWallet();
            var notifications = new List<string>();
            wallet.OnOnlineBalanceChanged += (balance, version) =>
                notifications.Add(balance + ":" + version);

            var result = wallet.ApplyServerSnapshot(CreateSnapshot(850, 3));

            Assert.AreEqual(TelegramOnlineWalletSnapshotResult.Applied, result);
            Assert.AreEqual(850, wallet.CachedBalance);
            Assert.AreEqual(3, wallet.CachedVersion);
            Assert.IsTrue(wallet.IsInitialized);
            Assert.IsTrue(wallet.HasAcceptedServerSnapshot);
            Assert.IsTrue(wallet.HasCachedBalance);
            Assert.AreEqual(TelegramOnlineWalletSyncState.Synced, wallet.SyncState);
            Assert.AreEqual("850", PlayerPrefs.GetString(TelegramOnlineWallet.BalanceCacheKey));
            Assert.AreEqual("3", PlayerPrefs.GetString(TelegramOnlineWallet.VersionCacheKey));
            CollectionAssert.AreEqual(new[] { "850:3" }, notifications);
        }

        [Test]
        public void ReapplyingSameSnapshot_IsIdempotent()
        {
            var wallet = new TelegramOnlineWallet();
            var notifications = 0;
            wallet.OnOnlineBalanceChanged += (balance, version) => notifications++;

            Assert.AreEqual(TelegramOnlineWalletSnapshotResult.Applied,
                wallet.ApplyServerSnapshot(CreateSnapshot(850, 3)));
            Assert.AreEqual(TelegramOnlineWalletSnapshotResult.Idempotent,
                wallet.ApplyServerSnapshot(CreateSnapshot(850, 3)));

            Assert.AreEqual(1, notifications);
            Assert.AreEqual(850, wallet.CachedBalance);
            Assert.AreEqual(3, wallet.CachedVersion);
        }

        [Test]
        public void CachedVersion999999_DoesNotBlockFirstServerSnapshotAtVersion12()
        {
            PlayerPrefs.SetString(TelegramOnlineWallet.BalanceCacheKey, "100000");
            PlayerPrefs.SetString(TelegramOnlineWallet.VersionCacheKey, "999999");
            var wallet = new TelegramOnlineWallet();

            var result = wallet.ApplyServerSnapshot(CreateSnapshot(725, 12));

            Assert.AreEqual(TelegramOnlineWalletSnapshotResult.Applied, result);
            Assert.AreEqual(725, wallet.CachedBalance);
            Assert.AreEqual(12, wallet.CachedVersion);
            Assert.IsTrue(wallet.IsInitialized);
            Assert.IsTrue(wallet.HasAcceptedServerSnapshot);
            Assert.IsTrue(wallet.TryGetConfirmedBalance(out var confirmedBalance));
            Assert.AreEqual(725, confirmedBalance);
        }

        [Test]
        public void OlderSnapshot_IsRejectedAfterServerSnapshotWasAccepted()
        {
            var wallet = new TelegramOnlineWallet();
            wallet.ApplyServerSnapshot(CreateSnapshot(850, 12));

            var result = wallet.ApplyServerSnapshot(CreateSnapshot(500, 11));

            Assert.AreEqual(TelegramOnlineWalletSnapshotResult.OlderVersion, result);
            Assert.AreEqual(850, wallet.CachedBalance);
            Assert.AreEqual(12, wallet.CachedVersion);
            Assert.IsTrue(wallet.IsInitialized);
            Assert.AreEqual(TelegramOnlineWalletSyncState.Error, wallet.SyncState);
        }

        [Test]
        public void SameVersionWithDifferentBalance_IsRejectedWithoutChangingStateOrCache()
        {
            var wallet = new TelegramOnlineWallet();
            wallet.ApplyServerSnapshot(CreateSnapshot(850, 3));
            var balanceCacheBefore = PlayerPrefs.GetString(TelegramOnlineWallet.BalanceCacheKey);
            var versionCacheBefore = PlayerPrefs.GetString(TelegramOnlineWallet.VersionCacheKey);
            var notifications = 0;
            wallet.OnOnlineBalanceChanged += (balance, version) => notifications++;

            var result = wallet.ApplyServerSnapshot(CreateSnapshot(500, 3));

            Assert.AreEqual(TelegramOnlineWalletSnapshotResult.InconsistentSnapshot, result);
            Assert.AreEqual(850, wallet.CachedBalance);
            Assert.AreEqual(3, wallet.CachedVersion);
            Assert.IsTrue(wallet.IsInitialized);
            Assert.AreEqual(balanceCacheBefore,
                PlayerPrefs.GetString(TelegramOnlineWallet.BalanceCacheKey));
            Assert.AreEqual(versionCacheBefore,
                PlayerPrefs.GetString(TelegramOnlineWallet.VersionCacheKey));
            Assert.AreEqual(0, notifications);
        }

        [Test]
        public void TryGetConfirmedBalance_ReturnsFalseBeforeServerSnapshot()
        {
            PlayerPrefs.SetString(TelegramOnlineWallet.BalanceCacheKey, "725");
            PlayerPrefs.SetString(TelegramOnlineWallet.VersionCacheKey, "12");
            var wallet = new TelegramOnlineWallet();

            var hasConfirmedBalance = wallet.TryGetConfirmedBalance(out var balance);

            Assert.IsFalse(hasConfirmedBalance);
            Assert.AreEqual(0, balance);
        }

        [Test]
        public void TryGetConfirmedBalance_ReturnsTrueAfterServerSnapshot()
        {
            var wallet = new TelegramOnlineWallet();
            wallet.ApplyServerSnapshot(CreateSnapshot(725, 12));

            var hasConfirmedBalance = wallet.TryGetConfirmedBalance(out var balance);

            Assert.IsTrue(hasConfirmedBalance);
            Assert.AreEqual(725, balance);
        }

        [Test]
        public void LongMaxValueCacheIsParsedButNotConfirmed()
        {
            PlayerPrefs.SetString(TelegramOnlineWallet.BalanceCacheKey,
                long.MaxValue.ToString(CultureInfo.InvariantCulture));
            PlayerPrefs.SetString(TelegramOnlineWallet.VersionCacheKey,
                long.MaxValue.ToString(CultureInfo.InvariantCulture));

            var wallet = new TelegramOnlineWallet();

            Assert.AreEqual(long.MaxValue, wallet.CachedBalance);
            Assert.AreEqual(long.MaxValue, wallet.CachedVersion);
            Assert.IsTrue(wallet.HasCachedBalance);
            Assert.IsFalse(wallet.IsInitialized);
            Assert.IsFalse(wallet.TryGetConfirmedBalance(out var confirmedBalance));
            Assert.AreEqual(0, confirmedBalance);
        }

        [Test]
        public void ServerSnapshotAtLongMaxValues_IsAcceptedWithoutOverflow()
        {
            var wallet = new TelegramOnlineWallet();

            var result = wallet.ApplyServerSnapshot(CreateSnapshot(long.MaxValue, long.MaxValue));

            Assert.AreEqual(TelegramOnlineWalletSnapshotResult.Applied, result);
            Assert.IsTrue(wallet.TryGetConfirmedBalance(out var confirmedBalance));
            Assert.AreEqual(long.MaxValue, confirmedBalance);
            Assert.AreEqual(long.MaxValue, wallet.CachedVersion);
        }

        [Test]
        public void RecreatingWallet_DoesNotTreatPersistedSnapshotAsConfirmed()
        {
            var firstWallet = new TelegramOnlineWallet();
            Assert.AreEqual(TelegramOnlineWalletSnapshotResult.Applied,
                firstWallet.ApplyServerSnapshot(CreateSnapshot(725, 12)));

            var recreatedWallet = new TelegramOnlineWallet();

            Assert.AreEqual(725, recreatedWallet.CachedBalance);
            Assert.AreEqual(12, recreatedWallet.CachedVersion);
            Assert.IsTrue(recreatedWallet.HasCachedBalance);
            Assert.IsFalse(recreatedWallet.IsInitialized);
            Assert.IsFalse(recreatedWallet.HasAcceptedServerSnapshot);
            Assert.IsFalse(recreatedWallet.TryGetConfirmedBalance(out var confirmedBalance));
            Assert.AreEqual(0, confirmedBalance);
        }

        [Test]
        public void NullSnapshot_IsRejected()
        {
            var wallet = new TelegramOnlineWallet();

            var result = wallet.ApplyServerSnapshot(null);

            Assert.AreEqual(TelegramOnlineWalletSnapshotResult.InvalidSnapshot, result);
            Assert.IsFalse(wallet.IsInitialized);
            Assert.IsFalse(wallet.HasCachedBalance);
        }

        [TestCase(-1, 0)]
        [TestCase(0, -1)]
        public void NegativeSnapshot_IsRejected(long balance, long version)
        {
            var wallet = new TelegramOnlineWallet();

            var result = wallet.ApplyServerSnapshot(CreateSnapshot(balance, version));

            Assert.AreEqual(TelegramOnlineWalletSnapshotResult.InvalidSnapshot, result);
            Assert.IsFalse(wallet.IsInitialized);
            Assert.IsFalse(wallet.HasCachedBalance);
            Assert.AreEqual(TelegramOnlineWalletSyncState.Error, wallet.SyncState);
        }

        [Test]
        public void SyncStatesChangeWithoutChangingBalance()
        {
            var wallet = new TelegramOnlineWallet();
            wallet.ApplyServerSnapshot(CreateSnapshot(850, 3));

            wallet.BeginSync();
            Assert.AreEqual(TelegramOnlineWalletSyncState.Syncing, wallet.SyncState);
            wallet.MarkOffline();
            Assert.AreEqual(TelegramOnlineWalletSyncState.Offline, wallet.SyncState);
            wallet.MarkError("test failure");

            Assert.AreEqual(TelegramOnlineWalletSyncState.Error, wallet.SyncState);
            Assert.AreEqual("test failure", wallet.LastError);
            Assert.AreEqual(850, wallet.CachedBalance);
            Assert.AreEqual(3, wallet.CachedVersion);
        }

        [Test]
        public void PublicApiHasNoLocalBalanceMutationOrOfflineCoinDependency()
        {
            var publicMethods = typeof(TelegramOnlineWallet).GetMethods(
                BindingFlags.Instance | BindingFlags.Public | BindingFlags.DeclaredOnly);

            foreach (var method in publicMethods)
            {
                Assert.AreNotEqual("BuyCoins", method.Name);
                Assert.AreNotEqual("SpendCoins", method.Name);
                Assert.AreNotEqual("TrySetExactCoinBalance", method.Name);
            }

            var snapshotConstructor = typeof(TelegramOnlineWalletSnapshot).GetConstructor(
                BindingFlags.Instance | BindingFlags.Public,
                null,
                new[] { typeof(long), typeof(long) },
                null);
            Assert.IsNull(snapshotConstructor);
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
