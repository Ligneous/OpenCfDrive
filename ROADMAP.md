# Development roadmap

The fork retains general cloud support. Work proceeds in order of data risk. See [baseline evidence](docs/custom/baseline.md), [design and integration risks](docs/custom/design.md) and [contributor instructions](AGENTS.md).

## Baseline

The v0.7.0 build and guarded test entry point are documented. The fork's [initialization PR](https://github.com/Ligneous/OpenCfDrive/actions/runs/49129402439) and [merged main](https://github.com/Ligneous/OpenCfDrive/actions/runs/49142481927) passed the 17-job matrix. Keep the known high-DPI failures and intermittent theme-switching failures visible in local regression results.

| Priority | Planned work | Acceptance criteria |
| --- | --- | --- |
| P0.1 | [Read-only core API](docs/custom/design.md#read-only-preflight) with bounded inventory, offline digest replay, synthetic scale and native zero-recall contracts. Sample-only preview accepted. Full report, separate content evidence and [native backend fixtures](docs/custom/koofr.md) accepted for synthetic inputs. Live libraries remain disabled | Detect equal-size, equal-time differences. Report uncertainty and collisions. No remote content reads, writes, deletes or placeholder changes |
| P0.2 | [Incoming listing validation](docs/custom/design.md#sync-listing-validation) accepted. [Execution and recovery](docs/custom/sync-risk.md) in stacked drafts | Test empty listings, bulk removal or overwrite, replay, truncation and recovery. Block unconfirmed operations |
| P0.3 | Explicit adoption and restart recovery | Convert only verified, unchanged files. Preserve content without duplicate transfers. Check database consistency, idempotence, pinning, release and recall |
| P1 | Reversible Unicode names | Research an opt-in rclone backend encoding. Test collisions, lengths, existing names and every path operation |
| P1 | Activity panel | Extend transfer and status events with history, filters, space reclaimed and prominent errors |
| P2 | Evaluate usability improvements | Branding, native UI, provider setup, sharing, versions, caching, transfer policies and multiple roots |
| P3 | Research only | Additional backends, encryption and unified management as needs emerge |

P0.2 has an accepted [independent risk assessment](docs/custom/sync-risk.md). The execution draft adds root checks and durable outgoing deletion holds. Its dependent draft exercises offline review and reconciliation for synthetic file plans. Production recovery, backend identity and conditional overwrite protection remain open. P0.3 is gated on those checks.

Record evidence, outstanding risks and the relevant baseline after each significant change. Keep proposals separate from verified results.
