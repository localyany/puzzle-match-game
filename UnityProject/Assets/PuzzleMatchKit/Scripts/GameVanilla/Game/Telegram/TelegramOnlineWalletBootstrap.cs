using System.Collections;

using UnityEngine;

namespace GameVanilla.Game.Telegram
{
    public sealed class TelegramOnlineWalletBootstrap : MonoBehaviour
    {
        private static TelegramOnlineWalletBootstrap instance;
        private static bool initializationAttempted;
        private static bool syncStarted;

        private TelegramOnlineWallet wallet;
        private TelegramOnlineWalletSyncClient syncClient;

        public TelegramOnlineWallet Wallet => wallet;

        [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.SubsystemRegistration)]
        private static void ResetStaticState()
        {
            instance = null;
            initializationAttempted = false;
            syncStarted = false;
        }

        [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.BeforeSceneLoad)]
        private static void InitializeAtStartup()
        {
            if (initializationAttempted)
            {
                return;
            }

            initializationAttempted = true;

            var bootstrap = instance;
            if (bootstrap == null)
            {
                bootstrap = Object.FindFirstObjectByType<TelegramOnlineWalletBootstrap>();
            }

            if (bootstrap == null)
            {
                var host = new GameObject(nameof(TelegramOnlineWalletBootstrap));
                bootstrap = host.AddComponent<TelegramOnlineWalletBootstrap>();
            }

            if (instance != null && instance != bootstrap)
            {
                Object.Destroy(bootstrap.gameObject);
                bootstrap = instance;
            }

            instance = bootstrap;
            Object.DontDestroyOnLoad(bootstrap.gameObject);
            bootstrap.InitializeOwnedComponents();
            bootstrap.StartCoroutine(bootstrap.StartSyncNextFrame());
        }

        private void Awake()
        {
            if (instance != null && instance != this)
            {
                Object.Destroy(gameObject);
                return;
            }

            instance = this;
            Object.DontDestroyOnLoad(gameObject);
            InitializeOwnedComponents();
        }

        private void OnDestroy()
        {
            if (instance == this)
            {
                instance = null;
            }
        }

        private void InitializeOwnedComponents()
        {
            if (wallet == null)
            {
                wallet = new TelegramOnlineWallet();
            }

            if (syncClient == null)
            {
                syncClient = GetComponent<TelegramOnlineWalletSyncClient>();
                if (syncClient == null)
                {
                    syncClient = gameObject.AddComponent<TelegramOnlineWalletSyncClient>();
                }
            }
        }

        private IEnumerator StartSyncNextFrame()
        {
            yield return null;

            if (instance != this || syncStarted)
            {
                yield break;
            }

            syncStarted = true;
            syncClient.RequestSync(wallet, HandleSyncCompleted);
        }

        private void HandleSyncCompleted(TelegramOnlineWalletSyncResult result)
        {
            if (result != null && result.IsSuccess)
            {
                return;
            }

            var status = result != null ? result.Status.ToString() : "Unknown";
            var error = result != null ? result.Error : "No result was returned.";
            Debug.LogWarning("Telegram Online Wallet startup sync did not complete (" + status + "): " + error,
                this);
        }
    }
}
