// Builds the source images @capacitor/assets turns into every icon and splash size (npm run assets),
// from the site's λ icons so the app matches the installed web app.
//   assets/icon-only.png      1024px full-bleed λ (iPhone icon; Android's pre-8 icon)
// The λ is drawn from the 512px images, so it's scaled up; wwwroot/favicon.svg is the vector original.
//   assets/splash.png         2732px λ on white, assets/splash-dark.png on dark grey
// and, straight into the Android project, the adaptive icon's λ layer and background colour
// (mipmap-*/ic_launcher_foreground.png, values/ic_launcher_background.xml) and the status-bar icon
// for notifications (a white λ on transparency, which Android tints): drawable-*/ic_stat_lanyard.png
import sharp from 'sharp';
import { mkdirSync, writeFileSync } from 'node:fs';
import { dirname, resolve } from 'node:path';
import { fileURLToPath } from 'node:url';

const here = dirname(fileURLToPath(import.meta.url));
const site = resolve(here, '../../Lanyard.Server/LanyardApp/wwwroot');
const out = resolve(here, '../assets');

// The maskable icon's λ is sized for Android's smallest crop; cropping to its middle 400px makes it
// fill about half the icon, as on iPhone icons, while staying inside Android's round safe zone.
await sharp(resolve(site, 'icon-maskable-512.png'))
    .extract({ left: 56, top: 56, width: 400, height: 400 })
    .resize(1024, 1024, { kernel: 'lanczos3' })
    .flatten({ background: '#3b45b5' })
    .png()
    .toFile(resolve(out, 'icon-only.png'));

// Android 8+ shows the adaptive icon: a foreground layer on a background colour, each 108dp square,
// of which the launcher shows roughly the middle 72dp (a circle, squircle or square). @capacitor/assets
// only makes these layers from separate foreground/background images, and then at 48dp, stretched;
// so they're written here instead, at full size for each density, and the background is the
// ic_launcher_background colour. Left alone, Capacitor's placeholder (a blue X on white) is what
// Android shows. The λ fills about half of the visible part, as on iPhone, well inside the round mask.
const lambda = await sharp(resolve(site, 'icon-monochrome-512.png')).trim().png().toBuffer();
const res = resolve(here, '../android/app/src/main/res');
for (const [density, scale] of Object.entries({ ldpi: 0.75, mdpi: 1, hdpi: 1.5, xhdpi: 2, xxhdpi: 3, xxxhdpi: 4 })) {
    const size = Math.round(108 * scale);
    const glyph = await sharp(lambda).resize({ height: Math.round(size * 0.32), kernel: 'lanczos3' }).png().toBuffer();
    mkdirSync(resolve(res, `mipmap-${density}`), { recursive: true });
    await sharp({ create: { width: size, height: size, channels: 4, background: { r: 0, g: 0, b: 0, alpha: 0 } } })
        .composite([{ input: glyph, gravity: 'centre' }])
        .png()
        .toFile(resolve(res, `mipmap-${density}`, 'ic_launcher_foreground.png'));
}
writeFileSync(resolve(res, 'values/ic_launcher_background.xml'),
    '<?xml version="1.0" encoding="utf-8"?>\n<resources>\n    <color name="ic_launcher_background">#3b45b5</color>\n</resources>\n');

const badge = await sharp(resolve(site, 'icon-512.png')).resize(480, 480, { kernel: 'lanczos3' }).png().toBuffer();

for (const [name, background] of [['splash.png', '#ffffff'], ['splash-dark.png', '#292929']]) {
    await sharp({ create: { width: 2732, height: 2732, channels: 4, background } })
        .composite([{ input: badge, gravity: 'centre' }])
        .png()
        .toFile(resolve(out, name));
}

// 24dp at each density, the λ filling the middle 20dp as Android's guidelines ask.
const glyph = await sharp(resolve(site, 'icon-monochrome-512.png')).trim().png().toBuffer();
const densities = { mdpi: 24, hdpi: 36, xhdpi: 48, xxhdpi: 72, xxxhdpi: 96 };

for (const [density, size] of Object.entries(densities)) {
    const inner = Math.round(size * 20 / 24);
    const resized = await sharp(glyph).resize(inner, inner, { fit: 'contain', background: { r: 0, g: 0, b: 0, alpha: 0 }, kernel: 'lanczos3' }).png().toBuffer();
    const dir = resolve(here, `../android/app/src/main/res/drawable-${density}`);
    mkdirSync(dir, { recursive: true });
    await sharp({ create: { width: size, height: size, channels: 4, background: { r: 0, g: 0, b: 0, alpha: 0 } } })
        .composite([{ input: resized, gravity: 'centre' }])
        .png()
        .toFile(resolve(dir, 'ic_stat_lanyard.png'));
}

console.log('assets/ ready');
