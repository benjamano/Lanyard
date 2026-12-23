// Draws the Android icons for the app's long-press shortcuts (`npm run shortcut-icons`).
//
// The shortcuts are the pages on the phone's bottom bar, so each wears the same icon as its menu
// item. iPhone has its own symbols for that; Android needs the drawing in the app. This reads the
// site's icons (Components/UI/LyIcons.cs, Lucide's) for every name the site can ask for
// (AppTouches.IosIcons) and writes android/app/src/main/res/drawable/shortcut_<name>.xml. The files
// are checked in; run this again after adding an icon to that list.
import { readFileSync, writeFileSync, readdirSync, unlinkSync } from 'node:fs';
import { dirname, resolve } from 'node:path';
import { fileURLToPath } from 'node:url';

const root = resolve(dirname(fileURLToPath(import.meta.url)), '..');
const site = resolve(root, '../Lanyard.Server/LanyardApp/Components');
const out = resolve(root, 'android/app/src/main/res/drawable');
const prefix = 'shortcut_';

const entries = source => new Map([...source.matchAll(/\["([a-z0-9-]+)"\]\s*=\s*"([^"]*)"/g)].map(m => [m[1], m[2]]));

const names = [...entries(readFileSync(resolve(site, 'Layout/Staff/Shell/AppTouches.cs'), 'utf8')).keys()];
const icons = entries(readFileSync(resolve(site, 'UI/LyIcons.cs'), 'utf8'));

if (names.length === 0) {
    throw new Error('No icon names found in AppTouches.cs');
}

// ---- SVG shapes to path data. Android reads path data much as SVG does, but not every version
// copes with the packed form Lucide ships ("a2 2 0 012 2"), so every number is written out apart.

const argCounts = { m: 2, l: 2, h: 1, v: 1, c: 6, s: 4, q: 4, t: 2, a: 7, z: 0 };
const number = /^[\s,]*([+-]?(?:\d+\.?\d*|\.\d+)(?:[eE][+-]?\d+)?)/;
const flag = /^[\s,]*([01])/;

function spaced(d) {
    const parts = [];
    let rest = d.trim();
    let command = null;

    while (rest.length > 0) {
        const letter = /^[\s,]*([a-zA-Z])/.exec(rest);
        if (letter) {
            command = letter[1];
            rest = rest.slice(letter[0].length);
            if (!(command.toLowerCase() in argCounts)) {
                throw new Error(`Unknown path command "${command}" in "${d}"`);
            }
            parts.push(command);
            if (command.toLowerCase() === 'z') {
                continue;
            }
        } else if (command === null || command.toLowerCase() === 'z') {
            throw new Error(`Numbers without a command in "${d}"`);
        } else {
            // More numbers after a full set: the same command again (a move carries on as a line).
            command = command === 'M' ? 'L' : command === 'm' ? 'l' : command;
            parts.push(command);
        }

        const count = argCounts[command.toLowerCase()];
        for (let i = 0; i < count; i++) {
            const isFlag = command.toLowerCase() === 'a' && (i === 3 || i === 4);
            const found = (isFlag ? flag : number).exec(rest);
            if (!found) {
                throw new Error(`Expected ${isFlag ? 'a flag' : 'a number'} at "${rest.slice(0, 20)}" in "${d}"`);
            }
            parts.push(String(Number(found[1])));
            rest = rest.slice(found[0].length);
        }
        rest = rest.replace(/^[\s,]+/, '');
    }

    return parts.join(' ');
}

const attributes = tag => Object.fromEntries([...tag.matchAll(/([a-z0-9-]+)='([^']*)'/g)].map(m => [m[1], m[2]]));
const num = (value, fallback = 0) => (value === undefined ? fallback : Number(value));

function rect(a) {
    const [x, y, w, h] = [num(a.x), num(a.y), num(a.width), num(a.height)];
    const rx = Math.min(num(a.rx, num(a.ry)), w / 2);
    const ry = Math.min(num(a.ry, rx), h / 2);
    if (rx === 0 || ry === 0) {
        return `M ${x} ${y} h ${w} v ${h} h ${-w} z`;
    }
    return `M ${x + rx} ${y} h ${w - 2 * rx} a ${rx} ${ry} 0 0 1 ${rx} ${ry} v ${h - 2 * ry} a ${rx} ${ry} 0 0 1 ${-rx} ${ry} `
        + `h ${-(w - 2 * rx)} a ${rx} ${ry} 0 0 1 ${-rx} ${-ry} v ${-(h - 2 * ry)} a ${rx} ${ry} 0 0 1 ${rx} ${-ry} z`;
}

function circle(a) {
    const [cx, cy, r] = [num(a.cx), num(a.cy), num(a.r)];
    return `M ${cx - r} ${cy} a ${r} ${r} 0 1 0 ${2 * r} 0 a ${r} ${r} 0 1 0 ${-2 * r} 0 z`;
}

function shapes(markup, name) {
    return [...markup.matchAll(/<([a-z]+)\s([^>]*?)\/>/g)].map(([, tag, body]) => {
        const a = attributes(body);
        const filled = a.fill !== undefined && a.fill !== 'none';
        switch (tag) {
            case 'path': return { d: spaced(a.d), filled };
            case 'rect': return { d: rect(a), filled };
            case 'circle': return { d: circle(a), filled };
            case 'line': return { d: `M ${num(a.x1)} ${num(a.y1)} L ${num(a.x2)} ${num(a.y2)}`, filled };
            case 'polyline': return { d: spaced(`M ${a.points}`), filled };
            default: throw new Error(`${name}: don't know how to draw <${tag}>`);
        }
    });
}

// Lucide's own look: a 24 unit square, a 2 unit line, round ends and corners, nothing filled.
// Lanyard's indigo, the colour of the λ in its notifications.
function drawable(name, markup) {
    const paths = shapes(markup, name).map(({ d, filled }) => `    <path
        android:pathData="${d}"
        android:fillColor="${filled ? '@color/notification_accent' : '#00000000'}"
        android:strokeColor="@color/notification_accent"
        android:strokeWidth="2"
        android:strokeLineCap="round"
        android:strokeLineJoin="round" />`);

    return `<?xml version="1.0" encoding="utf-8"?>
<!-- Made by scripts/shortcut-icons.mjs from the site's "${name}" icon (Lucide, ISC licence). Don't edit. -->
<vector xmlns:android="http://schemas.android.com/apk/res/android"
    android:width="24dp"
    android:height="24dp"
    android:viewportWidth="24"
    android:viewportHeight="24">
${paths.join('\n')}
</vector>
`;
}

const fileOf = name => `${prefix}${name.replaceAll('-', '_')}.xml`;
const wanted = new Set(names.map(fileOf));

for (const file of readdirSync(out)) {
    if (file.startsWith(prefix) && !wanted.has(file)) {
        unlinkSync(resolve(out, file));
        console.log(`removed ${file}`);
    }
}

for (const name of names) {
    const markup = icons.get(name);
    if (!markup) {
        throw new Error(`"${name}" is in AppTouches.cs but not in LyIcons.cs`);
    }
    writeFileSync(resolve(out, fileOf(name)), drawable(name, markup));
}

console.log(`${names.length} shortcut icons written to android/app/src/main/res/drawable`);
