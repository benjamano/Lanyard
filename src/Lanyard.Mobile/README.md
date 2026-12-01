# Lanyard.Mobile

The Lanyard app for iPhone and Android: a [Capacitor](https://capacitorjs.com) shell that opens the live
site, so pages and fixes ship with the website and only native changes need a store release.

- `capacitor.config.ts` / `app-url.mjs`: the app id and the site it opens (`LANYARD_APP_URL` points a
  build at a dev server, e.g. `LANYARD_APP_URL=http://192.168.0.10:5197 npm run sync`).
- `www/offline.html`: shown when the site can't be reached at start-up. It draws the shifts saved on the
  phone with the site's own `lanyardMobile.js` (copied in by `scripts/copy-web.mjs`).
- `android/`: the Android project. `ios/` arrives with the iPhone build pipeline.
- `assets/`: icon and splash sources, made by `scripts/make-assets.mjs` from the site's λ icons.

Needs Node 24 or later (the Capacitor CLI refuses older), JDK 21 and the Android SDK for local builds.

```
npm ci
npm run sync            # copy the offline page's script, then cap sync
npm run assets          # regenerate icons and splash screens
cd android && ./gradlew assembleDebug
```

Releases to Google Play run from GitHub Actions: **Mobile app (Android)** > Run workflow (see the top of
`.github/workflows/mobile-android.yml` for the secrets it needs).
