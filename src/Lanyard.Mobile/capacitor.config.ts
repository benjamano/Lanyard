import type { CapacitorConfig } from '@capacitor/cli';
// The Lanyard app for iPhone and Android. It shows the live site (server.url), so every page and
// fix ships with the website and only native changes need a store release. The site's
// lanyardMobile.js adds the app-only parts (saving your shifts for offline viewing).
// app-url.mjs says which site (LANYARD_APP_URL overrides it for a dev server).
import { serverUrl } from './app-url.mjs';

const config: CapacitorConfig = {
  appId: 'uk.co.benjaminmercer.lanyard',
  appName: 'Lanyard',
  webDir: 'www',
  // Lets the server and logs tell app traffic from a browser's.
  appendUserAgent: 'LanyardApp',
  backgroundColor: '#ffffff',
  server: {
    url: serverUrl,
    // Shown when the site can't be reached (no signal at start-up): the shifts saved on the phone.
    errorPath: 'offline.html',
    cleartext: serverUrl.startsWith('http://'),
  },
  android: {
    // Plain-HTTP dev servers only; production is HTTPS.
    allowMixedContent: false,
  },
  ios: {
    // Edge to edge: the site draws under the status bar and home indicator itself (App.razor's
    // lanyard-ios-app styles, with viewport-fit=cover), so iOS mustn't add its own white margins.
    // The site's change is live at once; this one needs a new app build.
    contentInset: 'never',
    // Tells the site this build draws edge to edge (App.razor's IsIosApp), so an older build,
    // which still has iOS's margins, never gets the site's as well. Keeps "LanyardApp" too.
    appendUserAgent: 'LanyardApp LanyardEdgeToEdge',
    // Swipe from the edge to go back, like Safari.
    allowsBackForwardNavigationGestures: true,
  },
  plugins: {
    // Show Lanyard's notifications even while the app is open, as the web version does.
    PushNotifications: {
      presentationOptions: ['banner', 'list', 'sound'],
    },
    SplashScreen: {
      launchShowDuration: 1500,
      launchAutoHide: true,
      backgroundColor: '#ffffff',
      showSpinner: false,
    },
  },
};

export default config;
