namespace Lanyard.API.Controllers
{
    // Signing out of a browser also turns off that browser's push notifications, so a shared phone
    // or the till PC doesn't keep showing someone's shift alerts after they've gone. The sign-out
    // paths pass through a self-submitting form page, so the unsubscribe happens there: the script
    // unsubscribes the browser, puts the endpoint in a hidden field, then submits. The POST removes
    // the matching row for the person signing out. If anything is slow or fails the form is
    // submitted anyway after a short wait; an unsubscribed browser can't receive pushes, and the
    // server drops the row the next time its push service answers 410.
    //
    // A session that timed out (AutoLogoutManager) is not the person leaving the device, so it
    // uses PlainSubmitScript and keeps notifications on: a phone would otherwise lose them every
    // time the session expired, and nothing turns them back on by itself.
    internal static class PushSignOut
    {
        public const string EndpointField = "pushEndpoint";

        public static string HiddenField => $"""<input type="hidden" name="{EndpointField}" value="" />""";

        public static string SubmitScript(string formId) => Script(formId, unsubscribe: true);

        // Sends the endpoint without unsubscribing. Pairing uses this: the browser is only
        // unsubscribed once the pairing has actually succeeded (UnsubscribeThenGoPage).
        public static string CaptureEndpointScript(string formId) => Script(formId, unsubscribe: false);

        public static string PlainSubmitScript(string formId) =>
            $"<script>document.getElementById('{formId}').submit();</script>";

        // The page a successful POST returns instead of a plain redirect: unsubscribes this browser,
        // then moves on (after a short wait at most).
        public static string UnsubscribeThenGoPage(string title, string url) => $$"""
            <!DOCTYPE html>
            <html lang="en">
            <head>
                <meta charset="utf-8" />
                <title>{{title}}</title>
                <meta name="robots" content="noindex" />
            </head>
            <body>
                <noscript><a href="{{url}}">Continue</a></noscript>
                <script>
                (function () {
                    var gone = false;
                    function go() { if (!gone) { gone = true; location.replace('{{url}}'); } }
                    setTimeout(go, 1500);
                    try {
                        if (!('serviceWorker' in navigator)) { go(); return; }
                        navigator.serviceWorker.getRegistration()
                            .then(function (reg) { return reg && reg.pushManager ? reg.pushManager.getSubscription() : null; })
                            .then(function (sub) { return sub ? sub.unsubscribe().then(go, go) : go(); })
                            .catch(go);
                    } catch (e) { go(); }
                })();
                </script>
            </body>
            </html>
            """;

        // Signing out in the iPhone/Android app also wipes the shifts it saved for offline viewing
        // (lanyardMobile.js), so the next person on a shared phone can't see them. The form page
        // doesn't load lanyardMobile.js, so this talks to Capacitor directly. Harmless in a browser.
        internal const string SavedShiftsKey = "lanyard.savedShifts";

        // Where lanyardPush.js keeps the app's own push endpoint ("fcm:"/"apns:" + token).
        internal const string NativeEndpointKey = "lanyard.nativePushEndpoint";

        private static string NativeUnsubscribe => $$"""
                        try { localStorage.removeItem('{{NativeEndpointKey}}'); } catch (e) { }
                        Promise.resolve(nativePush.unregister()).then(go, go);
            """;

        private static string ClearSavedShifts => $$"""
                try {
                    var prefs = window.Capacitor && window.Capacitor.Plugins && window.Capacitor.Plugins.Preferences;
                    if (prefs) { prefs.remove({ key: '{{SavedShiftsKey}}' }); }
                    localStorage.removeItem('{{SavedShiftsKey}}');
                } catch (e) { }
            """;

        private static string Script(string formId, bool unsubscribe) => $$"""
            <script>
            (function () {
                {{(unsubscribe ? ClearSavedShifts : "")}}
                var form = document.getElementById('{{formId}}');
                var sent = false;
                function go() { if (!sent) { sent = true; form.submit(); } }
                setTimeout(go, 1500);
                try {
                    // The iPhone/Android app: its device is the phone's token (lanyardPush.js).
                    var nativePush = window.Capacitor && window.Capacitor.Plugins && window.Capacitor.Plugins.PushNotifications;
                    var nativeEndpoint = null;
                    try { nativeEndpoint = localStorage.getItem('{{NativeEndpointKey}}'); } catch (e) { }
                    if (nativePush && nativeEndpoint) {
                        form.elements['{{EndpointField}}'].value = nativeEndpoint;
                        {{(unsubscribe ? NativeUnsubscribe : "go();")}}
                        return;
                    }
                    if (!('serviceWorker' in navigator)) { go(); return; }
                    navigator.serviceWorker.getRegistration()
                        .then(function (reg) { return reg && reg.pushManager ? reg.pushManager.getSubscription() : null; })
                        .then(function (sub) {
                            if (!sub) { go(); return; }
                            form.elements['{{EndpointField}}'].value = sub.endpoint;
                            {{(unsubscribe ? "return sub.unsubscribe().then(go, go);" : "go();")}}
                        })
                        .catch(go);
                } catch (e) { go(); }
            })();
            </script>
            """;
    }
}
