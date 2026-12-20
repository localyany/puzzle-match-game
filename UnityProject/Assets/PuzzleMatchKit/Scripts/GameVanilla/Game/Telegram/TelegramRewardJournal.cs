using System;
using System.Collections.Generic;
using UnityEngine;

namespace GameVanilla.Game.Telegram
{
    public enum TelegramRewardJournalLoadStatus
    {
        Missing,
        Loaded,
        CorruptOrInvalid
    }

    [Serializable]
    public sealed class TelegramRewardJournalEntry
    {
        public string orderId;
        public string productId;
        public string grantType;
        public int amount;
        public int beforeCoins;
        public int afterCoins;
        public string state;
        public string ackState;
    }

    [Serializable]
    public sealed class TelegramRewardJournalData
    {
        public int version = TelegramRewardJournal.CurrentVersion;
        public List<TelegramRewardJournalEntry> orders = new List<TelegramRewardJournalEntry>();
    }

    /// <summary>
    /// Persistent local journal of Telegram Stars reward orders.
    /// The journal is fail-closed: corrupt or unknown data is never cleared or overwritten automatically.
    /// </summary>
    public sealed class TelegramRewardJournal
    {
        public const string PlayerPrefsKey = "telegram_reward_journal_v1";
        public const int CurrentVersion = 1;

        public const string GrantTypeCoins = "coins";

        public const string StatePrepared = "prepared";
        public const string StateApplied = "applied";
        public const string StateNeedsReview = "needs_review";

        public const string AckStatePending = "pending";
        public const string AckStateAcked = "acked";

        private const int MaxOrderIdLength = 64;
        private const int MaxProductIdLength = 128;

        private static readonly TelegramRewardJournalEntry[] EmptyEntries =
            new TelegramRewardJournalEntry[0];

        private readonly TelegramRewardJournalData data;
        private string rawJson;

        private TelegramRewardJournal(TelegramRewardJournalData data, TelegramRewardJournalLoadStatus status,
            string rawJson, string loadError)
        {
            this.data = data;
            Status = status;
            this.rawJson = rawJson;
            LoadError = loadError;
        }

        public TelegramRewardJournalLoadStatus Status { get; private set; }
        public string LoadError { get; private set; }
        public string RawJson => rawJson;

        public IReadOnlyList<TelegramRewardJournalEntry> Entries
        {
            get
            {
                if (data == null || data.orders == null || data.orders.Count == 0)
                {
                    return EmptyEntries;
                }

                var copy = new TelegramRewardJournalEntry[data.orders.Count];
                for (var i = 0; i < data.orders.Count; i++)
                {
                    copy[i] = CloneEntry(data.orders[i]);
                }

                return copy;
            }
        }

        public bool IsWritable =>
            Status == TelegramRewardJournalLoadStatus.Loaded ||
            Status == TelegramRewardJournalLoadStatus.Missing;

        public bool HasPreparedEntry
        {
            get
            {
                if (data == null || data.orders == null)
                {
                    return false;
                }

                for (var i = 0; i < data.orders.Count; i++)
                {
                    var entry = data.orders[i];
                    if (entry != null && entry.state == StatePrepared)
                    {
                        return true;
                    }
                }

                return false;
            }
        }

        public bool HasNeedsReviewEntry
        {
            get
            {
                if (data == null || data.orders == null)
                {
                    return false;
                }

                for (var i = 0; i < data.orders.Count; i++)
                {
                    var entry = data.orders[i];
                    if (entry != null && entry.state == StateNeedsReview)
                    {
                        return true;
                    }
                }

                return false;
            }
        }

        public bool IsBlockedForNewGrants =>
            !IsWritable || HasNeedsReviewEntry || HasPreparedEntry;

        /// <summary>
        /// Loads the journal from PlayerPrefs without modifying the stored data.
        /// </summary>
        public static TelegramRewardJournal Load()
        {
            if (!PlayerPrefs.HasKey(PlayerPrefsKey))
            {
                return new TelegramRewardJournal(
                    new TelegramRewardJournalData(),
                    TelegramRewardJournalLoadStatus.Missing,
                    null,
                    null);
            }

            var raw = PlayerPrefs.GetString(PlayerPrefsKey, null);
            if (string.IsNullOrWhiteSpace(raw))
            {
                return CreateInvalid(raw, "Reward journal is empty.");
            }

            var trimmedRaw = raw.Trim();
            if (trimmedRaw.Length < 2 || trimmedRaw[0] != '{' || trimmedRaw[trimmedRaw.Length - 1] != '}')
            {
                return CreateInvalid(raw, "Reward journal JSON must be an object.");
            }

            TelegramRewardJournalData parsed;
            try
            {
                parsed = JsonUtility.FromJson<TelegramRewardJournalData>(raw);
            }
            catch (Exception exception)
            {
                return CreateInvalid(raw, "Reward journal JSON could not be parsed: " + exception.Message);
            }

            if (parsed == null)
            {
                return CreateInvalid(raw, "Reward journal JSON is empty.");
            }

            if (parsed.version != CurrentVersion)
            {
                return CreateInvalid(raw, "Unsupported reward journal version: " + parsed.version + ".");
            }

            string error;
            if (!ValidateData(parsed, out error))
            {
                return CreateInvalid(raw, error);
            }

            // Reject unknown, missing or duplicate fields that JsonUtility silently ignores or collapses.
            if (!string.Equals(raw, JsonUtility.ToJson(parsed), StringComparison.Ordinal))
            {
                return CreateInvalid(raw, "Reward journal JSON does not match the expected format.");
            }

            return new TelegramRewardJournal(
                parsed,
                TelegramRewardJournalLoadStatus.Loaded,
                raw,
                null);
        }

        public bool TryGetEntry(string orderId, out TelegramRewardJournalEntry entry)
        {
            entry = null;
            if (data == null || data.orders == null || string.IsNullOrEmpty(orderId))
            {
                return false;
            }

            var index = FindEntryIndex(orderId);
            if (index < 0)
            {
                return false;
            }

            entry = CloneEntry(data.orders[index]);
            return true;
        }

        /// <summary>
        /// Adds a new prepared coin grant and persists the journal with a verification read.
        /// </summary>
        public bool TryAddPrepared(string orderId, string productId, int amount, int beforeCoins,
            out TelegramRewardJournalEntry entry, out string error)
        {
            entry = null;

            if (!IsWritable)
            {
                error = "Reward journal is not writable: " + (LoadError ?? Status.ToString());
                return false;
            }

            if (HasNeedsReviewEntry)
            {
                error = "New grants are blocked while an order requires review.";
                return false;
            }

            if (HasPreparedEntry)
            {
                error = "Another prepared grant is still unfinished.";
                return false;
            }

            if (TryGetEntry(orderId, out _))
            {
                error = "The order already exists in the reward journal.";
                return false;
            }

            if (beforeCoins < 0)
            {
                error = "The coin balance cannot be negative.";
                return false;
            }

            if (amount <= 0)
            {
                error = "The coin grant amount must be positive.";
                return false;
            }

            var afterCoinsLong = (long)beforeCoins + amount;
            if (afterCoinsLong > int.MaxValue)
            {
                error = "The coin grant amount overflows Int32.";
                return false;
            }

            var candidate = new TelegramRewardJournalEntry
            {
                orderId = orderId,
                productId = productId,
                grantType = GrantTypeCoins,
                amount = amount,
                beforeCoins = beforeCoins,
                afterCoins = (int)afterCoinsLong,
                state = StatePrepared,
                ackState = AckStatePending
            };

            if (!ValidateEntry(candidate, out error))
            {
                return false;
            }

            data.orders.Add(candidate);

            if (!TryPersist(() => data.orders.Remove(candidate), out error))
            {
                return false;
            }

            entry = CloneEntry(candidate);
            return true;
        }

        public bool TryMarkApplied(string orderId, out string error)
        {
            return TryChangeEntryState(orderId, StateApplied, out error);
        }

        public bool TryMarkNeedsReview(string orderId, out string error)
        {
            return TryChangeEntryState(orderId, StateNeedsReview, out error);
        }

        public bool TryMarkAcked(string orderId, out string error)
        {
            if (!IsWritable)
            {
                error = "Reward journal is not writable: " + (LoadError ?? Status.ToString());
                return false;
            }

            var index = FindEntryIndex(orderId);
            if (index < 0)
            {
                error = "The order is not present in the reward journal.";
                return false;
            }

            var entry = data.orders[index];
            if (entry.state != StateApplied)
            {
                error = "Only an applied order can be acknowledged.";
                return false;
            }

            if (entry.ackState == AckStateAcked)
            {
                error = null;
                return true;
            }

            var previousAckState = entry.ackState;
            entry.ackState = AckStateAcked;

            if (!ValidateData(data, out error))
            {
                entry.ackState = previousAckState;
                return false;
            }

            if (!TryPersist(() => entry.ackState = previousAckState, out error))
            {
                return false;
            }

            return true;
        }

        private bool TryChangeEntryState(string orderId, string targetState, out string error)
        {
            if (!IsWritable)
            {
                error = "Reward journal is not writable: " + (LoadError ?? Status.ToString());
                return false;
            }

            var index = FindEntryIndex(orderId);
            if (index < 0)
            {
                error = "The order is not present in the reward journal.";
                return false;
            }

            var entry = data.orders[index];
            if (entry.state == targetState)
            {
                error = null;
                return true;
            }

            if (entry.state != StatePrepared)
            {
                error = "Invalid reward journal state transition: " + entry.state + " -> " + targetState + ".";
                return false;
            }

            var previousState = entry.state;
            entry.state = targetState;

            if (!ValidateData(data, out error))
            {
                entry.state = previousState;
                return false;
            }

            if (!TryPersist(() => entry.state = previousState, out error))
            {
                return false;
            }

            return true;
        }

        private bool TryPersist(Action rollback, out string error)
        {
            if (Status == TelegramRewardJournalLoadStatus.CorruptOrInvalid)
            {
                error = "Refusing to overwrite a corrupt or invalid reward journal.";
                return false;
            }

            var previousRaw = rawJson;
            var hadPreviousKey = PlayerPrefs.HasKey(PlayerPrefsKey);
            var json = JsonUtility.ToJson(data);

            PlayerPrefs.SetString(PlayerPrefsKey, json);
            PlayerPrefs.Save();

            var readBack = PlayerPrefs.GetString(PlayerPrefsKey, null);
            if (!string.Equals(readBack, json, StringComparison.Ordinal))
            {
                rollback?.Invoke();

                if (hadPreviousKey)
                {
                    PlayerPrefs.SetString(PlayerPrefsKey, previousRaw);
                }
                else
                {
                    PlayerPrefs.DeleteKey(PlayerPrefsKey);
                }

                PlayerPrefs.Save();
                error = "Reward journal save verification failed.";
                return false;
            }

            rawJson = json;
            Status = TelegramRewardJournalLoadStatus.Loaded;
            error = null;
            return true;
        }

        private int FindEntryIndex(string orderId)
        {
            if (data == null || data.orders == null || string.IsNullOrEmpty(orderId))
            {
                return -1;
            }

            for (var i = 0; i < data.orders.Count; i++)
            {
                var entry = data.orders[i];
                if (entry != null &&
                    string.Equals(entry.orderId, orderId, StringComparison.OrdinalIgnoreCase))
                {
                    return i;
                }
            }

            return -1;
        }

        private static TelegramRewardJournal CreateInvalid(string raw, string error)
        {
            return new TelegramRewardJournal(
                new TelegramRewardJournalData { orders = null },
                TelegramRewardJournalLoadStatus.CorruptOrInvalid,
                raw,
                error);
        }

        private static TelegramRewardJournalEntry CloneEntry(TelegramRewardJournalEntry entry)
        {
            if (entry == null)
            {
                return null;
            }

            return new TelegramRewardJournalEntry
            {
                orderId = entry.orderId,
                productId = entry.productId,
                grantType = entry.grantType,
                amount = entry.amount,
                beforeCoins = entry.beforeCoins,
                afterCoins = entry.afterCoins,
                state = entry.state,
                ackState = entry.ackState
            };
        }

        private static bool ValidateData(TelegramRewardJournalData dataToValidate, out string error)
        {
            error = null;

            if (dataToValidate == null)
            {
                error = "Reward journal data is missing.";
                return false;
            }

            if (dataToValidate.version != CurrentVersion)
            {
                error = "Unsupported reward journal version: " + dataToValidate.version + ".";
                return false;
            }

            if (dataToValidate.orders == null)
            {
                error = "Reward journal orders list is missing.";
                return false;
            }

            var orderIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var preparedCount = 0;

            for (var i = 0; i < dataToValidate.orders.Count; i++)
            {
                var entry = dataToValidate.orders[i];
                if (!ValidateEntry(entry, out error))
                {
                    error = "Reward journal entry " + i + ": " + error;
                    return false;
                }

                if (!orderIds.Add(entry.orderId))
                {
                    error = "Reward journal contains a duplicate orderId: " + entry.orderId + ".";
                    return false;
                }

                if (entry.state == StatePrepared)
                {
                    preparedCount++;
                }
            }

            if (preparedCount > 1)
            {
                error = "Reward journal contains more than one prepared entry.";
                return false;
            }

            return true;
        }

        private static bool ValidateEntry(TelegramRewardJournalEntry entry, out string error)
        {
            error = null;

            if (entry == null)
            {
                error = "Entry is missing.";
                return false;
            }

            if (!IsValidOrderId(entry.orderId))
            {
                error = "orderId is missing or invalid.";
                return false;
            }

            if (!IsValidProductId(entry.productId))
            {
                error = "productId is missing or invalid.";
                return false;
            }

            if (entry.grantType != GrantTypeCoins)
            {
                error = "Unsupported grant type: " + (entry.grantType ?? "<null>") + ".";
                return false;
            }

            if (entry.amount <= 0)
            {
                error = "Grant amount must be positive.";
                return false;
            }

            if (entry.beforeCoins < 0)
            {
                error = "beforeCoins cannot be negative.";
                return false;
            }

            var expectedAfterCoins = (long)entry.beforeCoins + entry.amount;
            if (expectedAfterCoins > int.MaxValue || entry.afterCoins != (int)expectedAfterCoins)
            {
                error = "afterCoins does not match beforeCoins + amount or overflows Int32.";
                return false;
            }

            if (entry.state != StatePrepared &&
                entry.state != StateApplied &&
                entry.state != StateNeedsReview)
            {
                error = "Unknown entry state: " + (entry.state ?? "<null>") + ".";
                return false;
            }

            if (entry.ackState != AckStatePending && entry.ackState != AckStateAcked)
            {
                error = "Unknown acknowledgement state: " + (entry.ackState ?? "<null>") + ".";
                return false;
            }

            if (entry.state != StateApplied && entry.ackState == AckStateAcked)
            {
                error = "Only applied entries can be acknowledged.";
                return false;
            }

            return true;
        }

        internal static bool IsValidOrderId(string orderId)
        {
            return IsValidText(orderId, MaxOrderIdLength);
        }

        internal static bool IsValidProductId(string productId)
        {
            return IsValidText(productId, MaxProductIdLength);
        }

        private static bool IsValidText(string value, int maxLength)
        {
            return !string.IsNullOrWhiteSpace(value) &&
                   value.Length <= maxLength &&
                   value.Trim().Length == value.Length;
        }
    }
}
