package uk.co.benjaminmercer.lanyard;

import com.getcapacitor.JSObject;
import com.getcapacitor.Plugin;
import com.getcapacitor.PluginCall;
import com.getcapacitor.PluginMethod;
import com.getcapacitor.annotation.CapacitorPlugin;
import com.google.firebase.FirebaseApp;

// Questions the site's scripts ask the Android app (window.Capacitor.Plugins.LanyardApp).
@CapacitorPlugin(name = "LanyardApp")
public class LanyardAppPlugin extends Plugin {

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
