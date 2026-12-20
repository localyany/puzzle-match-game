mergeInto(LibraryManager.library, {
  // Requests the raw Telegram.WebApp.initData string and delivers it to Unity through SendMessage.
  // Return status codes (safe to log/return, contain no initData):
  //   0 - initData was passed to SendMessage
  //   1 - window.Telegram.WebApp is unavailable
  //   2 - initData is missing or empty
  //   3 - invalid argument (empty GameObject or callback method name)
  //   4 - SendMessage is unavailable or threw an exception
  TelegramWebAppBridge_RequestInitData: function (gameObjectNamePtr, callbackMethodPtr) {
    var STATUS_OK = 0;
    var STATUS_TELEGRAM_UNAVAILABLE = 1;
    var STATUS_INIT_DATA_EMPTY = 2;
    var STATUS_INVALID_ARGUMENTS = 3;
    var STATUS_SEND_FAILED = 4;

    function readUtf8String(ptr) {
      if (!ptr || typeof UTF8ToString !== 'function') {
        return '';
      }
      return UTF8ToString(ptr);
    }

    var gameObjectName = readUtf8String(gameObjectNamePtr);
    var callbackMethod = readUtf8String(callbackMethodPtr);
    if (!gameObjectName || !callbackMethod) {
      return STATUS_INVALID_ARGUMENTS;
    }

    var webApp = (typeof window !== 'undefined' && window.Telegram && window.Telegram.WebApp)
      ? window.Telegram.WebApp
      : null;
    if (!webApp) {
      return STATUS_TELEGRAM_UNAVAILABLE;
    }

    var initData = webApp.initData;
    if (typeof initData !== 'string' || initData.trim().length === 0) {
      return STATUS_INIT_DATA_EMPTY;
    }

    try {
      if (typeof window !== 'undefined' &&
          window.unityInstance &&
          typeof window.unityInstance.SendMessage === 'function') {
        window.unityInstance.SendMessage(gameObjectName, callbackMethod, initData);
      } else if (typeof SendMessage === 'function') {
        SendMessage(gameObjectName, callbackMethod, initData);
      } else {
        return STATUS_SEND_FAILED;
      }
    } catch (e) {
      return STATUS_SEND_FAILED;
    }

    return STATUS_OK;
  }
});
