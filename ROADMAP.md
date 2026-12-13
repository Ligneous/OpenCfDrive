# Development roadmap

The fork retains general cloud support. Work proceeds in order of data risk. See [baseline evidence](docs/custom/baseline.md), [design and integration risks](docs/custom/design.md) and [contributor instructions](AGENTS.md).

## Baseline

The v0.7.0 build, isolated test entry point and initial results are documented. Two high-DPI layout failures remain open. Verify the fork's own CI independently of upstream runs.

| Priority | Planned work | Acceptance criteria |
| --- | --- | --- |
| P0.1 | Read-only inventory and synthetic fixtures | Detect equal-size, equal-time differences. Report uncertainty and collisions. No remote content reads, writes, deletes or placeholder changes |
| P0.2 | Pause, confirmation and audit for hazardous operations | Test empty listings, bulk removal or overwrite, replay, truncation and recovery. Block unconfirmed operations |
| P0.3 | Explicit adoption and restart recovery | Convert only verified, unchanged files. Preserve content without duplicate transfers. Check database consistency, idempotence, pinning, release and recall |
| P1 | Reversible Unicode names | Research an opt-in rclone backend encoding. Test collisions, lengths, existing names and every path operation |
| P1 | Activity panel | Extend transfer and status events with history, filters, space reclaimed and prominent errors |
| P2 | Evaluate usability improvements | Branding, native UI, provider setup, sharing, versions, caching, transfer policies and multiple roots |
| P3 | Research only | Additional backends, encryption and unified management as needs emerge |

Record evidence, outstanding risks and the relevant baseline after each significant change. Keep proposals separate from verified results.


## Custom lab

The [initialization PR](https://github.com/Ligneous/OpenCfDrive/pull/1) is the base for `codex/feature-custom-isolation`. Explicit Custom builds, separate package identifiers and a synthetic local backend are implemented. Builds and offline MSI checks passed. Runtime coexistence remains unverified.

Next, verify Test on isolated runners, then perform dual installation, upgrades and both removal orders in a disposable VM. [Read-only preflight](docs/custom/design.md#read-only-preflight) can proceed independently with fixtures. Require approval before real-world installation, integration into main or release. See [isolation and CI](docs/custom/infrastructure.md).
