# Contributor instructions

Read the [roadmap](ROADMAP.md), [baseline](docs/custom/baseline.md) and [design notes](docs/custom/design.md). Consult [contributing](CONTRIBUTING.md), [architecture](docs/architecture.md), [development](docs/development.md) and [testing](docs/testing.md) for the task at hand. Examples of running, cleaning up, reporting issues or releasing do not grant permission.

## Privacy and publication

- Use English for public docs, code comments, commit messages, pull requests, issues and release notes. Private conversations and local notes may use the contributor's preferred language.
- Do not publish personal network conditions, proxy products, connection details, diagnostic traces, machine inventory, real paths, usernames, account details, private data or unnecessary clues to identity, nationality or location. Use synthetic examples and generic paths. Never print secrets or configuration values.
- Store private notes only in the checkout's `.local/` after verifying the local exclusion with `git check-ignore -v .local/README.md`. Add `/.local/` to `.git/info/exclude` on each new checkout. Never force-add private files or upload them in artifacts. An ignored directory is not encrypted storage. Keep credentials out of it.
- Before committing, review the full diff, staged diff, untracked files, generated files, author and committer details. Use a public alias, a GitHub no-reply address and UTC timestamps. Inspect the whole outgoing history and public text before pushing or posting. Check logs, screenshots, reports, dumps and assets separately. If sensitive content appears, stop publication and report privately.

## Acceptance ownership

- Automate routine engineering and acceptance. Build, verify hashes and manifests, exercise the isolated desktop, inspect owned leftovers, diagnose failures and repeat appropriate checks. Preserve the first failure. Report evidence and remaining limits. Do not ask the owner to copy commands or relay technical output.
- The owner handles first sign-in, dedicated secret entry and renewal, subjective product evaluation, permission changes, consequential data decisions, system integration, final merges and releases. Never solicit credentials in chat or read them with automation.
- Keep any standing authorization in private local policy outside version control. Check the current scope, executable digest, revocation state and remaining budget before each run. Never simulate interactive confirmations. Neither a public example nor a previous run grants permission.

## Data safety

- Assume a live installation may exist. Never inspect or modify production sync roots, configuration, databases, logs or provider credentials. Real access requires express authorization. Only a separately reviewed, scope-bound metadata collector may exercise a current local read grant. Keep the desktop, ordinary tests, rclone and CI synthetic. Content reads, writes and production adoption require separate decisions.
- On a shared machine limit work to analysis, builds and reviewed isolated tests. Do not launch the app, service, mock service, installers, raw E2E scripts, `--stop`, `--unregister` or `-Backend remote` directly. Never terminate processes by name. Review cleanup, registration, process and network effects after upstream changes.
- Require fresh non-overlapping test roots. Changing settings alone is insufficient. Keep CFAPI registration, install, upgrade and removal on disposable Windows runners. Verify the full call chain before running local tests. UnreadableItemsCleanupTests also registers temporary roots. Ask before system installations, elevation or significant system changes.
- Preserve both versions on uncertainty. Review deletion, overwrite, moves, conflict resolution, conversion and dehydration closely. An error or incomplete listing never authorizes removal. Keep the nonempty directory guard in place.

## Changes and validation

1. Check `git status -sb`, remotes, baseline and existing edits. Read relevant code and tests. Keep changes small and avoid unrelated formatting or refactoring.
2. Retain general cloud support through rclone. Review upstream, Nextcloud and OneDrive semantics. Add automated coverage and regression cases. Prefer events and state transitions to fixed sleeps.
3. Follow the baseline. Sync changes require WebDAV, S3 and relevant Cloud scenarios, including request budgets, transfer counts, errors and fault injection. Mocks cannot establish CFAPI correctness. Never weaken tests or introduce skips to hide failures.
4. Separate known failures, environmental limitations, regressions and unverified assumptions. Do not fix unrelated upstream defects without approval. Update project knowledge and integration risks after significant work.

## Git and GitHub

- Push only to the verified fork (`origin`). Fetch from [upstream](https://github.com/dkgs2000/OpenCfDrive) only. Specify PR targets explicitly.
- Keep main stable. Start focused `feature/*` branches from current main. Use `integration/*` for upstream updates. Stage by path. Run `git diff --cached --check` and inspect the full staged patch. Exclude credentials, local configuration, databases, logs, dumps, test output and binaries.
- Fork PRs should start as drafts and explain purpose, AI assistance, tests and limits. Get explicit approval before upstream issues or PRs, merging main, rewriting remote history, deleting branches or repositories, changing permissions, tagging or publishing releases.
- Fetch upstream at the start of each cycle and before release. Assess conflicts and retest on an integration branch. Never push all tags or dispatch Release as a test. For approved merges prepare a normal merge locally with both dates in UTC, verify its parents, identity, offset and tree, then push without force. A hosted merge can record a local time offset.

## Product and lab

- Main is the single product line. Change product code on its feature branch, run the [baseline](docs/custom/baseline.md), review the diff and use a fork PR for the unmodified product CI matrix. Require new approval per merge.
- Never merge the lab reference branch into the product. See [workflow](docs/custom/workflow.md) for the temporary overlay, integration checks and release gates. With explicit authorization, exercise the verified portable synthetic desktop and its owned worker locally without installation, registration or real inputs.
