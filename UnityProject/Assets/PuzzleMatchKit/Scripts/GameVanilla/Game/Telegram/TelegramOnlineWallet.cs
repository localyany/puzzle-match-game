using System;
using System.Globalization;
using UnityEngine;

namespace GameVanilla.Game.Telegram
{
    public enum TelegramOnlineWalletSyncState
    {
        NotInitialized,
        Syncing,
        Synced,
        Offline,
        Error
    }

    public enum TelegramOnlineWalletSnapshotResult
    {
        Applied,
        AppliedCacheWriteFailed,
        Idempotent,
        InvalidSnapshot,
        OlderVersion,
        InconsistentSnapshot
    }

    /// <summary>
    /// Immutable server snapshot. Its constructor is internal so callers cannot create one
    /// through the public API from arbitrary balance values.
    /// </summary>
    public sealed class TelegramOnlineWalletSnapshot
    {
        internal TelegramOnlineWalletSnapshot(long balance, long version)
        {
            Balance = balance;
            Version = version;
        }

        public long Balance { get; }
        public long Version { get; }
    }

    /// <summary>
    /// Local view and auxiliary cache for the server-owned Online Coins wallet.
    /// Cached values are not considered confirmed until a server snapshot is applied.
    /// This model intentionally has no local credit or debit operations.
    /// </summary>
    public sealed class TelegramOnlineWallet
    {
        public const string BalanceCacheKey = "telegram_online_coins_cache";
        public const string VersionCacheKey = "telegram_online_wallet_version";

        private long balance;
        private long version;
        private bool hasCachedBalance;
        private bool hasAcceptedServerSnapshot;
        private TelegramOnlineWalletSyncState syncState;
        private string lastError;

        public TelegramOnlineWallet()
        {
            LoadCache();
            syncState = TelegramOnlineWalletSyncState.NotInitialized;
        }

        /// <summary>
        /// Cached or server-confirmed value for display only. Never use this property to
        /// authorize a purchase or spend; use TryGetConfirmedBalance instead.
        /// </summary>
        public long CachedBalance => balance;

        /// <summary>
        /// Cached or server-confirmed version for diagnostics and display only.
        /// </summary>
        public long CachedVersion => version;

        /// <summary>
        /// True only after this instance has accepted a server-confirmed snapshot.
        /// A persisted cache alone does not initialize the wallet.
        /// </summary>
        public bool IsInitialized => hasAcceptedServerSnapshot;

        public bool HasAcceptedServerSnapshot => hasAcceptedServerSnapshot;

        /// <summary>
        /// Indicates that a locally cached value is available, not that it is server-confirmed.
        /// </summary>
        public bool HasCachedBalance => hasCachedBalance;

        public TelegramOnlineWalletSyncState SyncState => syncState;

        public string LastError => lastError;

        public event Action<long, long> OnOnlineBalanceChanged;
        public event Action<TelegramOnlineWalletSyncState> OnSyncStateChanged;

        /// <summary>
        /// Returns the balance only after this instance has accepted a server snapshot.
        /// Returns false and zero before server confirmation, even when a cache is available.
        /// </summary>
        public bool TryGetConfirmedBalance(out long confirmedBalance)
        {
            if (!hasAcceptedServerSnapshot)
            {
                confirmedBalance = 0;
                return false;
            }

            confirmedBalance = balance;
            return true;
        }

        /// <summary>
        /// Marks that a server synchronization is in progress without changing the cached balance.
        /// </summary>
        public void BeginSync()
        {
            lastError = null;
            SetSyncState(TelegramOnlineWalletSyncState.Syncing);
        }

        /// <summary>
        /// Marks the wallet as offline. Any cached balance remains unconfirmed unless
        /// IsInitialized is already true from a server response during this session.
        /// </summary>
        public void MarkOffline()
        {
            lastError = null;
            SetSyncState(TelegramOnlineWalletSyncState.Offline);
        }

        /// <summary>
        /// Marks synchronization as failed. The cache is retained only for display as stale data.
        /// </summary>
        public void MarkError(string error)
        {
            lastError = string.IsNullOrWhiteSpace(error) ? "Online wallet synchronization failed." : error;
            SetSyncState(TelegramOnlineWalletSyncState.Error);
        }

        /// <summary>
        /// Applies a server-confirmed snapshot. The first snapshot is compared only with
        /// this instance's confirmed state, never with the untrusted PlayerPrefs cache.
        /// The PlayerPrefs values are a best-effort cache only; the accepted server snapshot
        /// remains authoritative for this instance even if writing the cache fails.
        /// </summary>
        public TelegramOnlineWalletSnapshotResult ApplyServerSnapshot(TelegramOnlineWalletSnapshot serverSnapshot)
        {
            if (serverSnapshot == null)
            {
                MarkError("The server wallet snapshot is missing.");
                return TelegramOnlineWalletSnapshotResult.InvalidSnapshot;
            }

            var serverBalance = serverSnapshot.Balance;
            var serverVersion = serverSnapshot.Version;
            if (serverBalance < 0 || serverVersion < 0)
            {
                MarkError("The server wallet snapshot contains a negative balance or version.");
                return TelegramOnlineWalletSnapshotResult.InvalidSnapshot;
            }

            if (hasAcceptedServerSnapshot && serverVersion < version)
            {
                MarkError("The server wallet snapshot is older than the last known wallet version.");
                return TelegramOnlineWalletSnapshotResult.OlderVersion;
            }

            if (hasAcceptedServerSnapshot && serverVersion == version)
            {
                if (serverBalance != balance)
                {
                    MarkError("The server wallet snapshot has a different balance at the same version.");
                    return TelegramOnlineWalletSnapshotResult.InconsistentSnapshot;
                }

                lastError = null;
                SetSyncState(TelegramOnlineWalletSyncState.Synced);
                return TelegramOnlineWalletSnapshotResult.Idempotent;
            }

            var changed = !hasAcceptedServerSnapshot || balance != serverBalance || version != serverVersion;
            var cacheWriteSucceeded = TrySaveCache(serverBalance, serverVersion);

            balance = serverBalance;
            version = serverVersion;
            hasCachedBalance = true;
            hasAcceptedServerSnapshot = true;
            lastError = cacheWriteSucceeded ? null : "The server snapshot was applied, but its local cache could not be saved.";
            SetSyncState(TelegramOnlineWalletSyncState.Synced);

            if (changed)
            {
                var handler = OnOnlineBalanceChanged;
                if (handler != null)
                {
                    handler(balance, version);
                }
            }

            return cacheWriteSucceeded
                ? TelegramOnlineWalletSnapshotResult.Applied
                : TelegramOnlineWalletSnapshotResult.AppliedCacheWriteFailed;
        }

        private void LoadCache()
        {
            var hasBalanceKey = PlayerPrefs.HasKey(BalanceCacheKey);
            var hasVersionKey = PlayerPrefs.HasKey(VersionCacheKey);
            if (!hasBalanceKey && !hasVersionKey)
            {
                return;
            }

            long cachedBalance;
            long cachedVersion;
            if (!hasBalanceKey ||
                !hasVersionKey ||
                !long.TryParse(PlayerPrefs.GetString(BalanceCacheKey, string.Empty),
                    NumberStyles.None, CultureInfo.InvariantCulture, out cachedBalance) ||
                !long.TryParse(PlayerPrefs.GetString(VersionCacheKey, string.Empty),
                    NumberStyles.None, CultureInfo.InvariantCulture, out cachedVersion) ||
                cachedBalance < 0 ||
                cachedVersion < 0)
            {
                ClearInvalidCache();
                return;
            }

            balance = cachedBalance;
            version = cachedVersion;
            hasCachedBalance = true;
        }

        private static bool TrySaveCache(long serverBalance, long serverVersion)
        {
            var balanceText = serverBalance.ToString(CultureInfo.InvariantCulture);
            var versionText = serverVersion.ToString(CultureInfo.InvariantCulture);

            try
            {
                PlayerPrefs.SetString(VersionCacheKey, versionText);
                PlayerPrefs.SetString(BalanceCacheKey, balanceText);
                PlayerPrefs.Save();

                return string.Equals(PlayerPrefs.GetString(VersionCacheKey, string.Empty), versionText,
                           StringComparison.Ordinal) &&
                       string.Equals(PlayerPrefs.GetString(BalanceCacheKey, string.Empty), balanceText,
                           StringComparison.Ordinal);
            }
            catch (Exception)
            {
                return false;
            }
        }

        private static void ClearInvalidCache()
        {
            PlayerPrefs.DeleteKey(BalanceCacheKey);
            PlayerPrefs.DeleteKey(VersionCacheKey);
        }

        private void SetSyncState(TelegramOnlineWalletSyncState newState)
        {
            if (syncState == newState)
            {
                return;
            }

            syncState = newState;
            var handler = OnSyncStateChanged;
            if (handler != null)
            {
                handler(syncState);
            }
        }
    }
}
