// Regenerates the product screenshots on the public homepage (wwwroot/images/landing/*.webp) from
// the demo company, so they always show the current UI with made-up data.
//
//   1. Run the app with Demo__Enabled=true (see the verify skill), fresh from the nightly reset or
//      a new database, so the demo data is untouched.
//   2. node landing-screenshots.mjs --base-url http://localhost:5096
//
// That takes the classic look's pictures, of which there are four: light mode, demo banner hidden.
// Needs ffmpeg with libwebp for the conversion.
//
// The new look's homepage has its own pictures, in light and in dark (images/landing/new/):
//   node landing-screenshots.mjs --base-url http://localhost:5096 --look new
//
// Run both when wording or a screen changes in both looks. The demo's rota is seeded from the date,
// so the people and times in the pictures change with the day they are taken.
//
// Around Halloween, Christmas and New Year, first turn off "Show seasonal themes" on the demo admin's and staff
// member's account pages, or the pictures keep the decorations all year.
//
// --only rota,chat retakes just those pictures, of the look being taken. The three options are
// --base-url, --look and --only, each as "--only rota" or "--only=rota". Anything else on the
// command line stops the run before a picture is taken.
//
// Two pictures are of a screen the demo doesn't show as it comes. Until the screen is there, each
// is left as it is and the run names it at the end. A run that asked for one by name with --only
// ends with an error:
//
//   music (classic) is of a kiosk playing a song. The demo's kiosks are never connected, and the
//   page then says "This kiosk is offline". Connect one first: the kiosk app paired with this
//   server, or anything that connects to /websocket with a kiosk's credential and reports a song
//   playing. Then run with --only music.
//
//   phone-home (new) is the staff Home, which shows only when no dashboard is their home screen.
//   The demo starts that way. If someone has set one since, sign in as the demo admin and press
//   "Clear everyone's home screen" on it in Dashboards. Take it while the demo's Staff account is
//   on shift (10:00 to 18:00 on most days), so the picture shows a day with something in it.
import { chromium } from 'playwright';
import { execFileSync } from 'node:child_process';
import { mkdirSync, mkdtempSync, rmSync } from 'node:fs';
import { tmpdir } from 'node:os';
import { join, dirname } from 'node:path';
import { fileURLToPath } from 'node:url';

// The command line: each option once, with its value. Every word that isn't one of them is a
// mistake, because a misspelt option, a missing value or a space after a comma would otherwise
// take other pictures than the ones meant, or take them from another server.
const options = { '--base-url': undefined, '--look': undefined, '--only': undefined };
const mistakes = [];
for (let words = process.argv.slice(2), i = 0; i < words.length; i++) {
  const [name, joined] = words[i].split(/=(.*)/s);
  if (!Object.hasOwn(options, name)) { mistakes.push(`${words[i]} isn't an option of this script`); continue; }
  const value = joined ?? (words[i + 1]?.startsWith('--') ? undefined : words[++i]);
  if (!value) mistakes.push(`${name} needs a value`);
  else if (options[name] !== undefined) mistakes.push(`${name} is given twice`);
  else options[name] = value;
}
const base = (options['--base-url'] ?? 'http://localhost:5096').replace(/\/+$/, '');
const look = options['--look'] ?? 'classic';
const newLook = look === 'new';
const only = options['--only']?.split(',').map(name => name.trim());
const wanted = shot => !only || only.includes(shot.name);
const outDir = join(dirname(fileURLToPath(import.meta.url)), '../../../src/Lanyard.Server/LanyardApp/wwwroot/images/landing');
// The pictures left as they were, because the page wasn't the screen they are of.
const skipped = [];

const shots = [
  { name: 'rota', role: 'admin', path: '/manage/rota', width: 1440, height: 900, scale: 1 },
  {
    name: 'chat', role: 'admin', path: '/chat', width: 1440, height: 900, scale: 1,
    prepare: async page => { await page.getByText('Riverside team', { exact: true }).first().click(); await page.waitForTimeout(1500); },
  },
  {
    name: 'music', role: 'admin', path: '/music', width: 1440, height: 900, scale: 1,
    // The controls are there for any connected kiosk, playing or not, so the test is a song's name
    // above a Pause button.
    needs: 'a kiosk playing a song',
    shows: '.music-now-playing:has(.music-now-playing-title:not(.is-muted)) .music-play-button[aria-label="Pause"]',
  },
  { name: 'my-shifts', role: 'staff', path: '/rota', width: 390, height: 844, scale: 2 },
];

// The new look's pictures: each one in light and in dark, so the homepage can show the one that
// matches the visitor's theme.
const newShots = [
  // The week's seven days only fit in the wider window, so this picture is 1440 by 900. NewLanding
  // marks the tab Wide, which gives the picture that size and a phone's close-up of it the same
  // scale as the others.
  { name: 'rota', role: 'admin', path: '/manage/rota', width: 1440, height: 900, scale: 1 },
  {
    name: 'chat', role: 'admin', path: '/chat', width: 1280, height: 800, scale: 1,
    prepare: async page => { await page.getByText('Riverside team', { exact: true }).first().click(); await page.waitForTimeout(1500); },
  },
  { name: 'automation', role: 'admin', path: '/automation', width: 1280, height: 800, scale: 1 },
  { name: 'timesheets', role: 'admin', path: '/manage/rota/timesheets', width: 1280, height: 800, scale: 1 },
  { name: 'dashboards', role: 'admin', path: '/manage/dashboards', width: 1280, height: 800, scale: 1 },
  { name: 'phone-home', role: 'staff', path: '/', width: 390, height: 844, scale: 2, needs: 'the staff Home', shows: '.home-badge' },
  { name: 'phone-shifts', role: 'staff', path: '/rota', width: 390, height: 844, scale: 2 },
  { name: 'phone-training', role: 'staff', path: '/training', width: 390, height: 844, scale: 2 },
];

// The values are checked too, and the run stops before anything is taken: a misspelt look would
// take the classic one, and a name that matches no picture would take none and say nothing.
if (!/^https?:\/\/\S+$/.test(base)) mistakes.push('--base-url is the address the app is running at, such as http://localhost:5096');
if (!['new', 'classic'].includes(look)) mistakes.push('--look is new or classic');
const unknown = only?.filter(name => !(newLook ? newShots : shots).some(shot => shot.name === name)) ?? [];
if (unknown.includes('')) mistakes.push('--only takes the names of the pictures with commas between them and no spaces');
else if (unknown.length) mistakes.push(`--only: the ${newLook ? 'new' : 'classic'} look has no picture called ${unknown.join(', ')}`);
if (mistakes.length) {
  console.error(mistakes.join('\n'));
  process.exit(1);
}

const work = mkdtempSync(join(tmpdir(), 'landing-shots-'));

// True, with a warning, when the page isn't the screen the picture is meant to be of.
const missing = async (page, shot, file) => {
  if (!shot.shows || await page.locator(shot.shows).first().isVisible()) return false;
  console.warn(`skipped ${file}: the page isn't showing ${shot.needs ?? shot.shows} (see the note at the top of this file)`);
  skipped.push(file);
  return true;
};

const browser = await chromium.launch();

for (const shot of newLook ? [] : shots.filter(wanted)) {
  const ctx = await browser.newContext({ viewport: { width: shot.width, height: shot.height }, deviceScaleFactor: shot.scale });
  // The new look is the default, so the classic one has to be asked for.
  await ctx.addCookies([{ name: 'lanyard.look', value: 'classic', url: base }]);
  await ctx.addInitScript(() => {
    localStorage.setItem('fluentui-blazor:theme-settings', JSON.stringify({ mode: 'light' }));
  });
  const page = await ctx.newPage();
  await page.goto(`${base}/api/auth/demo-login?role=${shot.role}`, { waitUntil: 'networkidle' });
  await page.goto(base + shot.path, { waitUntil: 'networkidle' });
  // The demo's own banner, and the switch between the two looks, aren't the product.
  await page.addStyleTag({ content: '.demo-banner, .ly-banner, .preview-switch { display: none !important; }' });
  await page.waitForTimeout(2000);
  await shot.prepare?.(page);
  // Let any "loaded" toast go before the picture is taken.
  await page.waitForTimeout(5500);

  if (await missing(page, shot, `${shot.name}.webp`)) {
    await ctx.close();
    continue;
  }

  const png = join(work, `${shot.name}.png`);
  await page.screenshot({ path: png });
  execFileSync('ffmpeg', ['-v', 'error', '-y', '-i', png, '-c:v', 'libwebp', '-quality', '82', join(outDir, `${shot.name}.webp`)]);
  console.log(`${shot.name}.webp`);
  await ctx.close();
}

if (newLook) {
  mkdirSync(join(outDir, 'new'), { recursive: true });

  for (const theme of ['light', 'dark']) {
    for (const shot of newShots.filter(wanted)) {
      const phone = shot.width < 600;
      const ctx = await browser.newContext({
        viewport: { width: shot.width, height: shot.height }, deviceScaleFactor: shot.scale,
        colorScheme: theme, isMobile: phone, hasTouch: phone,
      });
      await ctx.addCookies([{ name: 'lanyard.look', value: 'new', url: base }]);
      await ctx.addInitScript(mode => {
        localStorage.setItem('lanyard.themeMode', mode);
      }, theme);
      const page = await ctx.newPage();
      await page.goto(`${base}/api/auth/demo-login?role=${shot.role}`, { waitUntil: 'networkidle' });
      await page.goto(base + shot.path, { waitUntil: 'networkidle' });
      // The demo's own banner, and the switch back to the classic look, aren't the product.
      await page.addStyleTag({ content: '.ly-banner, .preview-switch { display: none !important; }' });
      await page.waitForTimeout(2000);
      await shot.prepare?.(page);
      await page.waitForTimeout(5500);

      if (await missing(page, shot, `new/${shot.name}-${theme}.webp`)) {
        await ctx.close();
        continue;
      }

      const png = join(work, `${shot.name}-${theme}.png`);
      await page.screenshot({ path: png });
      execFileSync('ffmpeg', ['-v', 'error', '-y', '-i', png, '-c:v', 'libwebp', '-quality', '80', join(outDir, 'new', `${shot.name}-${theme}.webp`)]);
      console.log(`new/${shot.name}-${theme}.webp`);
      await ctx.close();
    }
  }
}

await browser.close();
rmSync(work, { recursive: true, force: true });

if (skipped.length) {
  console.error(`Not retaken: ${skipped.join(', ')}`);
  // Every run on the demo as it comes leaves one picture, so only one that was asked for is an error.
  if (only) process.exitCode = 1;
}
