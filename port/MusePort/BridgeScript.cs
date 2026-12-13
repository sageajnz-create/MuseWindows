using System.Collections.Generic;
using System.IO;

namespace MusePort;

/// <summary>
/// JavaScript injected into every document before page scripts run.
/// Mirrors what the macOS WKWebView host does:
///  - flags the page as the Windows app (window.__hatchWindowsApp / __hatchWindowsHost)
///  - provides window.__endoBoot = { surface: 'full-app' } (read once at bundle init)
///  - shims window.webkit.messageHandlers (endoHatch fire-and-forget,
///    endoRupload/endoDataExport/endoGeolocation request-reply) onto WebView2 messages
///  - exposes __museProvide() so the host can settle JS->native requests
///    through the page's own window.endoHatch.provide* methods.
/// </summary>
public static class BridgeScript
{
    public const string Injected = """
        window.__hatchWindowsApp = true;
        window.__hatchWindowsHost = true;
        window.__endoBoot = { surface: 'full-app', generation: 1 };
        (function () {
          var nextId = 1;
          var pending = {};
          window.__museBridgeReply = function (id, payload) {
            var p = pending[id];
            if (!p) return false;
            delete pending[id];
            if (payload && payload.__museError) p.reject(new Error(payload.__museError));
            else p.resolve(payload);
            return true;
          };
          function post(handler, payload, expectReply) {
            try {
              if (!expectReply) {
                window.chrome.webview.postMessage({ __musePort: true, handler: handler, payload: payload });
                return undefined;
              }
              var id = nextId++;
              var pr = new Promise(function (res, rej) { pending[id] = { resolve: res, reject: rej }; });
              window.chrome.webview.postMessage({ __musePort: true, handler: handler, payload: payload, reqId: id });
              return pr;
            } catch (e) { if (expectReply) return Promise.reject(e); }
          }
          function fire(handler) { return { postMessage: function (m) { post(handler, m, false); } }; }
          function reply(handler) { return { postMessage: function (m) { return post(handler, m, true); } }; }
          window.webkit = {
            messageHandlers: {
              endoHatch: fire('endoHatch'),
              endoRupload: reply('endoRupload'),
              endoDataExport: reply('endoDataExport'),
              endoGeolocation: reply('endoGeolocation'),
              endoAccountLanding: fire('endoAccountLanding'),
              endoLoginAppearance: fire('endoLoginAppearance')
            }
          };
          window.__museProvide = function (name, id, payload) {
            try {
              var f = window.endoHatch && window.endoHatch[name];
              if (typeof f !== 'function') return 'missing:' + name;
              f(id, payload);
              return 'ok';
            } catch (e) { return 'err:' + String(e && e.message || e); }
          };
          try {
            ['log', 'warn', 'error', 'info'].forEach(function (lvl) {
              var orig = console[lvl] ? console[lvl].bind(console) : null;
              console[lvl] = function () {
                try {
                  var parts = Array.prototype.map.call(arguments, function (x) {
                    try { return typeof x === 'string' ? x : JSON.stringify(x); } catch (e) { return String(x); }
                  });
                  window.chrome.webview.postMessage({
                    __musePort: true, handler: 'console',
                    payload: { level: lvl, message: parts.join(' ').slice(0, 4000) }
                  });
                } catch (e) {}
                if (orig) orig.apply(null, arguments);
              };
            });
          } catch (e) {}
        })();
        """;

    /// <summary>
    /// The window.endoHatch.init(...) payload a Windows host passes.
    /// Field names reverse-engineered from the bundle's init handler.
    /// HostCapabilities values are the Windows variants the JS accepts
    /// (deviceNoun 'pc', settingsApp 'windowsSettings', oauthCallbackClient 'muse_windows').
    /// </summary>
    public static string BuildInitJson(VmCredentials? creds = null, string? fileAccessSnapshotJson = null)
    {
        if (Options.InitJsonPath is { } path && File.Exists(path))
        {
            Log.Info($"Using init JSON override from {path}");
            return File.ReadAllText(path);
        }
        static string J(string? s) => System.Text.Json.JsonSerializer.Serialize(s);
        static string Jn(long? v) => v?.ToString(System.Globalization.CultureInfo.InvariantCulture) ?? "null";
        return $$"""
            {
              "surface": "full-app",
              "platform": "windows",
              "hostCapabilities": {
                "deviceNoun": "pc",
                "settingsApp": "windowsSettings",
                "macAppControlPane": "deviceControl",
                "fileAccess": { "grant": "inApp", "appPermissions": false, "blockedFoldersNeedAccess": false },
                "replaceVm": false,
                "oauthCallbackClient": "muse_windows"
              },
              "accountSession": "muse-windows-port",
              "computerControlGeneration": "0",
              "subscriptionViewerKey": null,
              "cookieSession": true,
              "nativeSettingsWindow": false,
              "nativeSpaceView": false,
              "nativeVoiceCall": { "status": "unavailable" },
              "metaConfig": { "values": {}, "hostFlags": {} },
              "isEmployee": false,
              "telemetryOwnerId": null,
              "displayName": "Muse",
              "nodeId": "muse-windows-port",
              "vms": [],
              "localConnectors": [],
              "appBehaviorSettings": null,
              "fileSystemAccessSettings": {{fileAccessSnapshotJson ?? "null"}},
              "scriptAccessSettings": null,
              "systemPermissions": null,
              "cuaSettings": null,
              "blockedAppsSettings": null,
              "shortcutSettings": null,
              "dictationSettings": null,
              "updateStatus": null,
              "gatewayUrl": {{J(creds?.GatewayUrl)}},
              "vmName": {{J(creds?.VmName)}},
              "vmAuthToken": {{J(creds?.VmAuthToken)}},
              "authTokenExpiresAt": {{Jn(creds?.AuthTokenExpiresAtMs)}},
              "noiseNotaryToken": {{J(creds?.NoiseNotaryToken)}},
              "vmId": {{J(creds?.VmId)}},
              "vmState": {{J(creds?.VmState)}}
            }
            """;
    }

    /// <summary>Maps a JS->native request action to the window.endoHatch.provide* settle method.</summary>
    public static readonly Dictionary<string, string> ProvideMap = new()
    {
        ["requestVmToken"] = "provideVmToken",
        ["ttsRequest"] = "provideTts",
        ["accountsCenterEntrypointRequest"] = "provideAccountsCenterEntrypoint",
        ["accountsCenterLinkRequest"] = "provideAccountsCenterLink",
        ["linkedBrowserTaskShow"] = "provideLinkedBrowserTaskShown",
        ["linkedBrowserTaskRequest"] = "provideLinkedBrowserTaskRequest",
        ["cardFillRequest"] = "provideCardFillRequest",
        ["museWalletCardsRequest"] = "provideMuseWalletCards",
        ["museWalletAddCardRequest"] = "provideMuseWalletAddCard",
        ["museWalletEditCardRequest"] = "provideMuseWalletEditCard",
        ["performTrustedPaste"] = "trustedPasteResult",
        ["vmWake"] = "provideVmWake",
        ["recoverAccountSession"] = "provideSessionRecovery",
        ["refreshToken"] = "provideTokenRefresh",
        ["gatewayRecoveryNeeded"] = "provideGatewayRecovery",
        ["getRecoverySecret"] = "provideRecoverySecret",
        ["deriveCvmKey"] = "provideCvmDerivedKey",
        ["openCvmPinChange"] = "provideCvmPinChange",
        ["readRecoverySecretForPinChange"] = "provideRecoverySecret",
        ["vestaAuth"] = "provideVestaAuth",
        ["setFileSystemAppAccess"] = "provideFileSystemAppAccess",
        ["setLanguagePreference"] = "provideLanguagePreference",
        ["setConnectorPermissionDefault"] = "provideConnectorPermissionDefault",
        ["submitHelpTicket"] = "provideHelpTicketResult",
        ["authorizeCvmKeyDisclosure"] = "provideCvmKeyDisclosure",
        ["readCvmProvisioningPins"] = "provideCvmProvisioningPins",
        ["readCvmHostDataPin"] = "provideCvmHostDataPin",
        ["resolveCvmFirstKeyWait"] = "provideCvmFirstKeyWait",
        ["leaseCvm"] = "provideCvmLease",
        ["openCvmSwitch"] = "provideCvmSwitch",
        ["connectionCommand"] = "provideConnectionCommand",
        ["setLockedComputerUse"] = "provideLockedComputerUse",
        ["requestSubscription"] = "provideSubscription",
        ["cvmWaitlistRequest"] = "provideCvmWaitlist",
        ["cvmValuePropsRequest"] = "provideCvmValueProps",
        ["vmRecoveryRequest"] = "provideVmRecovery",
        ["calendarEventDetails"] = "provideCalendarEvent",
        ["requestInviteReveal"] = "provideInviteReveal",
        ["chatTurnStarted"] = "provideChatTurnStarted",
    };

    public const string UnsupportedReplyJson = """{"ok":false,"error":"unsupported in Windows port"}""";
}
