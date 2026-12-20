using System;
using System.Collections.Generic;

using NUnit.Framework;

using UnityEngine;

using GameVanilla.Game.Common;
using GameVanilla.Game.Telegram;

namespace GameVanilla.Game.Telegram.Tests
{
    [TestFixture]
    public sealed class TelegramCoinGrantProcessorTests
    {
        private const string CoinsKey = "num_coins";
        private const string ProductId = "coins_150";
        private const string GrantTypeCoins = "coins";

        private GameObject coinsObject;
        private CoinsSystem coinsSystem;
        private List<int> notifications;

        private bool hadJournal;
        private string originalJournal;
        private bool hadCoins;
        private int originalCoins;

        [SetUp]
        public void SetUp()
        {
            hadJournal = PlayerPrefs.HasKey(TelegramRewardJournal.PlayerPrefsKey);
            originalJournal = hadJournal ? PlayerPrefs.GetString(TelegramRewardJournal.PlayerPrefsKey) : null;
            hadCoins = PlayerPrefs.HasKey(CoinsKey);
            originalCoins = PlayerPrefs.GetInt(CoinsKey, 0);

            PlayerPrefs.DeleteKey(TelegramRewardJournal.PlayerPrefsKey);
            PlayerPrefs.SetInt(CoinsKey, 300);
            PlayerPrefs.Save();

            notifications = new List<int>();
            CreateFreshCoinsSystem();
        }

        [TearDown]
        public void TearDown()
        {
            if (coinsSystem != null)
            {
                coinsSystem.Unsubscribe(OnCoinsChanged);
            }

            if (coinsObject != null)
            {
                UnityEngine.Object.DestroyImmediate(coinsObject);
            }

            if (hadJournal)
            {
                PlayerPrefs.SetString(TelegramRewardJournal.PlayerPrefsKey, originalJournal);
            }
            else
            {
                PlayerPrefs.DeleteKey(TelegramRewardJournal.PlayerPrefsKey);
            }

            if (hadCoins)
            {
                PlayerPrefs.SetInt(CoinsKey, originalCoins);
            }
            else
            {
                PlayerPrefs.DeleteKey(CoinsKey);
            }

            PlayerPrefs.Save();
        }

        [Test]
        public void FirstGrant_AppliesCoinsAndPersistsAppliedEntry()
        {
            var orderId = NewOrderId();
            var processor = new TelegramCoinGrantProcessor(coinsSystem);

            var result = processor.TryGrantCoins(orderId, ProductId, GrantTypeCoins, 150);

            Assert.AreEqual(TelegramCoinGrantStatus.Granted, result.Status, result.Error);
            Assert.AreEqual(450, PlayerPrefs.GetInt(CoinsKey));
            Assert.AreEqual(300, result.CoinsBefore);
            Assert.AreEqual(450, result.CoinsAfter);
            CollectionAssert.AreEqual(new[] { 450 }, notifications);

            var journal = TelegramRewardJournal.Load();
            Assert.AreEqual(TelegramRewardJournalLoadStatus.Loaded, journal.Status, journal.LoadError);
            Assert.AreEqual(1, journal.Entries.Count);

            var entry = journal.Entries[0];
            Assert.AreEqual(orderId, entry.orderId);
            Assert.AreEqual(ProductId, entry.productId);
            Assert.AreEqual(GrantTypeCoins, entry.grantType);
            Assert.AreEqual(150, entry.amount);
            Assert.AreEqual(300, entry.beforeCoins);
            Assert.AreEqual(450, entry.afterCoins);
            Assert.AreEqual(TelegramRewardJournal.StateApplied, entry.state);
            Assert.AreEqual(TelegramRewardJournal.AckStatePending, entry.ackState);
        }

        [Test]
        public void RepeatedOrderId_IsNotGrantedAgain()
        {
            var orderId = NewOrderId();
            var processor = new TelegramCoinGrantProcessor(coinsSystem);
            Assert.AreEqual(TelegramCoinGrantStatus.Granted,
                processor.TryGrantCoins(orderId, ProductId, GrantTypeCoins, 150).Status);
            var journalBeforeRepeat = PlayerPrefs.GetString(TelegramRewardJournal.PlayerPrefsKey);

            var repeat = processor.TryGrantCoins(orderId, ProductId, GrantTypeCoins, 150);

            Assert.AreEqual(TelegramCoinGrantStatus.AlreadyProcessed, repeat.Status, repeat.Error);
            Assert.AreEqual(450, PlayerPrefs.GetInt(CoinsKey));
            CollectionAssert.AreEqual(new[] { 450 }, notifications);
            Assert.AreEqual(journalBeforeRepeat, PlayerPrefs.GetString(TelegramRewardJournal.PlayerPrefsKey));
            Assert.AreEqual(1, TelegramRewardJournal.Load().Entries.Count);
        }

        [Test]
        public void RepeatedOrderWithDifferentProductId_ReturnsOrderDataMismatchWithoutChanges()
        {
            var orderId = NewOrderId();
            var processor = new TelegramCoinGrantProcessor(coinsSystem);
            Assert.AreEqual(TelegramCoinGrantStatus.Granted,
                processor.TryGrantCoins(orderId, ProductId, GrantTypeCoins, 150).Status);
            var journalBeforeRepeat = PlayerPrefs.GetString(TelegramRewardJournal.PlayerPrefsKey);

            var repeat = processor.TryGrantCoins(orderId, "COINS_150", GrantTypeCoins, 150);

            Assert.AreEqual(TelegramCoinGrantStatus.OrderDataMismatch, repeat.Status);
            Assert.AreEqual(450, PlayerPrefs.GetInt(CoinsKey));
            CollectionAssert.AreEqual(new[] { 450 }, notifications);
            Assert.AreEqual(journalBeforeRepeat, PlayerPrefs.GetString(TelegramRewardJournal.PlayerPrefsKey));
            Assert.AreEqual(1, TelegramRewardJournal.Load().Entries.Count);
        }

        [Test]
        public void RepeatedOrderWithDifferentAmount_ReturnsOrderDataMismatchWithoutChanges()
        {
            var orderId = NewOrderId();
            var processor = new TelegramCoinGrantProcessor(coinsSystem);
            Assert.AreEqual(TelegramCoinGrantStatus.Granted,
                processor.TryGrantCoins(orderId, ProductId, GrantTypeCoins, 150).Status);
            var journalBeforeRepeat = PlayerPrefs.GetString(TelegramRewardJournal.PlayerPrefsKey);

            var repeat = processor.TryGrantCoins(orderId, ProductId, GrantTypeCoins, 151);

            Assert.AreEqual(TelegramCoinGrantStatus.OrderDataMismatch, repeat.Status);
            Assert.AreEqual(450, PlayerPrefs.GetInt(CoinsKey));
            CollectionAssert.AreEqual(new[] { 450 }, notifications);
            Assert.AreEqual(journalBeforeRepeat, PlayerPrefs.GetString(TelegramRewardJournal.PlayerPrefsKey));
            Assert.AreEqual(1, TelegramRewardJournal.Load().Entries.Count);
        }

        [Test]
        public void RepeatedOrderWithDifferentGrantType_IsRejectedWithoutChanges()
        {
            var orderId = NewOrderId();
            var processor = new TelegramCoinGrantProcessor(coinsSystem);
            Assert.AreEqual(TelegramCoinGrantStatus.Granted,
                processor.TryGrantCoins(orderId, ProductId, GrantTypeCoins, 150).Status);
            var journalBeforeRepeat = PlayerPrefs.GetString(TelegramRewardJournal.PlayerPrefsKey);

            var repeat = processor.TryGrantCoins(orderId, ProductId, "Coins", 150);

            Assert.AreEqual(TelegramCoinGrantStatus.InvalidRequest, repeat.Status);
            Assert.AreEqual(450, PlayerPrefs.GetInt(CoinsKey));
            CollectionAssert.AreEqual(new[] { 450 }, notifications);
            Assert.AreEqual(journalBeforeRepeat, PlayerPrefs.GetString(TelegramRewardJournal.PlayerPrefsKey));
            Assert.AreEqual(1, TelegramRewardJournal.Load().Entries.Count);
        }

        [Test]
        public void RepeatedOrderWithDifferentCase_IsNotGrantedAgain()
        {
            var orderId = NewOrderId();
            var processor = new TelegramCoinGrantProcessor(coinsSystem);
            Assert.AreEqual(TelegramCoinGrantStatus.Granted,
                processor.TryGrantCoins(orderId, ProductId, GrantTypeCoins, 150).Status);

            var repeat = processor.TryGrantCoins(orderId.ToUpperInvariant(), ProductId, GrantTypeCoins, 150);

            Assert.AreEqual(TelegramCoinGrantStatus.AlreadyProcessed, repeat.Status, repeat.Error);
            Assert.AreEqual(450, PlayerPrefs.GetInt(CoinsKey));
            Assert.AreEqual(1, notifications.Count);
        }

        [Test]
        public void RepeatedOrderAfterRestart_IsNotGrantedAgain()
        {
            var orderId = NewOrderId();
            var processor = new TelegramCoinGrantProcessor(coinsSystem);
            Assert.AreEqual(TelegramCoinGrantStatus.Granted,
                processor.TryGrantCoins(orderId, ProductId, GrantTypeCoins, 150).Status);

            CreateFreshCoinsSystem();
            notifications.Clear();
            var restartedProcessor = new TelegramCoinGrantProcessor(coinsSystem);

            var repeat = restartedProcessor.TryGrantCoins(orderId, ProductId, GrantTypeCoins, 150);

            Assert.AreEqual(TelegramCoinGrantStatus.AlreadyProcessed, repeat.Status, repeat.Error);
            Assert.AreEqual(450, PlayerPrefs.GetInt(CoinsKey));
            Assert.AreEqual(0, notifications.Count);
            Assert.AreEqual(1, TelegramRewardJournal.Load().Entries.Count);
        }

        [Test]
        public void CrashAfterPreparedBeforeBalance_RecoveryAppliesGrantOnce()
        {
            var orderId = NewOrderId();
            AddPreparedEntryDirectly(orderId, ProductId, 150, 300);
            Assert.AreEqual(300, PlayerPrefs.GetInt(CoinsKey));

            CreateFreshCoinsSystem();
            var processor = new TelegramCoinGrantProcessor(coinsSystem);

            var recovery = processor.RecoverPreparedGrants();

            Assert.AreEqual(TelegramCoinRecoveryStatus.Applied, recovery.Status, recovery.Error);
            Assert.AreEqual(450, PlayerPrefs.GetInt(CoinsKey));
            CollectionAssert.AreEqual(new[] { 450 }, notifications);
            AssertEntryState(orderId, TelegramRewardJournal.StateApplied);

            var repeat = processor.TryGrantCoins(orderId, ProductId, GrantTypeCoins, 150);
            Assert.AreEqual(TelegramCoinGrantStatus.AlreadyProcessed, repeat.Status, repeat.Error);
            Assert.AreEqual(450, PlayerPrefs.GetInt(CoinsKey));
            Assert.AreEqual(1, notifications.Count);
        }

        [Test]
        public void CrashAfterBalanceBeforeApplied_RecoveryDoesNotGrantTwice()
        {
            var orderId = NewOrderId();
            AddPreparedEntryDirectly(orderId, ProductId, 150, 300);
            PlayerPrefs.SetInt(CoinsKey, 450);
            PlayerPrefs.Save();

            CreateFreshCoinsSystem();
            var processor = new TelegramCoinGrantProcessor(coinsSystem);

            var recovery = processor.RecoverPreparedGrants();

            Assert.AreEqual(TelegramCoinRecoveryStatus.AlreadyApplied, recovery.Status, recovery.Error);
            Assert.AreEqual(450, PlayerPrefs.GetInt(CoinsKey));
            CollectionAssert.AreEqual(new[] { 450 }, notifications);
            AssertEntryState(orderId, TelegramRewardJournal.StateApplied);

            var repeat = processor.TryGrantCoins(orderId, ProductId, GrantTypeCoins, 150);
            Assert.AreEqual(TelegramCoinGrantStatus.AlreadyProcessed, repeat.Status, repeat.Error);
            Assert.AreEqual(450, PlayerPrefs.GetInt(CoinsKey));
            Assert.AreEqual(1, notifications.Count);
        }

        [Test]
        public void AmbiguousBalance_MarksNeedsReviewAndBlocksNewGrants()
        {
            var orderId = NewOrderId();
            AddPreparedEntryDirectly(orderId, ProductId, 150, 300);
            PlayerPrefs.SetInt(CoinsKey, 500);
            PlayerPrefs.Save();

            CreateFreshCoinsSystem();
            var processor = new TelegramCoinGrantProcessor(coinsSystem);

            var recovery = processor.RecoverPreparedGrants();

            Assert.AreEqual(TelegramCoinRecoveryStatus.NeedsReview, recovery.Status, recovery.Error);
            Assert.AreEqual(500, PlayerPrefs.GetInt(CoinsKey));
            Assert.AreEqual(0, notifications.Count);
            AssertEntryState(orderId, TelegramRewardJournal.StateNeedsReview);

            var blocked = processor.TryGrantCoins(NewOrderId(), ProductId, GrantTypeCoins, 150);
            Assert.AreEqual(TelegramCoinGrantStatus.BlockedByNeedsReview, blocked.Status, blocked.Error);
            Assert.AreEqual(500, PlayerPrefs.GetInt(CoinsKey));
            Assert.AreEqual(0, notifications.Count);
            Assert.AreEqual(1, TelegramRewardJournal.Load().Entries.Count);
        }

        [Test]
        public void NeedsReviewEntry_BlocksNewGrants()
        {
            var reviewOrderId = NewOrderId();
            var journal = TelegramRewardJournal.Load();
            TelegramRewardJournalEntry entry;
            string error;
            Assert.IsTrue(journal.TryAddPrepared(reviewOrderId, ProductId, 150, 300, out entry, out error), error);
            Assert.IsTrue(journal.TryMarkNeedsReview(reviewOrderId, out error), error);

            var processor = new TelegramCoinGrantProcessor(coinsSystem);
            var result = processor.TryGrantCoins(NewOrderId(), ProductId, GrantTypeCoins, 150);

            Assert.AreEqual(TelegramCoinGrantStatus.BlockedByNeedsReview, result.Status, result.Error);
            Assert.AreEqual(300, PlayerPrefs.GetInt(CoinsKey));
            Assert.AreEqual(0, notifications.Count);
            Assert.AreEqual(1, TelegramRewardJournal.Load().Entries.Count);
        }

        [Test]
        public void CorruptJson_BlocksGrantsAndIsNotOverwritten()
        {
            const string corruptJson = "{ this is not a valid journal";
            PlayerPrefs.SetString(TelegramRewardJournal.PlayerPrefsKey, corruptJson);
            PlayerPrefs.Save();

            var processor = new TelegramCoinGrantProcessor(coinsSystem);
            var result = processor.TryGrantCoins(NewOrderId(), ProductId, GrantTypeCoins, 150);

            Assert.AreEqual(TelegramCoinGrantStatus.BlockedByJournal, result.Status, result.Error);
            Assert.AreEqual(300, PlayerPrefs.GetInt(CoinsKey));
            Assert.AreEqual(0, notifications.Count);
            Assert.AreEqual(corruptJson, PlayerPrefs.GetString(TelegramRewardJournal.PlayerPrefsKey));
            Assert.AreEqual(TelegramRewardJournalLoadStatus.CorruptOrInvalid, TelegramRewardJournal.Load().Status);

            var recovery = processor.RecoverPreparedGrants();
            Assert.AreEqual(TelegramCoinRecoveryStatus.BlockedByJournal, recovery.Status, recovery.Error);
            Assert.AreEqual(corruptJson, PlayerPrefs.GetString(TelegramRewardJournal.PlayerPrefsKey));
        }

        [Test]
        public void UnknownJournalVersionOrFields_BlocksGrantsAndIsNotOverwritten()
        {
            var unknownVersion = "{\"version\":2,\"orders\":[]}";
            PlayerPrefs.SetString(TelegramRewardJournal.PlayerPrefsKey, unknownVersion);
            PlayerPrefs.Save();

            var processor = new TelegramCoinGrantProcessor(coinsSystem);
            var result = processor.TryGrantCoins(NewOrderId(), ProductId, GrantTypeCoins, 150);
            Assert.AreEqual(TelegramCoinGrantStatus.BlockedByJournal, result.Status, result.Error);
            Assert.AreEqual(unknownVersion, PlayerPrefs.GetString(TelegramRewardJournal.PlayerPrefsKey));
            Assert.AreEqual(300, PlayerPrefs.GetInt(CoinsKey));

            var unknownField = "{\"version\":1,\"orders\":[],\"futureField\":true}";
            PlayerPrefs.SetString(TelegramRewardJournal.PlayerPrefsKey, unknownField);
            PlayerPrefs.Save();

            Assert.AreEqual(TelegramRewardJournalLoadStatus.CorruptOrInvalid, TelegramRewardJournal.Load().Status);
            var secondResult = processor.TryGrantCoins(NewOrderId(), ProductId, GrantTypeCoins, 150);
            Assert.AreEqual(TelegramCoinGrantStatus.BlockedByJournal, secondResult.Status, secondResult.Error);
            Assert.AreEqual(unknownField, PlayerPrefs.GetString(TelegramRewardJournal.PlayerPrefsKey));
        }

        [Test]
        public void DuplicateJournalEntries_AreRejectedAsCorrupt()
        {
            var orderId = NewOrderId();
            var data = new TelegramRewardJournalData
            {
                version = TelegramRewardJournal.CurrentVersion,
                orders = new List<TelegramRewardJournalEntry>
                {
                    CreateEntry(orderId, TelegramRewardJournal.StateApplied),
                    CreateEntry(orderId.ToUpperInvariant(), TelegramRewardJournal.StateApplied)
                }
            };
            var duplicateJson = JsonUtility.ToJson(data);
            PlayerPrefs.SetString(TelegramRewardJournal.PlayerPrefsKey, duplicateJson);
            PlayerPrefs.Save();

            var journal = TelegramRewardJournal.Load();
            Assert.AreEqual(TelegramRewardJournalLoadStatus.CorruptOrInvalid, journal.Status);
            StringAssert.Contains("duplicate orderId", journal.LoadError);

            var processor = new TelegramCoinGrantProcessor(coinsSystem);
            var result = processor.TryGrantCoins(NewOrderId(), ProductId, GrantTypeCoins, 150);
            Assert.AreEqual(TelegramCoinGrantStatus.BlockedByJournal, result.Status, result.Error);
            Assert.AreEqual(duplicateJson, PlayerPrefs.GetString(TelegramRewardJournal.PlayerPrefsKey));
            Assert.AreEqual(300, PlayerPrefs.GetInt(CoinsKey));
        }

        [Test]
        public void Journal_AllowsOnlyOnePreparedEntry()
        {
            var journal = TelegramRewardJournal.Load();
            TelegramRewardJournalEntry first;
            TelegramRewardJournalEntry second;
            string error;

            Assert.IsTrue(journal.TryAddPrepared(NewOrderId(), ProductId, 150, 300, out first, out error), error);
            Assert.IsFalse(journal.TryAddPrepared(NewOrderId(), ProductId, 150, 300, out second, out error));
            StringAssert.Contains("unfinished", error);
            Assert.AreEqual(1, TelegramRewardJournal.Load().Entries.Count);
        }

        [Test]
        public void NegativeAmount_IsRejectedWithoutSideEffects()
        {
            AssertRejectedWithoutSideEffects(-10, TelegramCoinGrantStatus.InvalidRequest);
        }

        [Test]
        public void ZeroAmount_IsRejectedWithoutSideEffects()
        {
            AssertRejectedWithoutSideEffects(0, TelegramCoinGrantStatus.InvalidRequest);
        }

        [Test]
        public void UnsupportedGrantType_IsRejectedWithoutSideEffects()
        {
            var processor = new TelegramCoinGrantProcessor(coinsSystem);
            var result = processor.TryGrantCoins(NewOrderId(), ProductId, "lives", 150);

            Assert.AreEqual(TelegramCoinGrantStatus.InvalidRequest, result.Status, result.Error);
            Assert.AreEqual(300, PlayerPrefs.GetInt(CoinsKey));
            Assert.AreEqual(0, notifications.Count);
            Assert.IsFalse(PlayerPrefs.HasKey(TelegramRewardJournal.PlayerPrefsKey));
        }

        [Test]
        public void InvalidOrderIdOrProductId_IsRejectedWithoutSideEffects()
        {
            var processor = new TelegramCoinGrantProcessor(coinsSystem);

            var invalidOrder = processor.TryGrantCoins("   ", ProductId, GrantTypeCoins, 150);
            Assert.AreEqual(TelegramCoinGrantStatus.InvalidRequest, invalidOrder.Status, invalidOrder.Error);

            var invalidProduct = processor.TryGrantCoins(NewOrderId(), string.Empty, GrantTypeCoins, 150);
            Assert.AreEqual(TelegramCoinGrantStatus.InvalidRequest, invalidProduct.Status, invalidProduct.Error);

            Assert.AreEqual(300, PlayerPrefs.GetInt(CoinsKey));
            Assert.AreEqual(0, notifications.Count);
            Assert.IsFalse(PlayerPrefs.HasKey(TelegramRewardJournal.PlayerPrefsKey));
        }

        [Test]
        public void OverflowingAmount_IsRejectedWithoutSideEffects()
        {
            PlayerPrefs.SetInt(CoinsKey, int.MaxValue - 50);
            PlayerPrefs.Save();

            var processor = new TelegramCoinGrantProcessor(coinsSystem);
            var result = processor.TryGrantCoins(NewOrderId(), ProductId, GrantTypeCoins, 100);

            Assert.AreEqual(TelegramCoinGrantStatus.Overflow, result.Status, result.Error);
            Assert.AreEqual(int.MaxValue - 50, PlayerPrefs.GetInt(CoinsKey));
            Assert.AreEqual(0, notifications.Count);
            Assert.IsFalse(PlayerPrefs.HasKey(TelegramRewardJournal.PlayerPrefsKey));
        }

        [Test]
        public void MultipleDifferentOrders_AreGrantedSequentially()
        {
            var processor = new TelegramCoinGrantProcessor(coinsSystem);
            var firstOrder = NewOrderId();
            var secondOrder = NewOrderId();

            var first = processor.TryGrantCoins(firstOrder, ProductId, GrantTypeCoins, 150);
            var second = processor.TryGrantCoins(secondOrder, "coins_400", GrantTypeCoins, 400);

            Assert.AreEqual(TelegramCoinGrantStatus.Granted, first.Status, first.Error);
            Assert.AreEqual(TelegramCoinGrantStatus.Granted, second.Status, second.Error);
            Assert.AreEqual(850, PlayerPrefs.GetInt(CoinsKey));
            CollectionAssert.AreEqual(new[] { 450, 850 }, notifications);
            Assert.AreEqual(2, TelegramRewardJournal.Load().Entries.Count);
            AssertEntryState(firstOrder, TelegramRewardJournal.StateApplied);
            AssertEntryState(secondOrder, TelegramRewardJournal.StateApplied);
        }

        private void AssertRejectedWithoutSideEffects(int amount, TelegramCoinGrantStatus expectedStatus)
        {
            var processor = new TelegramCoinGrantProcessor(coinsSystem);
            var result = processor.TryGrantCoins(NewOrderId(), ProductId, GrantTypeCoins, amount);

            Assert.AreEqual(expectedStatus, result.Status, result.Error);
            Assert.AreEqual(300, PlayerPrefs.GetInt(CoinsKey));
            Assert.AreEqual(0, notifications.Count);
            Assert.IsFalse(PlayerPrefs.HasKey(TelegramRewardJournal.PlayerPrefsKey));
        }

        private void AddPreparedEntryDirectly(string orderId, string productId, int amount, int beforeCoins)
        {
            var journal = TelegramRewardJournal.Load();
            TelegramRewardJournalEntry entry;
            string error;
            Assert.IsTrue(journal.TryAddPrepared(orderId, productId, amount, beforeCoins, out entry, out error), error);
        }

        private static void AssertEntryState(string orderId, string expectedState)
        {
            var journal = TelegramRewardJournal.Load();
            Assert.AreEqual(TelegramRewardJournalLoadStatus.Loaded, journal.Status, journal.LoadError);
            TelegramRewardJournalEntry entry;
            Assert.IsTrue(journal.TryGetEntry(orderId, out entry), "Missing journal entry for " + orderId);
            Assert.AreEqual(expectedState, entry.state);
        }

        private void CreateFreshCoinsSystem()
        {
            if (coinsSystem != null)
            {
                coinsSystem.Unsubscribe(OnCoinsChanged);
            }

            if (coinsObject != null)
            {
                UnityEngine.Object.DestroyImmediate(coinsObject);
            }

            coinsObject = new GameObject("TelegramCoinGrantTests");
            coinsSystem = coinsObject.AddComponent<CoinsSystem>();
            coinsSystem.Subscribe(OnCoinsChanged);
        }

        private void OnCoinsChanged(int balance)
        {
            notifications.Add(balance);
        }

        private static string NewOrderId()
        {
            return Guid.NewGuid().ToString();
        }

        private static TelegramRewardJournalEntry CreateEntry(string orderId, string state)
        {
            return new TelegramRewardJournalEntry
            {
                orderId = orderId,
                productId = ProductId,
                grantType = GrantTypeCoins,
                amount = 150,
                beforeCoins = 300,
                afterCoins = 450,
                state = state,
                ackState = TelegramRewardJournal.AckStatePending
            };
        }
    }
}
