package uk.co.benjaminmercer.lanyard;

import android.app.NotificationChannel;
import android.app.NotificationManager;
import android.content.Context;
import android.content.Intent;
import android.net.Uri;
import android.os.Bundle;
import androidx.activity.EdgeToEdge;
import androidx.webkit.WebViewCompat;
import androidx.webkit.WebViewFeature;
import com.getcapacitor.BridgeActivity;
import io.capawesome.capacitorjs.plugins.appshortcuts.AppShortcutsPlugin;
import java.util.Collections;

public class MainActivity extends BridgeActivity {

    // Where lanyardMobile.js keeps the shifts saved for offline viewing (Capacitor Preferences).
    private static final String PREFERENCES_GROUP = "CapacitorStorage";
    private static final String SAVED_SHIFTS_KEY = "lanyard.savedShifts";

    @Override
    protected void onCreate(Bundle savedInstanceState) {
        // Before the bridge starts, so the site can ask it from its first page.
        registerPlugin(LanyardAppPlugin.class);
        forgetLinkOnShortcut(getIntent());
        super.onCreate(savedInstanceState);
        EdgeToEdge.enable(this);
        createNotificationChannel();
        shareSavedShiftsWithOfflinePage();
    }

    @Override
    protected void onNewIntent(Intent intent) {
        forgetLinkOnShortcut(intent);
        super.onNewIntent(intent);
    }

    // A shortcut under the app's icon (hold the icon down) arrives as a VIEW intent, the same
    // kind a Lanyard link does, and the shortcuts plugin gives it whatever address the app was
    // started with when the shortcut was made. If that was a link from an email, every tap on the
    // shortcut would open that email's page as well. A shortcut says where to go by its id alone
    // (lanyardMobile.js follows it), so the address comes off before anything reads the intent.
    //
    // Opening the app again from the recent apps list hands back the intent it was first started
    // with. A shortcut tapped then was followed then; this time the id comes off too, so the app
    // opens where it normally does.
    private static void forgetLinkOnShortcut(Intent intent) {
        if (intent == null || !intent.hasExtra(AppShortcutsPlugin.INTENT_EXTRA_ITEM_NAME)) {
            return;
        }

        intent.setData(null);

        if ((intent.getFlags() & Intent.FLAG_ACTIVITY_LAUNCHED_FROM_HISTORY) != 0) {
            intent.removeExtra(AppShortcutsPlugin.INTENT_EXTRA_ITEM_NAME);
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
