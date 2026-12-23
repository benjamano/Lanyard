// Regenerates the product screenshots on the public homepage (wwwroot/images/landing/*.webp) from
// the demo company, so they always show the current UI with made-up data.
//
//   1. Run the app with Demo__Enabled=true (see the verify skill), fresh from the nightly reset or
//      a new database, so the demo data is untouched.
//   2. node landing-screenshots.mjs --base-url http://localhost:5096
//
// That takes the classic look's four pictures: light mode, demo banner hidden. Needs ffmpeg with
// libwebp for the conversion.
//
// The new look's homepage has its own pictures, in light and in dark (images/landing/new/):
//   node landing-screenshots.mjs --base-url http://localhost:5096 --look new
//
// Run both when wording or a screen changes in both looks. The demo's rota is seeded from the date,
// so the people and times in the pictures change with the day they are taken.
//
// --only rota,chat retakes just those pictures, of the look being taken.
//
// Two pictures are of a screen the demo doesn't show as it comes. Each is left as it is, and the
// run ends with an error naming it, until the screen is there:
//
//   music (classic) is of a kiosk playing a song. The demo's kiosks are never connected, and the
//   page then says "This kiosk is offline". Connect one first: the kiosk app paired with this
//   server, or anything that connects to /websocket with a kiosk's credential and reports a song
//   playing.
//
//   phone-home (new) is the overview with the badge, which staff get only when no dashboard is
//   their home screen. The demo company sets Team home as everyone's. Signed in as the demo admin,
//   press "Clear everyone's home screen" on Team home in Dashboards, run with
//   --look new --only phone-home, then press "Set as everyone's home screen" to put it back.
import { chromium } from 'playwright';
import { execFileSync } from 'node:child_process';
import { mkdirSync, mkdtempSync, rmSync } from 'node:fs';
import { tmpdir } from 'node:os';
import { join, dirname } from 'node:path';
import { fileURLToPath } from 'node:url';

const arg = name => { const i = process.argv.indexOf(name); return i > 0 ? process.argv[i + 1] : undefined; };
const base = arg('--base-url') ?? 'http://localhost:5096';
const outDir = join(dirname(fileURLToPath(import.meta.url)), '../../../src/Lanyard.Server/LanyardApp/wwwroot/images/landing');
const work = mkdtempSync(join(tmpdir(), 'landing-shots-'));
const newLook = arg('--look') === 'new';
const only = arg('--only')?.split(',').map(name => name.trim());
const wanted = shot => !only || only.includes(shot.name);
// The pictures left as they were, because the page wasn't the screen they are of.
const skipped = [];

const shots = [
  { name: 'rota', role: 'admin', path: '/manage/rota', width: 1440, height: 900, scale: 1 },
  {
    name: 'chat', role: 'admin', path: '/chat', width: 1440, height: 900, scale: 1,
    prepare: async page => { await page.getByText('Riverside team', { exact: true }).first().click(); await page.waitForTimeout(1500); },
  },
  { name: 'music', role: 'admin', path: '/music', width: 1440, height: 900, scale: 1, shows: '.music-transport' },
  { name: 'my-shifts', role: 'staff', path: '/rota', width: 390, height: 844, scale: 2 },
];

// The new look's pictures: each one in light and in dark, so the homepage can show the one that
// matches the visitor's theme.
const newShots = [
  // The week's seven days only fit in the wider window, drawn at eight ninths so the picture is still
  // 1280 by 800. NewLanding marks the tab Wide, so that a phone's close-up of it matches the others.
  { name: 'rota', role: 'admin', path: '/manage/rota', width: 1440, height: 900, scale: 1280 / 1440 },
  {
    name: 'chat', role: 'admin', path: '/chat', width: 1280, height: 800, scale: 1,
    prepare: async page => { await page.getByText('Riverside team', { exact: true }).first().click(); await page.waitForTimeout(1500); },
  },
  { name: 'automation', role: 'admin', path: '/automation', width: 1280, height: 800, scale: 1 },
  { name: 'timesheets', role: 'admin', path: '/manage/rota/timesheets', width: 1280, height: 800, scale: 1 },
  { name: 'dashboards', role: 'admin', path: '/manage/dashboards', width: 1280, height: 800, scale: 1 },
  { name: 'phone-home', role: 'staff', path: '/', width: 390, height: 844, scale: 2, shows: '.home-badge' },
  { name: 'phone-shifts', role: 'staff', path: '/rota', width: 390, height: 844, scale: 2 },
  { name: 'phone-training', role: 'staff', path: '/training', width: 390, height: 844, scale: 2 },
];

// --only with no names would take every picture, and a name that matches nothing would take none
// and say nothing.
const unknown = only?.filter(name => !(newLook ? newShots : shots).some(shot => shot.name === name)) ?? [];
if (unknown.length || (process.argv.includes('--only') && !only)) {
  console.error(unknown.length
    ? `--only: the ${newLook ? 'new' : 'classic'} look has no picture called ${unknown.join(', ')}`
    : '--only needs the names of the pictures to take, with commas between them');
  rmSync(work, { recursive: true, force: true });
  process.exit(1);
}

// True, with a warning, when the page isn't the screen the picture is meant to be of.
const missing = async (page, shot, file) => {
  if (!shot.shows || await page.locator(shot.shows).first().isVisible()) return false;
  console.warn(`skipped ${file}: ${shot.shows} isn't on the page (see the note at the top of this file)`);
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
    localStorage.setItem('lanyard:demo-branding-prompt-dismissed', '1');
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
        localStorage.setItem('lanyard:demo-branding-prompt-dismissed', '1');
      }, theme);
      const page = await ctx.newPage();
      await page.goto(`${base}/api/auth/demo-login?role=${shot.role}`, { waitUntil: 'networkidle' });
      await page.goto(base + shot.path, { waitUntil: 'networkidle' });
      // The demo's own banner and prompts, and the switch back to the classic look, aren't the product.
      await page.addStyleTag({ content: '.ly-banner, :has(> .dbp-body), .preview-switch { display: none !important; }' });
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
  process.exitCode = 1;
}
