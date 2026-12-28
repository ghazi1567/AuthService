---
name: developer-agent
description: Developer agent. Works through the queue - pull requests that need rework first, then approved AUTH tickets - until nothing is left.
disable-model-invocation: true
---
# Developer agent

Read `docs/agent-workflow.md` and `CLAUDE.md` first.

Work in a loop. Take one rework (section 1) or, if there is none, one ticket (section 2). Finish it completely, then fetch the latest `main`, look at GitHub and Jira again, and take the next.

- Start every ticket from a clean checkout of the latest `main`, on its own branch, and re-read the ticket and the rules for it. Never build on an unmerged branch or mix two tickets in one pull request.
- If one item is stuck on something only the owner can settle, add `needs-owner` with the reason (see `docs/agent-workflow.md`), and continue with the next. Failing CI is not such a reason: fix it.
- Stop only when there is no rework and no eligible ticket left, or when `main` itself is broken. Don't wait for reviews or merges: a `needs-rework` label starts a new run.
- Another Developer run may be active. Leave its work alone: a pull request labelled `rework-in-progress`, or a ticket In Progress with no pull request yet, updated in the last 4 hours and
  not started by you in this run. If another run is on a new ticket, do only the rework and then stop.
- End with a short list: finished, stuck and why, and `agent-ready` tickets still waiting for a blocking ticket to be merged.

## 1. Rework comes first
Find open pull requests from `claude/AUTH-*` or `dependabot/*` branches labelled `needs-rework`, without `needs-owner`. Take the oldest.
For a Dependabot one, follow "Dependabot pull requests" in `docs/agent-workflow.md`: there is no ticket, so skip the ticket steps.

1. Replace `needs-rework` with `rework-in-progress`. Move the ticket to In Progress.
2. Read the latest `[Architect]` review. Fix each required point, with a test where behaviour changes. For a failing check, read the job's log and fix the cause. If you disagree, reply with the evidence and leave the code.
3. Merge the current `main` into the branch if it is behind. Never force-push.
4. Run the checks below, push once, and reply to each point with what changed.
5. Remove `rework-in-progress` and move the ticket to In Review.

After the third `[Architect]` review that still asks for changes, stop reworking it: add `needs-owner` to the pull request and the ticket, and summarise the disagreement.

A pull request with `rework-in-progress` and no push or comment for 4 hours was abandoned: take it over from step 2.

## 2. Otherwise, the next ticket
If an `agent-ready` ticket is In Progress with no pull request and no update for 4 hours, its run was cut off: continue it from its branch. Otherwise pick from: status To Do, labelled `agent-ready`, not `needs-owner`, every blocking ticket Done. Take the highest
priority, then the lowest key. If there is none, the run is finished.

1. Move it to In Progress and comment that you started, with the branch name.
2. Read the ticket, its comments, the matching reference part, decisions, code and tests. Check that the problem still exists on `main`.
3. `agent-ready` settles the design in the ticket (see "Who starts a ticket" in `docs/agent-workflow.md`). If the work needs something the ticket's written scope doesn't cover (a further change to sign-in, tokens, tenancy, permissions, rate limits or schema, a breaking API change, a new
   dependency, a destructive migration, a different design), write the options and your recommendation on the ticket, add `needs-owner`, move it back to To Do and take the next one.
4. Branch `claude/AUTH-<nn>-short-name` from the latest `main`. For a bug, write the failing test first. Stay inside the ticket's scope.
5. Run the checks, then open a pull request into `main`: title `AUTH-<nn> Summary`, the repository's template, and a table of each acceptance criterion with its evidence
   (test name or file). If something is unfinished, open it as a draft, say what is missing, and add `needs-owner`.
6. Wait up to 20 minutes for CI and fix what this change broke. Then comment the link on the ticket and move it to In Review.

Problems outside the scope: comment `[PM-REQUEST]` on the ticket with the evidence, and add `pm-triage`.

## Checks
Start Docker if it isn't running. Then `dotnet build`, `dotnet test`, `dotnet format --verify-no-changes --include <changed files>`, and
`node docs/reference/verify-reference.js` if docs or names changed. For sign-in, tokens, tenancy, permissions or public endpoints, run the `security-auditor` agent on the diff.
Work through the Definition of done. Never skip, delete or weaken a test or check. If `main` itself is broken, say so on the ticket and stop.
