# Isolated write account preparation

Offline only. Neither the desktop nor this candidate enrollment tool can send a write. Never enter an existing account credential. Do not enroll until independently approved.

The standalone Windows form under `tools/WriteLab` stages a new disposable account email, dedicated app password and random proposed experiment directory as one create-only current-user DPAPI record in the NativeWriteLab namespace. It does not read the metadata vault, accept secrets on the command line or issue a grant. Its self-test uses synthetic input. Same-user processes may decrypt the record and managed strings may remain in memory. This is not OS isolation.

Before any network experiment, independently bind the account and sole native mount, reject the protected identity and mount, verify owner, no external storage or shares, and confirm an empty initial inventory and adequate recovery headroom. Obtain explicit first authorization for that exact binding. Unknown evidence blocks enrollment. No bootstrap or live transport has been activated.

The offline small-experiment gate reuses the dual journal and signed observations. At most 100 modifications, 20 files, 4 MiB per item, 16 MiB in scope, 128 MiB uploaded and 16 MiB displaced. Only existing conditional replacement, file removal and empty-folder removal proposals are modeled, not initial population or recovery. The signed prior head pins the precheck to the journal reservation. A lost response holds the charge and requires independent reconciliation. A simultaneous rollback of both stores still requires an external witness.

Future checks should first provision a unique directory and a new fixed object under non-overwrite semantics. Verify content independently. Test a stale condition before a valid replacement. Stop on unexpected renames, stale success or uncertainty. Require a separate bounded read ledger, exact version and trash references, conflict-free targets and verified receipts before considering recovery. Never clear account trash or infer atomicity from preflight checks.
