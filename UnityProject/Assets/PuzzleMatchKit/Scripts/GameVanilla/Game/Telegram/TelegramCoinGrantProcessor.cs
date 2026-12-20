using System;

using UnityEngine;

using GameVanilla.Game.Common;

namespace GameVanilla.Game.Telegram
{
    public enum TelegramCoinGrantStatus
    {
        Granted,
        AlreadyProcessed,
        OrderDataMismatch,
        InvalidRequest,
        Overflow,
        InvalidBalance,
        BlockedByJournal,
        BlockedByNeedsReview,
        BlockedByUnfinishedGrant,
        BalanceUpdateFailed,
        JournalUpdateFailed
    }

    public enum TelegramCoinRecoveryStatus
    {
        NothingToRecover,
        Applied,
        AlreadyApplied,
        NeedsReview,
        BlockedByJournal,
        BalanceUpdateFailed,
        JournalUpdateFailed
    }

    public sealed class TelegramCoinGrantResult
    {
        private TelegramCoinGrantResult(TelegramCoinGrantStatus status, string orderId, string error,
            int coinsBefore, int coinsAfter)
        {
            Status = status;
            OrderId = orderId;
            Error = error;
            CoinsBefore = coinsBefore;
            CoinsAfter = coinsAfter;
        }

        public TelegramCoinGrantStatus Status { get; }
        public string OrderId { get; }
        public string Error { get; }
        public int CoinsBefore { get; }
        public int CoinsAfter { get; }

        public bool IsSuccess =>
            Status == TelegramCoinGrantStatus.Granted ||
            Status == TelegramCoinGrantStatus.AlreadyProcessed;

        internal static TelegramCoinGrantResult Succeeded(TelegramCoinGrantStatus status, string orderId,
            int coinsBefore, int coinsAfter)
        {
            return new TelegramCoinGrantResult(status, orderId, null, coinsBefore, coinsAfter);
        }

        internal static TelegramCoinGrantResult Failed(TelegramCoinGrantStatus status, string orderId, string error,
            int coinsBefore = 0, int coinsAfter = 0)
        {
            return new TelegramCoinGrantResult(status, orderId, error, coinsBefore, coinsAfter);
        }
    }

    public sealed class TelegramCoinRecoveryResult
    {
        private TelegramCoinRecoveryResult(TelegramCoinRecoveryStatus status, string orderId, string error,
            int coinsBefore, int coinsAfter, int currentCoins)
        {
            Status = status;
            OrderId = orderId;
            Error = error;
            CoinsBefore = coinsBefore;
            CoinsAfter = coinsAfter;
            CurrentCoins = currentCoins;
        }

        public TelegramCoinRecoveryStatus Status { get; }
        public string OrderId { get; }
        public string Error { get; }
        public int CoinsBefore { get; }
        public int CoinsAfter { get; }
        public int CurrentCoins { get; }

        internal static TelegramCoinRecoveryResult Succeeded(TelegramCoinRecoveryStatus status, string orderId,
            int coinsBefore, int coinsAfter, int currentCoins)
        {
            return new TelegramCoinRecoveryResult(status, orderId, null, coinsBefore, coinsAfter, currentCoins);
        }

        internal static TelegramCoinRecoveryResult Failed(TelegramCoinRecoveryStatus status, string orderId,
            string error, int currentCoins, int coinsBefore = 0, int coinsAfter = 0)
        {
            return new TelegramCoinRecoveryResult(status, orderId, error, coinsBefore, coinsAfter, currentCoins);
        }
    }

    /// <summary>
    /// Single entry point for granting coins for a Telegram Stars order.
    /// The grant is protected by a write-ahead journal entry and a verified exact balance update.
    /// PlayerPrefs cannot make the journal and balance update atomic across a hard process crash,
    /// so this is a best-effort local safeguard, not a strict exactly-once transaction.
    /// </summary>
    public sealed class TelegramCoinGrantProcessor
    {
        private const string LogPrefix = "[TelegramCoinGrantProcessor]";
        private const string RecoveryObjectName = "TelegramCoinGrantRecovery";

        private readonly CoinsSystem coinsSystem;

        public TelegramCoinGrantProcessor(CoinsSystem coinsSystem)
        {
            this.coinsSystem = coinsSystem ?? throw new ArgumentNullException(nameof(coinsSystem));
        }

        /// <summary>
        /// Recovers an unfinished prepared grant before the first scene Awake is called.
        /// BeforeSceneLoad runs after the first scene objects are loaded into memory but before
        /// their Awake methods, so this executes before PuzzleMatchManager and LivesSystem start.
        /// </summary>
        [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.BeforeSceneLoad)]
        private static void RecoverPreparedGrantsOnStartup()
        {
            GameObject host = null;
            try
            {
                host = new GameObject(RecoveryObjectName);
                var startupCoinsSystem = host.AddComponent<CoinsSystem>();
                var processor = new TelegramCoinGrantProcessor(startupCoinsSystem);
                var result = processor.RecoverPreparedGrants();

                if (result.Status == TelegramCoinRecoveryStatus.NeedsReview ||
                    result.Status == TelegramCoinRecoveryStatus.BlockedByJournal ||
                    result.Status == TelegramCoinRecoveryStatus.BalanceUpdateFailed ||
                    result.Status == TelegramCoinRecoveryStatus.JournalUpdateFailed)
                {
                    Debug.LogWarning(LogPrefix + " Reward recovery requires attention: " +
                                     result.Status + FormatError(result.Error));
                }
            }
            catch (Exception exception)
            {
                Debug.LogError(LogPrefix + " Reward recovery failed: " + exception);
            }
            finally
            {
                if (host != null)
                {
                    UnityEngine.Object.Destroy(host);
                }
            }
        }

        /// <summary>
        /// Grants coins for a paid order exactly once according to the local journal.
        /// </summary>
        public TelegramCoinGrantResult TryGrantCoins(string orderId, string productId, string grantType, int amount)
        {
            string error;
            if (!ValidateRequest(orderId, productId, grantType, amount, out error))
            {
                return TelegramCoinGrantResult.Failed(TelegramCoinGrantStatus.InvalidRequest, orderId, error);
            }

            var journal = TelegramRewardJournal.Load();
            if (!journal.IsWritable)
            {
                return TelegramCoinGrantResult.Failed(TelegramCoinGrantStatus.BlockedByJournal, orderId,
                    journal.LoadError ?? "The reward journal is corrupt or invalid.");
            }

            TelegramRewardJournalEntry existingEntry;
            if (journal.TryGetEntry(orderId, out existingEntry) &&
                existingEntry.state == TelegramRewardJournal.StateApplied)
            {
                return CreateExistingOrderResult(existingEntry, orderId, productId, grantType, amount);
            }

            if (journal.HasPreparedEntry)
            {
                var recovery = RecoverPreparedGrant(journal);
                if (recovery.Status == TelegramCoinRecoveryStatus.NeedsReview)
                {
                    return TelegramCoinGrantResult.Failed(TelegramCoinGrantStatus.BlockedByNeedsReview, orderId,
                        recovery.Error ?? "An unfinished grant requires review.");
                }

                if (recovery.Status == TelegramCoinRecoveryStatus.BlockedByJournal)
                {
                    return TelegramCoinGrantResult.Failed(TelegramCoinGrantStatus.BlockedByJournal, orderId,
                        recovery.Error ?? "The reward journal is corrupt or invalid.");
                }

                if (recovery.Status != TelegramCoinRecoveryStatus.Applied &&
                    recovery.Status != TelegramCoinRecoveryStatus.AlreadyApplied &&
                    recovery.Status != TelegramCoinRecoveryStatus.NothingToRecover)
                {
                    return TelegramCoinGrantResult.Failed(TelegramCoinGrantStatus.BlockedByUnfinishedGrant, orderId,
                        recovery.Error ?? "An unfinished grant could not be recovered.");
                }
            }

            if (journal.HasNeedsReviewEntry)
            {
                return TelegramCoinGrantResult.Failed(TelegramCoinGrantStatus.BlockedByNeedsReview, orderId,
                    "New coin grants are blocked while an order requires review.");
            }

            if (journal.HasPreparedEntry)
            {
                return TelegramCoinGrantResult.Failed(TelegramCoinGrantStatus.BlockedByUnfinishedGrant, orderId,
                    "Another coin grant is still unfinished.");
            }

            if (journal.TryGetEntry(orderId, out existingEntry))
            {
                if (existingEntry.state == TelegramRewardJournal.StateApplied)
                {
                    return CreateExistingOrderResult(existingEntry, orderId, productId, grantType, amount);
                }

                if (existingEntry.state == TelegramRewardJournal.StateNeedsReview)
                {
                    return TelegramCoinGrantResult.Failed(TelegramCoinGrantStatus.BlockedByNeedsReview, orderId,
                        "The order requires manual review.");
                }

                return TelegramCoinGrantResult.Failed(TelegramCoinGrantStatus.BlockedByUnfinishedGrant, orderId,
                    "The order still has an unfinished grant.");
            }

            var beforeCoins = coinsSystem.GetCoinBalance();
            if (beforeCoins < 0)
            {
                return TelegramCoinGrantResult.Failed(TelegramCoinGrantStatus.InvalidBalance, orderId,
                    "The current coin balance is negative.", beforeCoins, beforeCoins);
            }

            var afterCoinsLong = (long)beforeCoins + amount;
            if (afterCoinsLong > int.MaxValue)
            {
                return TelegramCoinGrantResult.Failed(TelegramCoinGrantStatus.Overflow, orderId,
                    "The coin grant amount overflows Int32.", beforeCoins, beforeCoins);
            }

            var afterCoins = (int)afterCoinsLong;

            TelegramRewardJournalEntry preparedEntry;
            if (!journal.TryAddPrepared(orderId, productId, amount, beforeCoins, out preparedEntry, out error))
            {
                return TelegramCoinGrantResult.Failed(TelegramCoinGrantStatus.JournalUpdateFailed, orderId, error,
                    beforeCoins, beforeCoins);
            }

            int actualCoins;
            if (!coinsSystem.TrySetExactCoinBalance(preparedEntry.beforeCoins, preparedEntry.afterCoins,
                    out actualCoins))
            {
                // The prepared entry stays in the journal. If the balance changed unexpectedly,
                // mark it for review so it can never be granted automatically on top of a third balance.
                if (actualCoins != preparedEntry.beforeCoins)
                {
                    string reviewError;
                    journal.TryMarkNeedsReview(orderId, out reviewError);
                }

                return TelegramCoinGrantResult.Failed(TelegramCoinGrantStatus.BalanceUpdateFailed, orderId,
                    "Could not set the exact coin balance. Expected " + preparedEntry.beforeCoins +
                    ", target " + preparedEntry.afterCoins + ", actual " + actualCoins + ".",
                    preparedEntry.beforeCoins, actualCoins);
            }

            if (!journal.TryMarkApplied(orderId, out error))
            {
                // The balance has already been changed, but the journal must be finalized before
                // subscribers are notified. Recovery resolves this state on the next start.
                return TelegramCoinGrantResult.Failed(TelegramCoinGrantStatus.JournalUpdateFailed, orderId, error,
                    preparedEntry.beforeCoins, preparedEntry.afterCoins);
            }

            coinsSystem.NotifyCoinsChanged();

            return TelegramCoinGrantResult.Succeeded(TelegramCoinGrantStatus.Granted, orderId,
                preparedEntry.beforeCoins, preparedEntry.afterCoins);
        }

        /// <summary>
        /// Recovers all prepared entries from the persisted journal.
        /// </summary>
        public TelegramCoinRecoveryResult RecoverPreparedGrants()
        {
            var journal = TelegramRewardJournal.Load();
            if (!journal.IsWritable)
            {
                return TelegramCoinRecoveryResult.Failed(TelegramCoinRecoveryStatus.BlockedByJournal, null,
                    journal.LoadError ?? "The reward journal is corrupt or invalid.", coinsSystem.GetCoinBalance());
            }

            return RecoverPreparedGrant(journal);
        }

        private TelegramCoinRecoveryResult RecoverPreparedGrant(TelegramRewardJournal journal)
        {
            TelegramRewardJournalEntry preparedEntry = null;
            var entries = journal.Entries;
            for (var i = 0; i < entries.Count; i++)
            {
                if (entries[i] != null && entries[i].state == TelegramRewardJournal.StatePrepared)
                {
                    preparedEntry = entries[i];
                    break;
                }
            }

            if (preparedEntry == null)
            {
                return TelegramCoinRecoveryResult.Succeeded(TelegramCoinRecoveryStatus.NothingToRecover, null,
                    0, 0, coinsSystem.GetCoinBalance());
            }

            var orderId = preparedEntry.orderId;
            var beforeCoins = preparedEntry.beforeCoins;
            var afterCoins = preparedEntry.afterCoins;
            var currentCoins = coinsSystem.GetCoinBalance();
            var rewardApplied = false;

            if (currentCoins == beforeCoins)
            {
                int actualCoins;
                if (!coinsSystem.TrySetExactCoinBalance(beforeCoins, afterCoins, out actualCoins))
                {
                    if (actualCoins == beforeCoins)
                    {
                        return TelegramCoinRecoveryResult.Failed(TelegramCoinRecoveryStatus.BalanceUpdateFailed,
                            orderId, "Could not apply the prepared coin grant.", actualCoins, beforeCoins, afterCoins);
                    }

                    string reviewError;
                    if (!journal.TryMarkNeedsReview(orderId, out reviewError))
                    {
                        return TelegramCoinRecoveryResult.Failed(TelegramCoinRecoveryStatus.JournalUpdateFailed,
                            orderId, reviewError, actualCoins, beforeCoins, afterCoins);
                    }

                    return TelegramCoinRecoveryResult.Failed(TelegramCoinRecoveryStatus.NeedsReview, orderId,
                        "Could not set the exact coin balance. Expected " + beforeCoins + ", target " + afterCoins +
                        ", actual " + actualCoins + ".", actualCoins, beforeCoins, afterCoins);
                }

                rewardApplied = true;
            }
            else if (currentCoins == afterCoins)
            {
                // The balance was already updated before the previous process stopped.
                rewardApplied = false;
            }
            else
            {
                string reviewError;
                if (!journal.TryMarkNeedsReview(orderId, out reviewError))
                {
                    return TelegramCoinRecoveryResult.Failed(TelegramCoinRecoveryStatus.JournalUpdateFailed, orderId,
                        reviewError, currentCoins, beforeCoins, afterCoins);
                }

                return TelegramCoinRecoveryResult.Failed(TelegramCoinRecoveryStatus.NeedsReview, orderId,
                    "Coin balance " + currentCoins + " matches neither beforeCoins " + beforeCoins +
                    " nor afterCoins " + afterCoins + ".", currentCoins, beforeCoins, afterCoins);
            }

            string error;
            if (!journal.TryMarkApplied(orderId, out error))
            {
                return TelegramCoinRecoveryResult.Failed(TelegramCoinRecoveryStatus.JournalUpdateFailed, orderId,
                    error, coinsSystem.GetCoinBalance(), beforeCoins, afterCoins);
            }

            coinsSystem.NotifyCoinsChanged();

            return TelegramCoinRecoveryResult.Succeeded(
                rewardApplied ? TelegramCoinRecoveryStatus.Applied : TelegramCoinRecoveryStatus.AlreadyApplied,
                orderId, beforeCoins, afterCoins, afterCoins);
        }

        private static bool ValidateRequest(string orderId, string productId, string grantType, int amount,
            out string error)
        {
            if (!TelegramRewardJournal.IsValidOrderId(orderId))
            {
                error = "orderId is missing or invalid.";
                return false;
            }

            if (!TelegramRewardJournal.IsValidProductId(productId))
            {
                error = "productId is missing or invalid.";
                return false;
            }

            if (!string.Equals(grantType, TelegramRewardJournal.GrantTypeCoins, StringComparison.Ordinal))
            {
                error = "Unsupported grant type: " + (grantType ?? "<null>") + ".";
                return false;
            }

            if (amount <= 0)
            {
                error = "The coin grant amount must be positive.";
                return false;
            }

            error = null;
            return true;
        }

        private static TelegramCoinGrantResult CreateExistingOrderResult(TelegramRewardJournalEntry existingEntry,
            string orderId, string productId, string grantType, int amount)
        {
            if (!string.Equals(existingEntry.productId, productId, StringComparison.Ordinal) ||
                !string.Equals(existingEntry.grantType, grantType, StringComparison.Ordinal) ||
                existingEntry.amount != amount)
            {
                return TelegramCoinGrantResult.Failed(TelegramCoinGrantStatus.OrderDataMismatch, orderId,
                    "The orderId is already associated with different reward data.",
                    existingEntry.beforeCoins, existingEntry.afterCoins);
            }

            return TelegramCoinGrantResult.Succeeded(TelegramCoinGrantStatus.AlreadyProcessed, orderId,
                existingEntry.beforeCoins, existingEntry.afterCoins);
        }

        private static string FormatError(string error)
        {
            return string.IsNullOrEmpty(error) ? string.Empty : " " + error;
        }
    }
}
