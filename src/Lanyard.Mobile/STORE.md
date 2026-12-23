# Publishing the Lanyard app

What has to be set up outside the code, in order, and what to type into the store listings. The apps are
published under Ben's personal developer accounts (no company yet); both stores let an app move to a company
account later without users reinstalling.

## 1. Accounts and keys

| What | Where | Then |
|---|---|---|
| Apple Developer Program (individual, $99/year) | developer.apple.com/programs/enroll | Note the **Team ID** (Membership) |
| App Store Connect API key, **Admin** role | App Store Connect > Users and Access > Integrations | GitHub secrets `APP_STORE_CONNECT_KEY_ID`, `APP_STORE_CONNECT_ISSUER_ID`, `APP_STORE_CONNECT_KEY_P8`, `APPLE_TEAM_ID` |
| APNs key | developer.apple.com > Keys > Apple Push Notifications service | Railway `Push__Native__ApnsKeyId`, `Push__Native__ApnsTeamId`, `Push__Native__ApnsPrivateKey` |
| Google Play Console (personal, $25 once) | play.google.com/console | Identity check can take a few days |
| Upload key | `keytool -genkey -v -keystore upload.jks -keyalg RSA -keysize 2048 -validity 10000 -alias upload` | GitHub secrets `ANDROID_KEYSTORE_BASE64` (`base64 -w0 upload.jks`), `ANDROID_KEYSTORE_PASSWORD`, `ANDROID_KEY_ALIAS`, `ANDROID_KEY_PASSWORD`. Keep the file safe |
| Play service account with release access | Play Console > Setup > API access | GitHub secret `PLAY_SERVICE_ACCOUNT_JSON` |
| Firebase project (free), Android app `uk.co.benjaminmercer.lanyard` | console.firebase.google.com | `google-services.json` into GitHub secret `GOOGLE_SERVICES_JSON`; a service-account key into Railway `Push__Native__FcmServiceAccountJson` |
| Site settings | Railway | `MobileApp__AppleTeamId`; `MobileApp__AndroidCertFingerprints__0`, `__1`, `__2`... = **every** SHA-256 under Play Console > Protected with Play > App signing (*Copy all certificate fingerprints*): the classical and post-quantum keys and any **previous** app signing keys. Installed copies can still identify as an older key, and a missing one breaks app links, password managers and Face ID / fingerprint sign-in in the app. The upload key isn't needed |

## 2. First builds

1. Create the app in App Store Connect (bundle id `uk.co.benjaminmercer.lanyard`; it's called **LanyardCRM** there)
   and in Play Console (package `uk.co.benjaminmercer.lanyard`).
2. GitHub > Actions > **Mobile app (iPhone)** > Run workflow. The build appears in TestFlight after Apple
   processes it (10-30 minutes). Install TestFlight on your iPhone and try it.
3. GitHub > Actions > **Mobile app (Android)** > Run workflow with status **draft**. The very first bundle
   has to be uploaded by hand in Play Console (download it from the run's artifacts); after that the workflow
   uploads on its own.
4. Play Console > Testing > Closed testing: add a Google Group of ~15 staff, send them the opt-in link. The
   14-day clock for a personal account starts when 12 of them have opted in.

Things to check on the first real phones (they couldn't be tested here):
- notifications arrive, and tapping one opens the right page;
- the site's header and bottom bar clear the iPhone notch and home bar;
- Lanyard links in emails open in the app once the `.well-known` settings are in;
- airplane mode shows the saved shifts.

## 3. Store listing

**Name:** LanyardCRM in App Store Connect ("Lanyard" was taken); the app still shows **Lanyard** on the home
screen (CFBundleDisplayName / appName). Google Play: Lanyard.
**App Store subtitle (≤30):** Shifts, training and team chat
**App Store promotional text (≤170):** The jack of all trades for your staff and customer management needs.
**Google Play short description (≤80):** The jack of all trades for your staff and customer management needs.
**Category:** Business
**Support URL:** https://lanyard.benjaminmercer.co.uk  **Privacy policy:** https://lanyard.benjaminmercer.co.uk/privacy

**Description:**

> Lanyard is the staff app for venues that run on Lanyard. Sign in with the account your employer gave you to:
>
> - see your rota and get a reminder before each shift
> - ask for time off, swap shifts or pick up open ones
> - get notified about rota changes, shift reminders and messages
> - chat with your team
> - complete your training and keep your documents in one place
>
> Accounts are created by your employer. If your workplace doesn't use Lanyard yet, the app won't be any use
> to you.

**Screenshots and graphics:** made from the demo company (no real staff), in `~/lanyard-builds/store/` on the
dev server: iPhone 6.9" (1320×2868), iPhone 6.3" (1206×2622) and Android (1080×1920) shots of Home, My Shifts,
the saved shifts, Chat and Training; Google Play's 1024×500 feature graphic with the motto; the 1024×1024 icon.

## 4. App Review notes (Apple) / app access (Google)

The app opens straight on the sign-in screen (it never shows the public homepage, where the demo starts), so
reviewers need an account to sign in with. Set up a dedicated staff account for them that can only see
harmless data, with a couple of published shifts in the next week or two and no two-factor sign-in, and put
its username and password in App Store Connect > App Review Information > Sign-in required (Google: App
access > *All or some functionality is restricted* > add the same credentials). Then give:

> Lanyard is for staff of companies that use it; accounts are created by the employer, so there's no sign-up.
> Sign in with the account provided: choose the company, enter the username and password, pick any location and
> tap Login. The first sign-in shows a few skippable set-up screens (notifications, Face ID). My Shifts shows the
> rota; turn on airplane mode and reopen the app to see the shifts saved for offline use. Account Management >
> Delete Your Account sends a deletion request, which an administrator at the employer confirms (the account
> holds employment records).

## 5. Privacy answers (App Store Connect / Play Data safety)

The app shows the whole Lanyard site, so these follow what the site collects. **Check each against the
current site before submitting.** Nothing is used for tracking or advertising, nothing is sold, everything
is linked to the person and used for running the app; data is encrypted in transit; people can ask for
deletion (Account Management).

| Data | Why |
|---|---|
| Name, email address, phone number | Account and contact |
| User ID | Account |
| Messages (chat), photos and files they upload | App functionality |
| Other user content: availability, time-off requests, training answers | App functionality |
| Work hours (shifts, clock-ins), date of birth | App functionality |
| Health: sickness absence recorded as time off | App functionality |
| Device ID / push token | Notifications |

Not collected by the app: location, contacts, financial info, browsing history, advertising data.

## 6. App touches (site 1.5.0): check on a real phone

The tick under the finger, the number on the app's icon and the shortcuts when the icon is held down were
built without a phone to hand. They need a new store build (the plugins are native code); with an older app
the site does nothing. After installing the new build, with the preview look on:

- Pull a page down, and swipe a time off request: one tick at the point where letting go will act. Remove a
  holiday on Holidays: one buzz as Undo appears.
- With notifications on, open the app with something unread, then go to the home screen: the icon shows the
  menu's total. On iPhone no permission prompt should come from this. On Android the number shows on
  Samsung and similar launchers; a Pixel shows nothing (its launcher only has notification dots).
- Hold the icon down: Shifts, Training and Chat, each with its icon. Tap one with the app closed, and again
  with it open. Use Menu > Change tabs and look again. Sign out: the shortcuts and the number are gone.
- Android: open the app from a link in an email, then use a shortcut. It should open the shortcut's page,
  not the email's.
- Android: use a shortcut, swipe the app away, then open it again from the recent apps list. It should open
  on Home, not on the shortcut's page again.
- Read the last unread message and go straight to the home screen: the number should drop at once.

No new store answers are needed: Android gains the ordinary vibrate permission, and nothing new is collected.
