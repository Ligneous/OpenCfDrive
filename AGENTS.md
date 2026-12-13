# Contributor instructions

Read the [roadmap](ROADMAP.md), [baseline](docs/custom/baseline.md) and [design notes](docs/custom/design.md). Consult [contributing](CONTRIBUTING.md), [architecture](docs/architecture.md), [development](docs/development.md) and [testing](docs/testing.md) for the task at hand. Examples of running, cleaning up, reporting issues or releasing do not grant permission.

## Privacy and publication

- Use English for public docs, code comments, commit messages, pull requests, issues and release notes. Private conversations and local notes may use the contributor's preferred language.
- Do not publish personal network conditions, proxy products, connection details, diagnostic traces, machine inventory, real paths, usernames, account details, private data or unnecessary clues to identity, nationality or location. Use synthetic examples and generic paths. Never print secrets or configuration values.
- Store private notes only in the checkout's `.local/` after verifying the local exclusion with `git check-ignore -v .local/README.md`. Add `/.local/` to `.git/info/exclude` on each new checkout. Never force-add private files or upload them in artifacts. An ignored directory is not encrypted storage. Keep credentials out of it.
- Before committing, review the full diff, staged diff, untracked files, generated files, author and committer details. Use a public alias, a GitHub no-reply address and UTC timestamps. Inspect the whole outgoing history and public text before pushing or posting. Check logs, screenshots, reports, dumps and assets separately. If sensitive content appears, stop publication and report privately.

## Data safety

- Assume a live installation may exist. Never inspect or modify real sync roots, configuration, databases, logs or provider credentials. Never test against a real cloud account.
- On a shared machine limit work to analysis, builds and reviewed isolated tests. Do not launch the app, service, mock service, installers, raw E2E scripts, `--stop`, `--unregister` or `-Backend remote` directly. Never terminate processes by name. Review cleanup, registration, process and network effects after upstream changes.
- Require fresh non-overlapping test roots. Changing settings alone is insufficient. Run integration, install, upgrade and removal tests on disposable Windows runners. Ask before system installations, elevation or significant system changes.
- Preserve both versions on uncertainty. Review deletion, overwrite, moves, conflict resolution, conversion and dehydration closely. An error or incomplete listing never authorizes removal. Keep the nonempty directory guard in place.

## Changes and validation

1. Check `git status -sb`, remotes, baseline and existing edits. Read relevant code and tests. Keep changes small and avoid unrelated formatting or refactoring.
2. Retain general cloud support through rclone. Review upstream, Nextcloud and OneDrive semantics. Add automated coverage and regression cases. Prefer events and state transitions to fixed sleeps.
3. Follow the baseline. Sync changes require WebDAV, S3 and relevant Cloud scenarios, including request budgets, transfer counts, errors and fault injection. Mocks cannot establish CFAPI correctness. Never weaken tests or introduce skips to hide failures.
4. Separate known failures, environmental limitations, regressions and unverified assumptions. Do not fix unrelated upstream defects without approval. Update project knowledge and integration risks after significant work.

## Git and GitHub

- Push only to the verified fork (`origin`). Fetch from [upstream](https://github.com/dkgs2000/OpenCfDrive) only. Specify PR targets explicitly.
- Keep main stable. Use focused `codex/feature-*`, `codex/fix-*` or `codex/docs-*` branches. Stage by path. Run `git diff --cached --check` and inspect the full staged patch. Exclude credentials, local configuration, databases, logs, dumps, test output and binaries.
- Fork PRs should start as drafts and explain purpose, AI assistance, tests and limits. Get explicit approval before upstream issues or PRs, merging main, rewriting remote history, deleting branches or repositories, changing permissions, tagging or publishing releases.
- Fetch upstream at the start of each cycle and before release. Assess conflicts and retest on an integration branch. Never push all tags or dispatch Release as a test.


## Custom builds

Read the [isolation notes](docs/custom/infrastructure.md). Default builds retain upstream identity. Use `-p:OpenCfDriveCustom=true` and the installer switch `-Custom` for the local lab only. Keep both clients off shared machines until coexistence is verified. Retest the default baseline, CustomIdentity and both MSI architectures after changing identity, packaging or process management. Check branch dependencies before integration.
