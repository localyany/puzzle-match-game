using System;
using System.Runtime.InteropServices;

using UnityEngine;

namespace GameVanilla.Game.Telegram
{
    /// <summary>
    /// Result of a Telegram WebApp initData request.
    /// The raw initData string is present only on success and is never stored by the bridge.
    /// </summary>
    public enum TelegramWebAppInitDataStatus
    {
        Success,
        TelegramUnavailable,
        InitDataEmpty,
        InvalidArguments,
        SendFailed,
        Busy,
        NotSupported,
        UnexpectedError
    }

    public sealed class TelegramWebAppInitDataResult
    {
        internal TelegramWebAppInitDataResult(TelegramWebAppInitDataStatus status, string initData, string error)
        {
            Status = status;
            InitData = initData;
            Error = error;
        }

        public TelegramWebAppInitDataStatus Status { get; }
        public string InitData { get; }
        public string Error { get; }
        public bool IsSuccess => Status == TelegramWebAppInitDataStatus.Success;

        // Never include InitData in ToString so an accidental log cannot expose it.
        public override string ToString()
        {
            return string.IsNullOrEmpty(Error)
                ? nameof(TelegramWebAppInitDataResult) + "(" + Status + ")"
                : nameof(TelegramWebAppInitDataResult) + "(" + Status + ": " + Error + ")";
        }
    }

    /// <summary>
    /// C# wrapper around Assets/Plugins/WebGL/TelegramWebAppBridge.jslib.
    /// Call RequestInitData from the main thread. It reads window.Telegram.WebApp.initData on demand,
    /// passes it to OnTelegramInitDataReceived through Unity SendMessage, and forwards it to the
    /// caller's callback without keeping the raw string in a field, PlayerPrefs or a file.
    /// </summary>
    public sealed class TelegramWebAppBridge : MonoBehaviour
    {
        private const string HostObjectName = "TelegramWebAppBridgeHost";
        private const string CallbackMethodName = "OnTelegramInitDataReceived";

        private const int NativeStatusOk = 0;
        private const int NativeStatusTelegramUnavailable = 1;
        private const int NativeStatusInitDataEmpty = 2;
        private const int NativeStatusInvalidArguments = 3;
        private const int NativeStatusSendFailed = 4;

        private static TelegramWebAppBridge instance;

        private Action<TelegramWebAppInitDataResult> pendingCallback;
        private bool requestInProgress;

        /// <summary>
        /// True only in a WebGL player build, where the .jslib bridge is available.
        /// </summary>
        public static bool IsSupported
        {
            get
            {
#if UNITY_WEBGL && !UNITY_EDITOR
                return true;
#else
                return false;
#endif
            }
        }

        private void Awake()
        {
            if (instance != null && instance != this)
            {
                Destroy(this);
                return;
            }

            instance = this;
        }

        private void OnDestroy()
        {
            if (instance == this)
            {
                instance = null;
            }

            pendingCallback = null;
            requestInProgress = false;
        }

        /// <summary>
        /// Requests the raw Telegram.WebApp.initData string.
        /// Only one request can be in progress at a time. The callback is invoked with a safe error
        /// status outside WebGL, when Telegram is unavailable, when initData is empty, or when busy.
        /// </summary>
        /// <param name="callback">Receives the result. InitData must only be used for the intended transfer.</param>
        /// <returns>True when the request was dispatched to WebGL; false when it was rejected or unavailable.</returns>
        public static bool RequestInitData(Action<TelegramWebAppInitDataResult> callback)
        {
            if (callback == null)
            {
                throw new ArgumentNullException(nameof(callback));
            }

#if UNITY_WEBGL && !UNITY_EDITOR
            var bridge = EnsureInstance();
            return bridge.BeginRequest(callback);
#else
            callback(new TelegramWebAppInitDataResult(
                TelegramWebAppInitDataStatus.NotSupported,
                null,
                "Telegram WebApp initData is only available in a WebGL player."));
            return false;
#endif
        }

        /// <summary>
        /// Receives the raw initData from the WebGL bridge via Unity SendMessage.
        /// Must remain public with exactly one string parameter because SendMessage calls it by name.
        /// </summary>
        public void OnTelegramInitDataReceived(string initData)
        {
            if (!requestInProgress)
            {
                return;
            }

            if (string.IsNullOrWhiteSpace(initData))
            {
                CompleteRequest(
                    TelegramWebAppInitDataStatus.InitDataEmpty,
                    null,
                    "Telegram.WebApp.initData is unavailable or empty.");
                return;
            }

            CompleteRequest(TelegramWebAppInitDataStatus.Success, initData, null);
        }

        private void CompleteRequest(TelegramWebAppInitDataStatus status, string initData, string error)
        {
            var callback = pendingCallback;
            pendingCallback = null;
            requestInProgress = false;

            if (callback != null)
            {
                callback(new TelegramWebAppInitDataResult(status, initData, error));
            }
        }

#if UNITY_WEBGL && !UNITY_EDITOR
        [DllImport("__Internal")]
        private static extern int TelegramWebAppBridge_RequestInitData(string gameObjectName, string callbackMethod);

        private static TelegramWebAppBridge EnsureInstance()
        {
            if (instance != null)
            {
                return instance;
            }

            var host = new GameObject(HostObjectName);
            DontDestroyOnLoad(host);
            var bridge = host.AddComponent<TelegramWebAppBridge>();
            if (instance == null)
            {
                instance = bridge;
            }

            return bridge;
        }

        private bool BeginRequest(Action<TelegramWebAppInitDataResult> callback)
        {
            if (requestInProgress)
            {
                callback(new TelegramWebAppInitDataResult(
                    TelegramWebAppInitDataStatus.Busy,
                    null,
                    "Another initData request is already in progress."));
                return false;
            }

            pendingCallback = callback;
            requestInProgress = true;

            int nativeStatus;
            try
            {
                // The .jslib function sends the raw initData to this GameObject and the
                // OnTelegramInitDataReceived method. SendMessage may invoke the callback synchronously,
                // so requestInProgress is checked again after the native call returns.
                nativeStatus = TelegramWebAppBridge_RequestInitData(gameObject.name, CallbackMethodName);
            }
            catch (Exception exception)
            {
                if (requestInProgress)
                {
                    CompleteRequest(
                        TelegramWebAppInitDataStatus.UnexpectedError,
                        null,
                        "Native Telegram bridge call failed: " + exception.Message);
                }

                return false;
            }

            if (!requestInProgress)
            {
                return true;
            }

            if (nativeStatus == NativeStatusOk)
            {
                return true;
            }

            CompleteRequest(MapNativeError(nativeStatus), null, GetNativeErrorMessage(nativeStatus));
            return false;
        }

        private static TelegramWebAppInitDataStatus MapNativeError(int nativeStatus)
        {
            switch (nativeStatus)
            {
                case NativeStatusTelegramUnavailable:
                    return TelegramWebAppInitDataStatus.TelegramUnavailable;
                case NativeStatusInitDataEmpty:
                    return TelegramWebAppInitDataStatus.InitDataEmpty;
                case NativeStatusInvalidArguments:
                    return TelegramWebAppInitDataStatus.InvalidArguments;
                case NativeStatusSendFailed:
                    return TelegramWebAppInitDataStatus.SendFailed;
                default:
                    return TelegramWebAppInitDataStatus.UnexpectedError;
            }
        }

        private static string GetNativeErrorMessage(int nativeStatus)
        {
            switch (nativeStatus)
            {
                case NativeStatusTelegramUnavailable:
                    return "window.Telegram.WebApp is unavailable.";
                case NativeStatusInitDataEmpty:
                    return "Telegram.WebApp.initData is unavailable or empty.";
                case NativeStatusInvalidArguments:
                    return "The Telegram bridge received invalid target arguments.";
                case NativeStatusSendFailed:
                    return "Unity SendMessage could not be called from the Telegram bridge.";
                default:
                    return "The Telegram bridge returned an unexpected status: " + nativeStatus + ".";
            }
        }
#endif
    }
}
