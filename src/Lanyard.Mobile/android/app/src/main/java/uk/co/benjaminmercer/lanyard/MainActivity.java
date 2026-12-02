package uk.co.benjaminmercer.lanyard;

import android.app.NotificationChannel;
import android.app.NotificationManager;
import android.content.Context;
import android.net.Uri;
import android.os.Bundle;
import androidx.activity.EdgeToEdge;
import androidx.webkit.WebSettingsCompat;
import androidx.webkit.WebViewCompat;
import androidx.webkit.WebViewFeature;
import com.getcapacitor.BridgeActivity;
import java.util.Collections;

public class MainActivity extends BridgeActivity {

    // Where lanyardMobile.js keeps the shifts saved for offline viewing (Capacitor Preferences).
    private static final String PREFERENCES_GROUP = "CapacitorStorage";
    private static final String SAVED_SHIFTS_KEY = "lanyard.savedShifts";

    @Override
    protected void onCreate(Bundle savedInstanceState) {
        // Before the bridge starts, so the site can ask it from its first page.
        registerPlugin(LanyardAppPlugin.class);
        super.onCreate(savedInstanceState);
        EdgeToEdge.enable(this);
        createNotificationChannel();
        allowPasskeys();
        shareSavedShiftsWithOfflinePage();
    }

    // Face ID / fingerprint sign-in (passkeys). Android's WebView has WebAuthn switched off unless
    // the app asks for it. "For app" signs in as this app, which the site vouches for in its
    // /.well-known/assetlinks.json (get_login_creds), so the passkeys are the same ones Chrome uses.
    // Older WebViews without the feature keep password sign-in.
    private void allowPasskeys() {
        if (WebViewFeature.isFeatureSupported(WebViewFeature.WEB_AUTHENTICATION)) {
            WebSettingsCompat.setWebAuthenticationSupport(
                getBridge().getWebView().getSettings(),
                WebSettingsCompat.WEB_AUTHENTICATION_SUPPORT_FOR_APP
            );
        }
    }

    // The one channel Lanyard's notifications arrive on, so phone settings name it properly
    // instead of "Miscellaneous". Creating it again is a no-op.
    private void createNotificationChannel() {
        NotificationChannel channel = new NotificationChannel(
            getString(R.string.notification_channel_id),
            getString(R.string.notification_channel_name),
            NotificationManager.IMPORTANCE_HIGH
        );
        channel.setDescription(getString(R.string.notification_channel_description));
        getSystemService(NotificationManager.class).createNotificationChannel(channel);
    }

    // The offline start page (server.errorPath, offline.html) runs on Android at the app's own
    // address (https://localhost) without Capacitor's plugins, so it can't read the saved shifts
    // itself. This answers its request with them, read-only, and only to that page: the listener is
    // limited to the offline page's origin and to the top frame, so the live site and anything it
    // embeds never get it.
    private void shareSavedShiftsWithOfflinePage() {
        String errorUrl = getBridge().getErrorUrl();
        if (errorUrl == null || !WebViewFeature.isFeatureSupported(WebViewFeature.WEB_MESSAGE_LISTENER)) {
            return;
        }

        Uri offlinePage = Uri.parse(errorUrl);
        String origin = offlinePage.getScheme() + "://" + offlinePage.getAuthority();

        WebViewCompat.addWebMessageListener(
            getBridge().getWebView(),
            "lanyardSavedShifts",
            Collections.singleton(origin),
            (view, message, sourceOrigin, isMainFrame, replyProxy) -> {
                if (!isMainFrame) {
                    return;
                }
                String saved = getSharedPreferences(PREFERENCES_GROUP, Context.MODE_PRIVATE).getString(SAVED_SHIFTS_KEY, null);
                replyProxy.postMessage(saved == null ? "" : saved);
            }
        );
    }
}
