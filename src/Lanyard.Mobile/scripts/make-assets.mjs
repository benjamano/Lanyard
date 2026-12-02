// Builds the source images @capacitor/assets turns into every icon and splash size (npm run assets),
// from the site's λ icons so the app matches the installed web app.
//   assets/icon-only.png      1024px full-bleed λ (iPhone icon; Android's pre-8 icon)
//   assets/icon-foreground.png + icon-background.png   Android's adaptive icon layers
// The λ only exists as a 512px image, so it's scaled up; a vector original would be sharper.
//   assets/splash.png         2732px λ on white, assets/splash-dark.png on dark grey
// and, straight into the Android project, the status-bar icon for notifications (a white λ on
// transparency, which Android tints): android/app/src/main/res/drawable-*/ic_stat_lanyard.png
import sharp from 'sharp';
import { mkdirSync } from 'node:fs';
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
    .flatten({ background: '#171717' })
    .png()
    .toFile(resolve(out, 'icon-only.png'));

// Android's adaptive icon is two layers. Without these two files @capacitor/assets leaves Capacitor's
// own placeholder (a blue X on white) in place, and that's what Android 8+ shows. It insets each layer
// to the part the launcher shows, so the λ is sized to fill about half the image, as on iPhone, which
// keeps it well inside the round mask.
const lambda = await sharp(resolve(site, 'icon-monochrome-512.png')).trim().png().toBuffer();
const foregroundGlyph = await sharp(lambda).resize({ height: 480, kernel: 'lanczos3' }).png().toBuffer();
await sharp({ create: { width: 1024, height: 1024, channels: 4, background: { r: 0, g: 0, b: 0, alpha: 0 } } })
    .composite([{ input: foregroundGlyph, gravity: 'centre' }])
    .png()
    .toFile(resolve(out, 'icon-foreground.png'));
await sharp({ create: { width: 1024, height: 1024, channels: 3, background: '#171717' } })
    .png()
    .toFile(resolve(out, 'icon-background.png'));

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
