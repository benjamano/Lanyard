# Lanyard.Mobile

The Lanyard app for iPhone and Android: a [Capacitor](https://capacitorjs.com) shell that opens the live
site, so pages and fixes ship with the website and only native changes need a store release.

- `capacitor.config.ts` / `app-url.mjs`: the app id and the site it opens (`LANYARD_APP_URL` points a
  build at a dev server, e.g. `LANYARD_APP_URL=http://192.168.0.10:5197 npm run sync`).
- `web/offline.html`: shown when the site can't be reached at start-up. `scripts/copy-web.mjs` builds
  `www/offline.html` from it with the site's own `lanyardMobile.js` inline, so it draws the shifts saved
  on the phone exactly as the site does. On Android that page has no plugins, so `MainActivity` hands
  it the saved copy over a message channel only that page can use.
- `android/`: the Android project.
- `ios/`: the iPhone project (iPhone only, no iPad layout). `App/App.entitlements` lets Lanyard links open
  in the app and share the site's sign-ins; `App/PrivacyInfo.xcprivacy` is Apple's privacy manifest.
  Built on GitHub's Macs (`.github/workflows/mobile-ios.yml`), so no Mac is needed.
- `assets/`: icon and splash sources, made by `scripts/make-assets.mjs` from the site's λ icons.
- App touches: `@capacitor/haptics`, `@capawesome/capacitor-badge` and `@capawesome/capacitor-app-shortcuts`
  give the site a tick under the finger, a number on the app's icon and shortcuts when the icon is held
  down. The site decides when (`lanyardShell.js`, "App touches"); the app only carries the plugins, the
  shortcut icons (`android/app/src/main/res/drawable/shortcut_*.xml`, made by `npm run shortcut-icons`
  from the site's own icons) and two small hooks: `SceneDelegate.swift` passes a tapped shortcut to the
  plugin, and `MainActivity` takes the old link off a shortcut's intent.

Needs Node 24 or later (the Capacitor CLI refuses older), JDK 21 and the Android SDK for local builds.

```
npm ci
npm run sync            # copy the offline page's script, then cap sync
npm run assets          # regenerate icons and splash screens
npm run shortcut-icons  # redraw the Android shortcut icons after a menu icon is added
cd android && ./gradlew assembleDebug
```

Releases run from GitHub Actions: **Mobile app (Android)** uploads to Google Play and **Mobile app
(iPhone)** uploads to App Store Connect / TestFlight (see the top of each workflow for the secrets).
