// Prepares www/ for `cap sync` (run by `npm run sync`): builds www/offline.html from web/offline.html
// with its scripts inline - the site's own lanyardMobile.js, so the app's offline start page draws
// exactly the same saved-shifts screen as the site, and the address of the site the app is built for.
// Inline because on Android only the page itself is served from inside the app (at
// https://localhost/offline.html, without plugins - MainActivity hands it the saved shifts); a
// separate script file isn't guaranteed to be, and the network is exactly what isn't there.
import { readFileSync, writeFileSync } from 'node:fs';
import { dirname, resolve } from 'node:path';
import { fileURLToPath } from 'node:url';
import { serverUrl } from '../app-url.mjs';

const here = dirname(fileURLToPath(import.meta.url));
const root = resolve(here, '..');

// "</script" inside a script would end it early.
const inline = js => js.replace(/<\/script/gi, '<\\/script');

const mobileJs = readFileSync(resolve(root, '../Lanyard.Server/LanyardApp/wwwroot/js/lanyardMobile.js'), 'utf8');
const template = readFileSync(resolve(root, 'web/offline.html'), 'utf8');

for (const marker of ['/* app-config */', '/* lanyardMobile.js */']) {
    if (!template.includes(marker)) {
        throw new Error(`web/offline.html is missing ${marker}`);
    }
}

const page = template
    .replace('/* app-config */', () => `window.lanyardAppUrl = ${JSON.stringify(serverUrl)};`)
    .replace('/* lanyardMobile.js */', () => inline(mobileJs));

writeFileSync(resolve(root, 'www/offline.html'), page);
console.log(`www/offline.html ready for ${serverUrl}`);
