// Builds the source images @capacitor/assets turns into every icon and splash size (npm run assets),
// from the site's λ icons so the app matches the installed web app.
//   assets/icon-only.png      1024px full-bleed λ (iPhone icon; Android's adaptive icon)
// The λ only exists as a 512px image, so it's scaled up; a vector original would be sharper.
//   assets/splash.png         2732px λ on white, assets/splash-dark.png on dark grey
import sharp from 'sharp';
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

const badge = await sharp(resolve(site, 'icon-512.png')).resize(480, 480, { kernel: 'lanczos3' }).png().toBuffer();

for (const [name, background] of [['splash.png', '#ffffff'], ['splash-dark.png', '#292929']]) {
    await sharp({ create: { width: 2732, height: 2732, channels: 4, background } })
        .composite([{ input: badge, gravity: 'centre' }])
        .png()
        .toFile(resolve(out, name));
}

console.log('assets/ ready');
