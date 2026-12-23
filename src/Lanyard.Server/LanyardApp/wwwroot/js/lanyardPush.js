// lanyardPush.js - this browser's push subscription, for NotificationsCard, InstallAppPrompt and
// DeviceSync. The server side is IPushSubscriptionService; this file only talks to the browser.
// Inside the iPhone and Android apps the same calls use the phone's own notifications instead
// (nativePush, below), so the buttons and the device list work unchanged.
window.lanyardPush = (() => {
    function supported() {
        return 'serviceWorker' in navigator && 'PushManager' in window && 'Notification' in window;
    }

    function keyToBytes(base64url) {
        const padded = (base64url + '='.repeat((4 - base64url.length % 4) % 4)).replace(/-/g, '+').replace(/_/g, '/');
        const raw = atob(padded);
        const bytes = new Uint8Array(raw.length);

        for (let i = 0; i < raw.length; i++) {
            bytes[i] = raw.charCodeAt(i);
        }

        return bytes;
    }

    // A subscription is tied to the server's public key; after a key change it can never work again.
    function matchesKey(subscription, publicKey) {
        const current = subscription.options && subscription.options.applicationServerKey;

        if (!current) {
            return true;
        }

        const a = new Uint8Array(current);
        const b = keyToBytes(publicKey);

        return a.length === b.length && a.every((value, i) => value === b[i]);
    }

    function toJson(subscription) {
        const json = subscription.toJSON();

        return { endpoint: json.endpoint, p256dh: json.keys.p256dh, auth: json.keys.auth };
    }

    async function registration() {
        const existing = await navigator.serviceWorker.getRegistration();

        return existing || navigator.serviceWorker.register('/service-worker.js');
    }

    async function currentSubscription() {
        if (!supported()) {
            return null;
        }

        const reg = await navigator.serviceWorker.getRegistration();

        return reg ? reg.pushManager.getSubscription() : null;
    }

    const webPush = {
        supported,

        async getState() {
            let subscription = null;

            try {
                subscription = await currentSubscription();
            } catch {
                // Treated as not subscribed.
            }

            return {
                supported: supported(),
                permission: 'Notification' in window ? Notification.permission : 'unsupported',
                endpoint: subscription ? subscription.endpoint : null
            };
        },

        // The permission request has to run inside the tap itself. Blazor's @onclick goes to the
        // server and back first, and iPhone treats a prompt raised after that as unprompted and
        // silently refuses it. So the button gets a plain listener, and .NET hears the result.
        bindEnableButton(element, dotNetRef, publicKey) {
            if (!element || element._lanyardPushBound) {
                return;
            }

            element._lanyardPushBound = true;

            element.addEventListener('click', async () => {
                try {
                    const permission = await Notification.requestPermission();

                    if (permission !== 'granted') {
                        await dotNetRef.invokeMethodAsync('OnPushResult', permission, null);
                        return;
                    }

                    const reg = await registration();
                    let subscription = await reg.pushManager.getSubscription();

                    if (subscription && !matchesKey(subscription, publicKey)) {
                        await subscription.unsubscribe();
                        subscription = null;
                    }

                    if (!subscription) {
                        subscription = await reg.pushManager.subscribe({ userVisibleOnly: true, applicationServerKey: keyToBytes(publicKey) });
                    }

                    await dotNetRef.invokeMethodAsync('OnPushResult', 'granted', toJson(subscription));
                } catch (error) {
                    console.warn('Turning on notifications failed', error);

                    try {
                        await dotNetRef.invokeMethodAsync('OnPushResult', 'error', null);
                    } catch {
                        // Component has gone.
                    }
                }
            });
        },

        // Run on every app load while signed in. Reports this browser's existing subscription so
        // the server can refresh it (or move it to whoever is signed in now). Never creates one:
        // a new subscription only ever comes from someone tapping "Turn on", so the next person on
        // a shared browser isn't signed up just because permission was granted before.
        // After a server key change the old subscription is replaced, since it would never work.
        async sync(publicKey) {
            try {
                if (!publicKey || !supported() || Notification.permission !== 'granted') {
                    return null;
                }

                let subscription = await currentSubscription();

                if (!subscription) {
                    return null;
                }

                if (!matchesKey(subscription, publicKey)) {
                    await subscription.unsubscribe();
                    const reg = await registration();
                    subscription = await reg.pushManager.subscribe({ userVisibleOnly: true, applicationServerKey: keyToBytes(publicKey) });
                }

                return toJson(subscription);
            } catch (error) {
                console.warn('Push sync failed', error);
                return null;
            }
        },

        // Turns push off in this browser. Returns the endpoint that was removed, for the server.
        async unsubscribe() {
            try {
                const subscription = await currentSubscription();

                if (!subscription) {
                    return null;
                }

                const endpoint = subscription.endpoint;
                await subscription.unsubscribe();

                return endpoint;
            } catch (error) {
                console.warn('Turning off notifications failed', error);
                return null;
            }
        }
    };

    return nativePush() ?? webPush;
})();

// The apps' notifications (@capacitor/push-notifications): Firebase on Android, Apple's service on
// iPhone. The phone's token is reported as a subscription whose endpoint is "fcm:<token>" or
// "apns:<token>" (NativePushEndpoint on the server), so it is stored, listed, tested and removed on
// sign-out like a browser's. Tapping a notification opens the page it's about.
function nativePush() {
    const capacitor = window.Capacitor;
    const plugin = capacitor?.isNativePlatform?.() ? capacitor.Plugins?.PushNotifications : null;

    if (!plugin) {
        return null;
    }

    const ENDPOINT_KEY = 'lanyard.nativePushEndpoint';
    const prefix = capacitor.getPlatform() === 'ios' ? 'apns:' : 'fcm:';

    // The token arrives in an event after register(); one listener serves every request.
    let waiting = [];
    plugin.addListener('registration', ({ value }) => {
        const endpoint = prefix + value;
        try {
            localStorage.setItem(ENDPOINT_KEY, endpoint); // PushSignOut reads it.
        } catch {
            // Only sign-out's removal misses it; the server drops a dead token on its own.
        }
        waiting.forEach(w => w.resolve(endpoint));
        waiting = [];
    });
    plugin.addListener('registrationError', error => {
        waiting.forEach(w => w.reject(new Error(error?.error || 'registration failed')));
        waiting = [];
    });

    // A tap on a notification: open the page it's about (only pages on this site).
    plugin.addListener('pushNotificationActionPerformed', action => {
        const url = action?.notification?.data?.url;
        try {
            const target = new URL(url, location.origin);
            if (target.origin === location.origin) {
                location.assign(target.href);
            }
        } catch {
            // No page to open.
        }
    });

    function register() {
        return new Promise((resolve, reject) => {
            const timer = setTimeout(() => reject(new Error('no token from the phone')), 15000);
            waiting.push({
                resolve: value => { clearTimeout(timer); resolve(value); },
                reject: error => { clearTimeout(timer); reject(error); }
            });
            plugin.register().catch(error => {
                clearTimeout(timer);
                reject(error);
            });
        });
    }

    const asSubscription = endpoint => ({ endpoint, p256dh: 'native', auth: 'native' });

    // Android builds without Firebase set up would crash on register(), so ask the app first
    // (LanyardAppPlugin). iPhone needs nothing extra.
    let readiness = null;
    function ready() {
        readiness ??= capacitor.getPlatform() === 'ios'
            ? Promise.resolve(true)
            : Promise.resolve(capacitor.Plugins?.LanyardApp?.pushStatus?.())
                .then(status => !!status?.ready, () => false);
        return readiness;
    }

    // The phone's permission in the browser's words.
    async function permission() {
        const { receive } = await plugin.checkPermissions();
        return receive === 'granted' ? 'granted' : receive === 'denied' ? 'denied' : 'default';
    }

    function savedEndpoint() {
        try {
            return localStorage.getItem(ENDPOINT_KEY);
        } catch {
            return null;
        }
    }

    return {
        supported: () => true,

        async getState() {
            if (!(await ready())) {
                return { supported: false, permission: 'unsupported', endpoint: null };
            }
            let current = 'default';
            try {
                current = await permission();
            } catch {
                // Treated as not asked yet.
            }
            return { supported: true, permission: current, endpoint: current === 'granted' ? savedEndpoint() : null };
        },

        // Same contract as the browser version: a plain listener, so the phone's own permission
        // question appears straight from the tap.
        bindEnableButton(element, dotNetRef) {
            if (!element || element._lanyardPushBound) {
                return;
            }

            element._lanyardPushBound = true;

            element.addEventListener('click', async () => {
                try {
                    if (!(await ready())) {
                        await dotNetRef.invokeMethodAsync('OnPushResult', 'unsupported', null);
                        return;
                    }

                    const { receive } = await plugin.requestPermissions();

                    if (receive !== 'granted') {
                        await dotNetRef.invokeMethodAsync('OnPushResult', receive === 'denied' ? 'denied' : 'default', null);
                        return;
                    }

                    await dotNetRef.invokeMethodAsync('OnPushResult', 'granted', asSubscription(await register()));
                } catch (error) {
                    console.warn('Turning on notifications failed', error);

                    try {
                        await dotNetRef.invokeMethodAsync('OnPushResult', 'error', null);
                    } catch {
                        // Component has gone.
                    }
                }
            });
        },

        // Every app load while signed in: reports the phone's current token (they change now and
        // then), and which one it replaces so the old device row goes. Like the browser version, it
        // never signs anyone up: only a phone someone turned notifications on for (and hasn't signed
        // out of since) has a saved endpoint, even though the phone's permission stays granted.
        async sync() {
            try {
                const previous = savedEndpoint();
                if (!previous || !(await ready()) || (await permission()) !== 'granted') {
                    return null;
                }
                const endpoint = await register();
                return { ...asSubscription(endpoint), replaces: endpoint !== previous ? previous : null };
            } catch (error) {
                console.warn('Push sync failed', error);
                return null;
            }
        },

        async unsubscribe() {
            const endpoint = savedEndpoint();
            try {
                if (await ready()) {
                    await plugin.unregister();
                }
                localStorage.removeItem(ENDPOINT_KEY);
            } catch (error) {
                console.warn('Turning off notifications failed', error);
            }
            return endpoint;
        }
    };
}

