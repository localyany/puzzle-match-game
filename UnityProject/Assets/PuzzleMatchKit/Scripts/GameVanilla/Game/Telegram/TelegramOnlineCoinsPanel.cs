using UnityEngine;
using UnityEngine.UI;

namespace GameVanilla.Game.Telegram
{
    public sealed class TelegramOnlineCoinsPanel : MonoBehaviour
    {
        [SerializeField]
        private Text balanceText;

        [SerializeField]
        private Image coinImage;

        private TelegramOnlineWallet wallet;

        private void OnEnable()
        {
            Unsubscribe();

            if (balanceText == null || coinImage == null)
            {
                Debug.LogError("Telegram Online Coins panel UI references are missing.", this);
                return;
            }

            var bootstrap = FindFirstObjectByType<TelegramOnlineWalletBootstrap>();
            if (bootstrap == null || bootstrap.Wallet == null)
            {
                balanceText.text = "—";
                Debug.LogWarning("Telegram Online Wallet is not available to the UI panel.", this);
                return;
            }

            wallet = bootstrap.Wallet;
            wallet.OnOnlineBalanceChanged += HandleBalanceChanged;
            wallet.OnSyncStateChanged += HandleSyncStateChanged;
            RefreshBalanceText();
        }

        private void OnDisable()
        {
            Unsubscribe();
        }

        private void OnDestroy()
        {
            Unsubscribe();
        }

        private void HandleBalanceChanged(long balance, long version)
        {
            RefreshBalanceText();
        }

        private void HandleSyncStateChanged(TelegramOnlineWalletSyncState state)
        {
            RefreshBalanceText();
        }

        private void RefreshBalanceText()
        {
            if (balanceText == null)
            {
                return;
            }

            if (wallet == null)
            {
                balanceText.text = "—";
                return;
            }

            switch (wallet.SyncState)
            {
                case TelegramOnlineWalletSyncState.NotInitialized:
                    balanceText.text = "—";
                    break;
                case TelegramOnlineWalletSyncState.Syncing:
                    balanceText.text = "...";
                    break;
                case TelegramOnlineWalletSyncState.Synced:
                    long confirmedBalance;
                    balanceText.text = wallet.TryGetConfirmedBalance(out confirmedBalance)
                        ? confirmedBalance.ToString("n0")
                        : "—";
                    break;
                case TelegramOnlineWalletSyncState.Offline:
                    balanceText.text = "Offline";
                    break;
                case TelegramOnlineWalletSyncState.Error:
                default:
                    balanceText.text = "Unavailable";
                    break;
            }
        }

        private void Unsubscribe()
        {
            if (wallet == null)
            {
                return;
            }

            wallet.OnOnlineBalanceChanged -= HandleBalanceChanged;
            wallet.OnSyncStateChanged -= HandleSyncStateChanged;
            wallet = null;
        }
    }
}
