// Turns the virtual kiosk's report.json files into the comment on the pull request (and the same
// thing without pictures for the run's summary page).
import fs from 'node:fs';
import path from 'node:path';

export const marker = '<!-- lanyard-virtual-kiosk -->';

export function readReports(folder) {
    if (!fs.existsSync(folder)) return [];

    return fs.readdirSync(folder, { withFileTypes: true })
        .filter(entry => entry.isDirectory() && fs.existsSync(path.join(folder, entry.name, 'report.json')))
        .map(entry => ({ id: entry.name, ...JSON.parse(fs.readFileSync(path.join(folder, entry.name, 'report.json'), 'utf8')) }))
        .sort((a, b) => a.passed - b.passed || a.name.localeCompare(b.name));
}

// The name a picture has on the screenshots branch, where every scenario's share one folder.
export const publishedName = (report, picture) => `${report.id}-${picture.small}`;

// What .claude/scripts/publish-screenshots.sh needs to upload the small copies.
export const manifest = (folder, reports) => reports.flatMap(report => report.pictures.map(picture => ({
    file: path.join(folder, publishedName(report, picture)),
    viewport: 'virtual-kiosk',
    caption: picture.caption,
})));

export function buildComment({ reports, pictureUrl = () => null, runUrl, commit }) {
    const failed = reports.filter(report => !report.passed);
    const footer = `[Full-size pictures, sound recordings and logs](${runUrl}#artifacts)${commit ? ` · ${commit.slice(0, 7)}` : ''}`;

    if (reports.length === 0) {
        return [marker, '## Virtual kiosk: it didn\'t get as far as starting', '',
            `Nothing was tested. [See what went wrong](${runUrl}).`].join('\n');
    }

    const lines = [
        marker,
        failed.length === 0 ? `## Virtual kiosk: all ${reports.length} passed` : `## Virtual kiosk: ${failed.length} of ${reports.length} failed`,
        '',
        'The kiosk app built from this branch, on a real Windows PC with a screen and a sound card.',
        '',
        '| | Scenario | Took |',
        '|---|---|---|',
        ...reports.map(report => `| ${report.passed ? '✅' : '❌'} | ${cell(report.name)} | ${Math.round(report.seconds)} s |`),
    ];

    for (const report of failed) {
        lines.push('', `### ❌ ${text(report.name)}`, '', '```', fence(report.failure ?? 'It stopped without saying why. The run\'s log has more.'), '```');
        lines.push(...pictures(report, pictureUrl, report.pictures.slice(-1)));
    }

    const notes = reports.filter(report => report.notes.length > 0);

    if (notes.length > 0) {
        lines.push('', '<details><summary>What it measured</summary>', '');
        notes.forEach(report => lines.push(`**${text(report.name)}**`, '', ...report.notes.map(note => `- ${text(note)}`), ''));
        lines.push('</details>');
    }

    if (reports.some(report => report.pictures.some(picture => pictureUrl(report, picture)))) {
        lines.push('', '<details><summary>Pictures of the screen</summary>', '');
        reports.forEach(report => lines.push(`**${text(report.name)}**`, ...pictures(report, pictureUrl, report.pictures), ''));
        lines.push('</details>');
    }

    lines.push('', footer);

    return lines.join('\n');
}

const pictures = (report, pictureUrl, chosen) => chosen
    .map(picture => ({ picture, url: pictureUrl(report, picture) }))
    .filter(({ url }) => url)
    .flatMap(({ picture, url }) => ['', `${text(picture.caption)}`, '', `<img width="480" alt="${attribute(picture.caption)}" src="${url}">`]);

// Scenario names, notes and errors can hold anything the kiosk printed.
const text = value => String(value).replace(/&/g, '&amp;').replace(/</g, '&lt;').replace(/>/g, '&gt;').replace(/@/g, '@&#8203;').replace(/\s*\n\s*/g, ' ');
const cell = value => text(value).replace(/\|/g, '\\|');
const attribute = value => text(value).replace(/"/g, '&quot;');
const fence = value => String(value).replace(/```/g, "'''").slice(0, 4000);
