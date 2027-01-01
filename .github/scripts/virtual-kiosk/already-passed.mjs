// Finds an earlier run of the virtual kiosk that passed on exactly the same files, so a release pull
// request doesn't spend half an hour checking what dev has just passed. Called from virtual-kiosk.yml.
//
// It compares git trees, not commits: a tree's id is worked out from every file in the repository, so
// two commits with the same tree hold the same files, this workflow and the scenarios included.
//
// A run that passes, with nothing skipped, leaves an artifact named after its tree, and so does one
// that fails. GitHub deletes them after two weeks, and then the files are tried again.

// The names virtual-kiosk.yml gives the artifacts.
export const passName = tree => `virtual-kiosk-passed-${tree}`;
export const failName = tree => `virtual-kiosk-failed-${tree}`;

const workflow = '.github/workflows/virtual-kiosk.yml';

// The one that only passes if every machine did, and every scenario ran on one of them.
const job = 'kiosk';

// The run that passed, or null. Null means the scenarios run, so every doubt ends there.
export async function findPass({ github, context, core }) {
    try {
        const why = reasonToRunAnyway(context);

        if (why) {
            core.info(`Running the scenarios: ${why}`);
            return null;
        }

        const { owner, repo } = context.repo;

        // context.sha is the commit every job checks out: for a pull request, its merge into the base.
        const { data: commit } = await github.rest.git.getCommit({ owner, repo, commit_sha: context.sha });
        const tree = commit.tree.sha;

        const named = async name => (await github.rest.actions.listArtifactsForRepo({ owner, repo, name, per_page: 100 })).data.artifacts;
        const failures = await named(failName(tree));

        for (const artifact of await named(passName(tree))) {
            // The same files have failed since, in another run.
            if (failures.some(failure => !(Date.parse(failure.created_at) < Date.parse(artifact.created_at)))) continue;

            const run = await passedRun({ github, owner, repo, artifact, tree });

            if (run) {
                core.info(`These files (tree ${tree}) already passed: ${run.url}`);
                return run;
            }
        }

        core.info(`Running the scenarios: no run has passed on these files (tree ${tree}).`);
        return null;
    } catch (error) {
        core.warning(`Couldn't tell whether these files have already passed, so the scenarios will run: ${error.message}`);
        return null;
    }
}

function reasonToRunAnyway({ eventName, runAttempt }) {
    if (eventName === 'workflow_dispatch') return 'somebody asked for this run.';

    // github-script's own copy of the context has no runAttempt in every version.
    if (Number(runAttempt ?? process.env.GITHUB_RUN_ATTEMPT ?? 1) > 1) return 'somebody asked for it to run again.';

    return null;
}

// The artifact only says where to look. The run it came from has to bear it out.
async function passedRun({ github, owner, repo, artifact, tree }) {
    const from = artifact.workflow_run;

    if (artifact.expired || artifact.name !== passName(tree) || !from?.id) return null;

    // A fork's pull request can change the workflow, so could leave any artifact it liked.
    if (!from.repository_id || from.head_repository_id !== from.repository_id) return null;

    const { data: run } = await github.rest.actions.getWorkflowRun({ owner, repo, run_id: from.id });
    if (run.path?.split('@')[0] !== workflow) return null;

    // The latest attempt's, so a run that passed and then failed when it was run again doesn't count.
    const { data: { jobs } } = await github.rest.actions.listJobsForWorkflowRun({ owner, repo, run_id: from.id, filter: 'latest', per_page: 100 });
    if (jobs.find(x => x.name === job)?.conclusion !== 'success') return null;

    return { id: run.id, url: run.html_url, branch: run.head_branch };
}
