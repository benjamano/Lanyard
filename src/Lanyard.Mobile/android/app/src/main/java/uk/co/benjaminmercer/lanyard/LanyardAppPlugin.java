package uk.co.benjaminmercer.lanyard;

import androidx.webkit.WebSettingsCompat;
import androidx.webkit.WebViewFeature;
import com.getcapacitor.JSObject;
import com.getcapacitor.Plugin;
import com.getcapacitor.PluginCall;
import com.getcapacitor.PluginMethod;
import com.getcapacitor.annotation.CapacitorPlugin;
import com.google.firebase.FirebaseApp;

// Questions the site's scripts ask the Android app (window.Capacitor.Plugins.LanyardApp).
@CapacitorPlugin(name = "LanyardApp")
public class LanyardAppPlugin extends Plugin {

    // Face ID / fingerprint sign-in (passkeys). Android's WebView has WebAuthn switched off unless
    // the app asks for it. "For app" signs in as this app, which the site vouches for in its
    // /.well-known/assetlinks.json (get_login_creds), so the passkeys are the ones Chrome uses; the
    // server accepts the app's origin (PasskeyOrigins). Plugins load before the bridge opens the
    // site, so the first page already has it. Older WebViews without it keep password sign-in.
    @Override
    public void load() {
        if (WebViewFeature.isFeatureSupported(WebViewFeature.WEB_AUTHENTICATION)) {
            WebSettingsCompat.setWebAuthenticationSupport(
                getBridge().getWebView().getSettings(),
                WebSettingsCompat.WEB_AUTHENTICATION_SUPPORT_FOR_APP
            );
        }
    }

    // Whether notifications can be turned on. @capacitor/push-notifications crashes the app if
    // Firebase isn't set up, which is the case for any build made without google-services.json (a
    // local or PR build); lanyardPush.js asks first and treats "not ready" as unsupported.
    @PluginMethod
    public void pushStatus(PluginCall call) {
        JSObject result = new JSObject();
        result.put("ready", !FirebaseApp.getApps(getContext()).isEmpty());
        call.resolve(result);
    }
}
