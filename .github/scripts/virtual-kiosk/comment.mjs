// Turns the virtual kiosk's report.json files (see VirtualKioskScenario.cs) into one comment on the
// pull request, and the same thing without pictures for the run's own page:
//   node comment.mjs <folder> <link to the run> <success, or how else the job is going>
import fs from 'node:fs';
import path from 'node:path';
import { fileURLToPath } from 'node:url';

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

// Publishes the pictures, then writes the comment, or rewrites the one it left on an earlier push.
// Called from actions/github-script, which passes the first four.
export async function commentOnPullRequest({ github, context, core, exec, folder, finished }) {
    const { owner, repo } = context.repo;
    const issue_number = context.issue.number;
    const reports = readReports(folder);
    const urls = await publishPictures({ core, exec, folder, reports });

    const body = buildComment({
        reports,
        finished,
        pictureUrl: (report, picture) => urls.get(publishedName(report, picture)),
        runUrl: `${context.serverUrl}/${owner}/${repo}/actions/runs/${context.runId}`,
        commit: context.payload.pull_request.head.sha,
    });

    const comments = await github.paginate(github.rest.issues.listComments, { owner, repo, issue_number });
    const existing = comments.find(comment => comment.body?.includes(marker));

    if (existing) {
        await github.rest.issues.updateComment({ owner, repo, comment_id: existing.id, body });
    } else {
        await github.rest.issues.createComment({ owner, repo, issue_number, body });
    }
}

// Where each picture ended up, by its published name. A comment without pictures beats no comment.
async function publishPictures({ core, exec, folder, reports }) {
    const pictures = manifest(folder, reports);
    if (pictures.length === 0) return new Map();

    try {
        reports.forEach(report => report.pictures.forEach(picture =>
            fs.copyFileSync(path.join(folder, report.id, picture.small), path.join(folder, publishedName(report, picture)))));

        const list = path.join(folder, 'pictures.json');
        fs.writeFileSync(list, JSON.stringify(pictures));

        const { stdout } = await exec.getExecOutput('bash', ['.claude/scripts/publish-screenshots.sh', '--manifest', list, '--emit-markdown']);
        return new Map([...stdout.matchAll(/src="([^"]*\/([^"/?]+)\?v=[^"]*)"/g)].map(([, url, name]) => [name, url]));
    } catch (error) {
        core.warning(`The virtual kiosk's pictures couldn't be published: ${error.message}`);
        return new Map();
    }
}

// finished: whether the run itself succeeded. If it didn't and yet no scenario failed, it stopped
// part of the way, and the ones it never got to have no report to say so.
export function buildComment({ reports, finished, pictureUrl = () => null, runUrl, commit }) {
    const failed = reports.filter(report => !report.passed);
    const footer = `[Full-size pictures, sound recordings and logs](${runUrl}#artifacts)${commit ? ` · ${commit.slice(0, 7)}` : ''}`;

    if (reports.length === 0) {
        return [marker, '## Virtual kiosk: it didn\'t get as far as starting', '',
            `Nothing was tested. [See what went wrong](${runUrl}).`].join('\n');
    }

    const stopped = failed.length === 0 && !finished;

    const lines = [
        marker,
        stopped ? '## Virtual kiosk: it stopped before it finished'
            : failed.length === 0 ? `## Virtual kiosk: all ${reports.length} passed`
            : `## Virtual kiosk: ${failed.length} of ${reports.length} failed`,
        '',
        stopped ? `These ran, but anything not listed didn't. [See what went wrong](${runUrl}).`
            : 'The kiosk app built from this branch, on a real Windows PC with a screen and a sound card.',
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

    const pictured = reports.filter(report => report.pictures.some(picture => pictureUrl(report, picture)));

    if (pictured.length > 0) {
        lines.push('', '<details><summary>Pictures of the screen</summary>', '');
        pictured.forEach(report => lines.push(`**${text(report.name)}**`, ...pictures(report, pictureUrl, report.pictures), ''));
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
const cell = value => text(value).replace(/\\/g, '\\\\').replace(/\|/g, '\\|');
const attribute = value => text(value).replace(/"/g, '&quot;');
const fence = value => String(value).replace(/```/g, "'''").slice(0, 4000);

if (process.argv[1] === fileURLToPath(import.meta.url)) {
    const [folder, runUrl, status] = process.argv.slice(2);
    const reports = readReports(folder);
    console.log(buildComment({ reports, finished: status === 'success', runUrl }));

    // The scenarios skip themselves on a machine that isn't set up for them, which counts as a pass.
    if (reports.length === 0) process.exitCode = 1;
}
