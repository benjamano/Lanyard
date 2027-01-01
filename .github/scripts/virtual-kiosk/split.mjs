// Shares the virtual kiosk's scenarios between the machines that run them at the same time, and
// checks afterwards that every one ran on exactly one of them. Called from virtual-kiosk.yml.
//
// There's no list to keep up to date. Each machine asks the test runner for every scenario, shares
// them all out in the same way, and runs its own part.
//   node split.mjs share <list of scenarios> <which part>   prints that part's settings file
//   node split.mjs durations <folder with the results>      brings durations.json up to date
import fs from 'node:fs';
import path from 'node:path';
import { fileURLToPath } from 'node:url';

// How many machines there are. The workflow's matrix has to match: if it doesn't, the run fails.
export const machines = 2;

const durationsFile = path.join(path.dirname(fileURLToPath(import.meta.url)), 'durations.json');

// Seconds a scenario is taken to last when durations.json doesn't have it, which is about the average.
// It only decides how even the parts are, never which scenarios run.
const usual = 90;

// Lanyard.Tests.VirtualKiosk.MusicScenario.PlaysThrough -> MusicScenario.PlaysThrough
const shortName = test => test.split('.').slice(-2).join('.');

const inOrder = (a, b) => a < b ? -1 : a > b ? 1 : 0;

export const readList = file => [...new Set(fs.readFileSync(file, 'utf8').replace(/^\uFEFF/, '').split('\n').map(line => line.trim()).filter(Boolean))];

// Longest first, each to the part with the least so far. The same on every machine.
export function share(tests, parts, durations) {
    const lasts = test => durations[shortName(test)] ?? usual;
    const shares = Array.from({ length: parts }, () => ({ tests: [], seconds: 0 }));

    for (const test of [...tests].sort((a, b) => lasts(b) - lasts(a) || inOrder(a, b))) {
        const least = shares.reduce((a, b) => b.seconds < a.seconds ? b : a);
        least.tests.push(test);
        least.seconds += lasts(test);
    }

    return shares;
}

// In a settings file because it's too long for a Windows command line.
export const settingsFor = tests =>
    `<RunSettings><RunConfiguration><TestCaseFilter>${tests.map(test => `FullyQualifiedName=${test}`).join('|')}</TestCaseFilter></RunConfiguration></RunSettings>`;

const resultsName = part => `half-${part}.trx`;

// What each part ran, from the test runner's own results.
function readResults(folder, part) {
    const file = path.join(folder, resultsName(part));
    if (!fs.existsSync(file)) return [];

    const trx = fs.readFileSync(file, 'utf8');
    const plain = value => value.replace(/&#x([0-9a-f]+);/gi, (_, code) => String.fromCodePoint(parseInt(code, 16)))
        .replace(/&lt;/g, '<').replace(/&gt;/g, '>').replace(/&quot;/g, '"').replace(/&apos;/g, "'").replace(/&amp;/g, '&');
    const attribute = (element, name) => plain(element.match(new RegExp(`\\s${name}="([^"]*)"`))?.[1] ?? '');
    const tests = new Map();

    for (const [test] of trx.matchAll(/<UnitTest\s[\s\S]*?<\/UnitTest>/g)) {
        const method = test.match(/<TestMethod\s[^>]*>/)?.[0];
        if (method) tests.set(attribute(test, 'id'), `${attribute(method, 'className')}.${attribute(method, 'name')}`);
    }

    return [...trx.matchAll(/<UnitTestResult\s[^>]*?(?:\/>|>[\s\S]*?<\/UnitTestResult>)/g)].map(([result]) => {
        const [hours, minutes, seconds] = (attribute(result, 'duration') || '0:0:0').split(':').map(Number);

        return {
            test: tests.get(attribute(result, 'testId')) ?? '',
            name: attribute(result, 'testName'),
            outcome: attribute(result, 'outcome'),
            message: plain(result.match(/<Message>([\s\S]*?)<\/Message>/)?.[1] ?? ''),
            seconds: hours * 3600 + minutes * 60 + seconds,
        };
    });
}

// How the sharing out went, as names like MusicScenario.Playlist:
//   hasList    false if no machine got as far as listing them, when nothing can be said about what's missing
//   missing    scenarios no machine finished
//   repeated   scenarios more than one machine ran
//   idle       the parts that tested nothing, because everything in them was skipped
//   results    what the test runner said about each
export function check(folder, parts = machines) {
    const list = path.join(folder, 'scenarios.txt');
    const tests = fs.existsSync(list) ? readList(list) : [];
    const results = Array.from({ length: parts }, (_, index) => readResults(folder, index + 1));
    const times = test => results.filter(part => part.some(result => result.test === test)).length;

    return {
        hasList: tests.length > 0,
        missing: tests.filter(test => times(test) === 0).map(shortName),
        repeated: [...new Set(results.flat().map(result => result.test))].filter(test => times(test) > 1).map(shortName),
        idle: results.flatMap((part, index) => part.length > 0 && part.every(result => result.outcome === 'NotExecuted') ? [index + 1] : []),
        results: results.flat(),
    };
}

if (process.argv[1] === fileURLToPath(import.meta.url)) {
    const [command, from, part] = process.argv.slice(2);

    if (command === 'share') {
        const shares = share(readList(from), machines, JSON.parse(fs.readFileSync(durationsFile, 'utf8')));
        const mine = shares[Number(part) - 1];

        // Without this, an empty filter would run every test in the project.
        if (!mine?.tests.length) throw new Error(`There's nothing for part ${part} of ${machines} to run.`);

        console.error(`Part ${part} of ${machines}, which should take about ${Math.round(mine.seconds / 60)} minutes (all: ${shares.map(x => Math.round(x.seconds / 60)).join(', ')}):`);
        mine.tests.forEach(test => console.error(`  ${shortName(test)}`));
        console.log(settingsFor(mine.tests));
    } else if (command === 'durations') {
        const results = fs.readdirSync(from).map(name => name.match(/^half-(\d+)\.trx$/)?.[1]).filter(Boolean).flatMap(number => readResults(from, number)).filter(result => result.outcome === 'Passed');
        if (results.length === 0) throw new Error(`Nothing passed in ${from}.`);

        // Over the ones from before, for whatever this run skipped.
        const before = JSON.parse(fs.readFileSync(durationsFile, 'utf8'));
        const now = Object.fromEntries(results.map(({ test, seconds }) => [shortName(test), Math.round(seconds)]));
        const durations = Object.fromEntries(Object.entries({ ...before, ...now }).sort(([a], [b]) => inOrder(a, b)));
        fs.writeFileSync(durationsFile, `${JSON.stringify(durations, null, 2)}\n`);
    } else {
        throw new Error(`There's no command "${command}".`);
    }
}
