# Data Retention & Erasure Policy

> **Filled in from known operational details — still get a final legal/HR read before adopting.**
> Last updated: 20 October 2026 (staff documents and erasure status: awaiting sign-off). Data controller / contact: Benjamin Mercer,
> benmercer76@btinternet.com. Hosted on Railway (West Europe region); data does not leave the
> UK/EU.

## Retention periods

| Data | Retention period | Rationale |
|---|---|---|
| Staff accounts (`UserProfile`) | Duration of employment + `12 months` | Access management; short tail for rehire/disputes |
| Clock-in / shift / rota records | `6 years` | Employment/payroll record-keeping obligations |
| Dates of birth of staff under 18 (`YoungWorkerStatus`) | Until their 18th birthday, then deleted automatically | Only needed while the young worker limits apply |
| Location checklist ticks (who ticked which task, when, any note or reading) | `6 years` | Evidence that opening, closing and safety checks were done; same period as clock-in records |
| Client device records (IP/MAC) | While the device is in service + `6 months` | Operations & troubleshooting |
| Application/security logs | `90 days` | Security monitoring; data minimisation |
| Kiosk hardware self-test results | `90 days` | Diagnosing venue hardware; links to the Admin who ran it, unless it was a nightly one |
| Who signed in on a kiosk, when and how, and what was done there | `90 days` | Knowing who was using a shared screen; security |
| Chat messages | `2 years` from sending (pinned posts: until unpinned) | Workplace messaging; data minimisation |
| Chat reports | `2 years` after they were resolved | Evidence for disputes and repeat behaviour |
| Operations alerts | `90 days` after they were resolved (unresolved alerts are kept until they resolve) | Showing managers what went wrong recently; some alerts name a staff member |

## Current implementation status

Most records are soft-deleted (`DeleteDate` / `IsActive` flags), and there is no general
sweeper enforcing the retention periods above; the exceptions with their own purge job (chat,
kiosk self-tests, kiosk sign-ins and activity) are described below.

An erasure ("right to be forgotten") request **can** be satisfied in-app: an Admin erases a
person from their user page, which runs `GdprService.EraseUserDataAsync`. It writes a
`UserErasureRecord` audit row, scrubs the person's name from content they authored, deletes their
own records, and deletes the account. Rota and timesheet records are kept and detached (see
below).

### Staff documents

Staff documents are stored as restricted files: they never appear in the File Manager or reach a
kiosk, and only Admins and the person's Managers can open them. Erasure deletes every one of the
person's documents, including replaced (inactive) copies: the stored file is removed from the
storage bucket, then its file and document rows. If a stored file can't be deleted, erasure stops
with an error and can be retried; nothing is left half-erased. Documents the person uploaded for
other people are kept, with the uploader shown as the deleted-user placeholder.

### Rota and timesheet records

Shifts (`Shift`) and clocked time (`TimeEntry`) are kept, not deleted, when a staff account is
deleted or erased, because of the 6-year payroll retention above. Both delete paths
(`SecurityService.DeleteUserAsync` and the GDPR erasure in `GdprService`) run
`ScheduleRetention.DetachUserAsync` first, which:

- re-points the person's shifts and time entries to the seeded placeholder account, so the
  records no longer identify them;
- cancels any shifts they had in the future, and closes any time entry they were still clocked
  in on (flagged for review);
- deletes any contract hours set for them personally;
- scrubs their user id from "created / updated / published / approved by" attribution fields;
- on a **GDPR erasure** only, also clears the free-text notes on their time entries (the hours
  themselves stay, anonymised, for payroll).

Location checklist ticks (`ChecklistCompletion`) are treated the same way: the same
`DetachUserAsync` step re-points each tick to the placeholder account and drops the person from
"undone by" and from checklist/task "created / updated by"; a **GDPR erasure** also clears the
notes typed when ticking (number readings such as a fridge temperature are kept, as they say
nothing about the person). It covers every company's ticks, not only the erasing Admin's.

Clock-in terminals store only a SHA-256 hash of each device's token; clock-in PINs are stored as
salted hashes and deleted with the account. There is still no automated purge once the 6 years
have passed - that remains part of the retention sweeper below.

### Notification emails

Rota, shift-reminder and time-off emails are queued in memory and sent by a background worker;
nothing about them is stored, and a queued email is lost if the app restarts before it goes. The
only record kept is `Shift.ReminderSentForStartUtc`, which stops a reminder being sent twice.
Emails carry names, dates, shift times and any reason a manager gave - nothing more sensitive.

### Open shifts, call-offs and swaps

`ShiftClaims` records who asked to pick up, call off or swap a shift, the manager's decision and
any reason given. It is rota history like the shifts themselves, so it is **kept and anonymised**
with them when an account is deleted (`ScheduleRetention`): the person's claims are re-pointed to
the placeholder account and any still waiting are withdrawn; their name is cleared from decisions
they made. Reasons are free text; managers and staff should avoid putting medical detail in them.
`LocationSchedulingSettings` holds one switch per location and no personal data.

### Chat

Six tables hold chat: `ChatConversations`, `ChatMembers`, `ChatMessages`, `ChatBlocks`,
`ChatReports` and `ChatSuspensions`. Messages are stored as sanitised HTML plus a plain-text copy.

- **Direct messages are private to their two members.** No screen or service method shows one to
  anybody else, Admins included. The only exception is a message a member reports: a snapshot of
  that one message (`ChatReport.MessageHtmlSnapshot`) goes to the managers of the reporter's
  location, and it outlives the message if the message is later deleted.
- **Deleting a message** empties it (the row stays so replies and reports still point at
  something).
- **On account deletion** the person's memberships, blocks and suspensions go with the account.
  What they wrote in groups is kept, attributed to the placeholder account, so the conversation
  still makes sense to others; reports they made or that are about them keep their snapshot,
  with the person re-pointed to the placeholder. A **GDPR erasure** also empties every direct
  message they sent.
- **Kept for 2 years, enforced daily** by `ChatRetentionHostedService`
  (`ChatRetention.PurgeExpiredAsync`), which hard-deletes:
  - messages sent more than 2 years ago, except a pinned post, which stays until it's unpinned.
    Replies to a deleted message stay but lose the quote. A message that a kept report points at
    is emptied rather than deleted (the report has its own snapshot) and goes with the report;
  - reports 2 years after they were resolved. An open report stays until a manager deals with it;
  - suspensions 2 years after they ended (ran out or were lifted);
  - direct conversations and groups with no messages left and none for 2 years, with their
    member rows. Channels stay.
- **Channels** (one per location, one per company) are open to everyone who works there, who can
  read back through their history; membership follows `UserLocationMemberships`. On account
  deletion a person's channel messages are kept like group messages, attributed to the
  placeholder, and their name is cleared from any post they pinned or removed. Managers removing
  a message empties it just as the author deleting it would; the
  managers' recent-removals list shows who wrote it and where, never what it said. Open-shift and
  swap cards hold a link to the shift or request and a one-line summary.
- The daily unread-messages email names conversations and counts only, never message text. Chat
  pushes include the message text unless the person has turned that off
  (`UserProfile.ShowMessagePreviews`).

### Push notifications and notification settings

Push notifications carry the same content as the matching email, encrypted end to end: the browser
vendor's push service (Google, Apple, Mozilla) relays them but cannot read them. Three tables hold
per-person data, all **deleted with the account** (cascading foreign keys; removed explicitly by
GDPR erasure):

- `PushSubscriptions` - one row per device where the person switched notifications on: the push
  service address, the two encryption keys the browser gave us, a device label ("Chrome on
  Android") and when it was last used. A row goes when the person signs out on that device, turns
  notifications off, removes it from their device list, when the push service says it no longer
  exists, after five failed sends in a row, or **after 90 days without Lanyard being opened on that
  device** (daily sweep, `PushDeviceCleanupHostedService`).
- `AppInstallations` - one row per device where Lanyard is used as an installed app, with a device
  label and first/last seen dates, so a manager can see who will get alerts. Also removed after 90
  days unseen.
- `NotificationPreferences` - the person's push/email choice per topic, only where it differs from
  the default.

Snoozes for the "Add to your Home Screen" prompt and a random device id are kept in the browser's
own storage, not on the server.

### Time off

Time-off requests (`TimeOffRequest`) and personal allowance overrides (`TimeOffAllowance` rows
with a `UserId`) are the person's own records rather than payroll history - hours actually worked
are in `TimeEntry` - so they are **deleted with the account** (a cascading foreign key on a plain
delete; removed explicitly by GDPR erasure). Where the person decided or recorded someone else's
time off, erasure keeps the decision but clears their name from it. Requests can carry a free-text
reason for a rejection and notes from the requester; managers should avoid putting medical detail
in either. Leave types and company or position allowances contain no personal data.

### Availability

When someone says they can't, or would rather, work (`StaffAvailability`: a weekday, a time range
and an optional note) is their own record, set by them or a manager. It is **deleted with the
account** (cascading foreign key; removed explicitly by GDPR erasure, at every company), and a
manager who set someone else's has their name cleared from it on erasure. A removed window is kept
inactive rather than deleted, so it's still covered by the above. The note is free text; it should
say when, not why (no medical or family detail).

### Young workers

For staff under 18, a Manager or Admin records their date of birth (`YoungWorkerStatus`); the 18th
birthday and school leaving date are worked out from it. It can't be saved for anyone 18 or over.
Staff can't see or change it, and nobody can change their own. `YoungWorkerCleanupHostedService`
deletes it on their 18th birthday (checked twice a day). It is also **deleted with the account** (cascading foreign key;
removed explicitly by GDPR erasure, at every company), and a manager who set someone else's has
their name cleared from it on erasure.

### Kiosk diagnostics

An Admin can fetch the last 500 lines a kiosk has logged (Manage > Clients > Diagnostics). Those
lines can mention staff or customers, so the log tail is **held in server memory only, for 10
minutes**, then dropped (and on any server restart). It is never written to the database, file
storage or telemetry, only Admins can view it, and each request is recorded in the server log with
the Admin's name. The shared secret and tokens in URLs are redacted on the kiosk before it is sent.

An Admin can also capture a screenshot of each of a kiosk's projection screens (Manage > Clients >
Screens). A screen can show customers' names, scores or staff details, so screenshots follow the
same rules: **held in server memory only, for 10 minutes**, only the latest capture per kiosk, never
written to the database, file storage or telemetry, only visible to Admins of the kiosk's own
company, and each request is recorded in the server log with the Admin's name. Kiosks only capture
when asked; nothing is captured in the background.

An Admin can also run a hardware self-test on a kiosk (Manage > Clients > Self-test), or have it run
by itself every night, which is off unless an Admin turns it on for that kiosk. The kiosk checks
whichever were picked of its speakers, DMX interface, laser tag network card, WebView2 runtime and
screens, and reports a pass/fail checklist. The server checks its cameras by opening each one
through the kiosk's own video page, noting only that a first frame arrived and its size: no picture
reaches the server, and none is saved or logged. The results describe hardware only (device names, versions and error
messages), so unlike log tails and screenshots they **are stored**, with a link to the Admin who
ran the test (a nightly one has none), and **purged after 90 days** (`Kiosks:SelfTest:RetentionDays`). They are deleted with
the kiosk, only visible to Admins of the kiosk's own company, and GDPR erasure clears the link to
the Admin while keeping the result.

### Operations alerts

The Operations alerts page (`/manage/alerts`) keeps one `OperationsAlert` row per problem, raised by
the system: a kiosk offline, needing attention or failing its nightly self-test, an automation rule failing, a missed clock-in,
overdue training, or a staff document due for renewal or expired. The last three are about a named
staff member.

- Alerts never copy a staff member's name into their own text. An alert about a person points at
  them (`SubjectUserId`) and the name is read through that link when the page shows it or a
  notification is sent.
- `OperationsAlertRetentionHostedService` deletes resolved alerts 90 days after they were resolved
  (`OperationsAlerts:RetentionDays`, never less than the 90-day History tab). Alerts that are still
  open or acknowledged are kept until they resolve.
- A **GDPR erasure** deletes every alert about the person, and clears their name from the
  "acknowledged by" and "resolved by" fields of alerts they handled. Those alerts stay as history.

### Party bookings

A party or private hire booking (`PartyBooking`) holds personal data about customers, not staff: the
birthday child's name and age, and the name, phone number and optional email address of the parent or
person who booked, plus free-text allergy and dietary notes. None of these people have a Lanyard
account, so staff GDPR erasure doesn't touch them. Cancelling a booking keeps the row (it can be
reinstated).

`AllergyRetentionHostedService` runs every 12 hours and deletes these **30 days after the party or
hire ends**, cancelled or not (`PartyPageRules.AllergyRetentionDays`):

- The allergy and dietary notes, and the copy of a parent's answer kept with their party page link.
- The request typed when booking (`PartyBookingRequest`). It's deleted sooner if the booking is
  cancelled, or if requests are switched off in the booking import.

There is **still no retention period or automatic deletion for the rest**, including names, phone
numbers and email addresses. A period for it still needs deciding, and a customer erasure request
currently means deleting or blanking their bookings by hand. If a party's host leaves and their
account is deleted, the party just loses its host.

### Typed announcements (audio clips)

A typed announcement (`AudioClip` with `Kind = Speech`) keeps its words (`SpeechText`) and the
spoken audio rendered from them, stored as a hidden file. The speech is made on the Lanyard server
by Piper voices (`Services/Speech`); the text is never sent to another company. The words and
audio last as long as the clip: changing the words deletes the old audio file straight away, and
deleting the clip deletes its audio file and blanks its words (the soft-deleted row keeps only
its name, for the play history). Previews are held in server memory for 10 minutes, only for the person who asked, and
sent with `Cache-Control: no-store`. The editor asks people not to type a child's name; a name
typed anyway is personal data in the clip until it's edited or deleted. A GDPR erasure clears
`CreatedByUserId` on clips, as for uploaded ones. Voice presets hold only a name and voice
settings; erasure clears their `CreatedByUserId` too.

Live announcements (words with parts such as `{party.child-name}`) are filled in each time they
play. The filled-in words and audio exist only in server memory (`LiveSpeechStore`, at most 10
minutes, size-capped) until the kiosk fetches them with `Cache-Control: no-store`; the kiosk plays
them from a temporary file it deletes when the play ends (and empties at start-up), never its clip
cache. Play logs store only the clip id. A child's name is only spoken when an Admin has turned on
`Company.SpeakPartyNamesAloud`, a separate switch from screens.

Where an Admin has switched on sign-in for a kiosk, each sign-in is stored (`KioskSignIns`): the
person, the kiosk and screen, whether they used a PIN or a QR code, when it started and ended, and
why it ended. Rows are **purged after 90 days** (`Kiosks:SignIn:RetentionDays`), deleted with the
kiosk, and deleted when the person is erased. Wrong PINs are only counted in server memory and
noted in the server log; PINs themselves are never logged.

What is done on such a kiosk is stored too (`KioskActivities`): a short line such as "Paused the
music" or "Ticked Check the fridge", the kiosk and screen, the time, and the sign-in it was done
under (none when nobody was signed in). Text people type is never stored there. Rows are purged
after the same 90 days, and deleted with the sign-in, the kiosk or, when erased, the person.
A checklist tick made while signed in also carries the person, and follows the rules for
checklist ticks above.

Announcements typed on the Announce page (`/announce`) aren't saved as clips. Their words are kept
on the play (`AudioClipPlay.AnnouncementText`, with `TriggeredByUserId`) for **30 days**, so
managers can see who announced what, then blanked by `LiveAnnouncementRetentionHostedService`
(every 12 hours). The audio is held only in server memory until the kiosk fetches it and is
deleted by the kiosk after playing. A GDPR erasure clears `TriggeredByUserId` on plays, as before.

## Required follow-up work (tracked separately)

1. **Retention sweeper** — a scheduled job that hard-deletes or anonymises records past their
   retention period (chat, kiosk self-tests, kiosk sign-ins and what was done on kiosks already have one).
2. **Subject Access Request (SAR) export** — there is no in-app export yet. Until there is, a SAR
   is answered manually (below).

## Handling a SAR today (manual process)

An administrator with database access gathers the person's records (account, attendance,
staff documents and their files, training, time off, chat, feedback, notification settings and
kiosk sign-ins with what was done under them)
and sends them within one month of the request. Erasure no longer needs this: use the in-app
erasure above.
