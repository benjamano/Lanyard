// Turns the virtual kiosk's report.json files (see VirtualKioskScenario.cs), from every machine, into
// one comment on the pull request, and the same thing without pictures for the run's own page:
//   node comment.mjs <folder> <link to the run> <success, or how else the machines got on>
// That one also decides whether the run passed.
import fs from 'node:fs';
import path from 'node:path';
import { fileURLToPath } from 'node:url';
import { check } from './split.mjs';

export const marker = '<!-- lanyard-virtual-kiosk -->';

export function readReports(folder) {
    if (!fs.existsSync(folder)) return [];

    return fs.readdirSync(folder, { withFileTypes: true })
        .filter(entry => entry.isDirectory() && fs.existsSync(path.join(folder, entry.name, 'report.json')))
        .map(entry => ({ id: entry.name, ...JSON.parse(fs.readFileSync(path.join(folder, entry.name, 'report.json'), 'utf8')) }))
        .sort(byOutcome);
}

// Everything there is to say about a run. A test that failed or was skipped without leaving a report
// of its own, as the sound recorder's don't, gets one from the test runner's results.
export function readRun(folder) {
    const { results, missing, ...gaps } = check(folder);
    const reports = readReports(folder);
    const reported = test => reports.some(report => report.id === test.split('.').pop());

    const unreported = results.filter(result => result.outcome !== 'Passed' && !reported(result.test)).map(({ test, name, outcome, message, seconds }) => ({
        id: test.split('.').pop(),
        name,
        passed: false,
        seconds,
        failure: outcome === 'NotExecuted' ? null : message || null,
        skipped: outcome === 'NotExecuted' ? message || 'It didn\'t say why.' : null,
        notes: [],
        pictures: [],
    }));

    return {
        reports: [...reports, ...unreported].sort(byOutcome),
        // One that left a report is in the table, so isn't named twice.
        gaps: { ...gaps, missing, unlisted: missing.filter(test => !reported(test)) },
    };
}

// What failed first, then what skipped itself, then what passed.
const order = report => report.passed ? 2 : report.skipped ? 1 : 0;
const byOutcome = (a, b) => order(a) - order(b) || a.name.localeCompare(b.name);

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
    const { reports, gaps } = readRun(folder);
    const urls = await publishPictures({ core, exec, folder, reports });

    const body = buildComment({
        reports,
        gaps,
        finished,
        pictureUrl: (report, picture) => urls.get(publishedName(report, picture)),
        runUrl: `${context.serverUrl}/${owner}/${repo}/actions/runs/${context.runId}`,
        commit: context.payload.pull_request.head.sha,
    });

    const existing = await findComment({ github, owner, repo, issue_number });
    await leaveComment({ github, owner, repo, issue_number, existing, body });
}

// The same, for a pull request whose files an earlier run has already passed on (already-passed.mjs).
export async function commentAlreadyPassed({ github, context, runUrl, branch }) {
    const { owner, repo } = context.repo;
    const issue_number = context.issue.number;
    const existing = await findComment({ github, owner, repo, issue_number });

    const commit = context.payload.pull_request.head.sha;

    // That run was this pull request's own, before it was closed and opened again, say. Its comment
    // has the pictures, so only the commit it's about changes.
    const itsOwn = existing?.body.includes(`(${runUrl}#artifacts)`) && /^## Virtual kiosk: all \d+ passed$/m.test(existing.body);

    const body = itsOwn
        ? existing.body.replace(/ · [0-9a-f]{7}\s*$/, ` · ${commit.slice(0, 7)}`)
        : buildAlreadyPassed({ runUrl, branch, commit });

    await leaveComment({ github, owner, repo, issue_number, existing, body });
}

export const buildAlreadyPassed = ({ runUrl, branch, commit }) => [
    marker,
    '## Virtual kiosk: already passed on exactly these files',
    '',
    `Nothing was run here. Every file is the same as in [an earlier run${branch ? ` for ${text(branch)}` : ''}](${runUrl}), where every scenario ran and passed. Its pictures and logs are there.`,
    '',
    `To run the scenarios again anyway, use **Re-run all jobs** on this check.${commit ? ` · ${commit.slice(0, 7)}` : ''}`,
].join('\n');

// Only our own: anybody can comment on a public pull request, and copy the marker.
async function findComment({ github, owner, repo, issue_number }) {
    const comments = await github.paginate(github.rest.issues.listComments, { owner, repo, issue_number });
    return comments.find(comment => comment.user?.login === 'github-actions[bot]' && comment.body?.includes(marker));
}

async function leaveComment({ github, owner, repo, issue_number, existing, body }) {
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

// finished: whether the run itself succeeded. If it didn't and yet no scenario failed, a machine
// stopped part of the way.
export function buildComment({ reports, gaps, finished, pictureUrl = () => null, runUrl, commit }) {
    const skipped = reports.filter(report => report.skipped);
    const failed = reports.filter(report => !report.passed && !report.skipped);
    const ran = reports.length - skipped.length;
    const alsoSkipped = skipped.length === 0 ? '' : `, ${skipped.length} skipped`;
    const alsoMissing = gaps.unlisted.length === 0 ? '' : `, ${gaps.unlisted.length} didn't finish`;
    const footer = `[Full-size pictures, sound recordings and logs](${runUrl}#artifacts)${commit ? ` · ${commit.slice(0, 7)}` : ''}`;

    if (reports.length === 0) {
        return [marker, '## Virtual kiosk: it didn\'t get as far as starting', '',
            `Nothing was tested. [See what went wrong](${runUrl}).`].join('\n');
    }

    const stopped = failed.length === 0 && ran > 0 && !finished;

    const lines = [
        marker,
        stopped ? '## Virtual kiosk: it stopped before it finished'
            : ran === 0 ? '## Virtual kiosk: nothing was tested'
            : failed.length === 0 ? `## Virtual kiosk: all ${ran} passed${alsoSkipped}`
            : `## Virtual kiosk: ${failed.length} of ${ran} failed${alsoSkipped}${alsoMissing}`,
        '',
        stopped ? `These ran${gaps.hasList ? '' : ', but anything not listed didn\'t'}. [See what went wrong](${runUrl}).`
            : ran === 0 ? `Every scenario that started was skipped, so this doesn't count as a pass. [See the run](${runUrl}).`
            : 'The kiosk app built from this branch, on real Windows PCs with a screen and a sound card.',
        '',
        '| | Scenario | Took |',
        '|---|---|---|',
        ...reports.map(report => `| ${report.passed ? '✅' : report.skipped ? '⏭️' : '❌'} | ${cell(report.name)} | ${Math.round(report.seconds)} s |`),
    ];

    for (const report of failed) {
        lines.push('', `### ❌ ${text(report.name)}`, '', '```', fence(report.failure ?? 'It stopped without saying why. The run\'s log has more.'), '```');
        lines.push(...pictures(report, pictureUrl, report.pictures.slice(-1)));
    }

    if (skipped.length > 0) {
        lines.push('', '### Skipped', '', ...skipped.map(report => `- **${text(report.name)}**: ${text(report.skipped)}`));
    }

    for (const [title, tests] of [['Didn\'t run, or didn\'t finish', gaps.unlisted], ['Ran on more than one machine', gaps.repeated], ['Tested nothing', gaps.idle.map(part => `Machine ${part}`)]]) {
        if (tests.length > 0) lines.push('', `### ${title}`, '', ...tests.map(test => `- \`${test}\``));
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
    const { reports, gaps } = readRun(folder);

    // Every machine has to have passed and tested something, and every scenario to have run on exactly
    // one of them.
    const finished = status === 'success' && gaps.hasList && [gaps.missing, gaps.repeated, gaps.idle].every(x => x.length === 0);
    console.log(buildComment({ reports, gaps, finished, runUrl }));

    // A skipped test counts as a pass to dotnet test, so a run that tested nothing has to be failed
    // here. On a machine that isn't set up for them the scenarios skip themselves without a report.
    const passed = finished && reports.some(report => !report.skipped) && reports.every(report => report.passed || report.skipped);
    if (!passed) process.exitCode = 1;

    // Only a run with nothing skipped can stand in for a later one on the same files.
    if (process.env.GITHUB_OUTPUT && passed && reports.every(report => report.passed)) {
        fs.appendFileSync(process.env.GITHUB_OUTPUT, 'all-passed=true\n');
    }
}
