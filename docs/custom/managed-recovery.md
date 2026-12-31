# Managed recovery

The service-only Windows build has no desktop dispatcher. The installer pins the service executable and a short-lived deployment policy. Separate virtual service accounts authenticate the peer process against the service manager and token identity on a local pipe. The sender has no access to the signing key or control journal. The issuer does not receive the sender credential. The inspection service is not part of the write path.

## What runs

The hosted test installs two demand-start services, applies scoped program blocks, provisions disposable service-bound secrets and authenticates a pinned loopback TLS peer. It exercises the same creation and observation code used by the recovery protocol. It checks replay across service restarts, revoked policy and cleanup. Deployment is for disposable fixtures only. The synthetic initial journal and counters cannot fund live requests.

* Single create consumes one proposal with at most sixteen request slots.
* The collision protocol signs two distinct operation IDs and payload digests for one fresh target in one envelope. It reserves thirty-two slots before disclosure and shares the incident exclusion with the single path. Both preflights precede dispatch. Status and protected response bytes are tracked separately. The fixture accepts one creation and one explicit conflict only with an independent matching observation. Ambiguous rejection, missing evidence or two successes cannot settle the experiment. There is no automatic retry.

The witness blocks a sender-only rewind. An administrator able to roll back all state and program files is outside this model. A paired meter restored under the same control is not an external witness. A deadline amendment for observation is checked against both copies and the original scope and amounts. It neither supplies a local observation grant nor enables mutation.

## Remaining gates

A live deployment must bind the actual incident, preserved revisions, account, mount, approved scope, executable and immutable content to a non-reusable debit of the existing ledger. It must not initialize a fresh account budget or expose the inspection key. Require protected credential provisioning, an independently controlled destination policy and explicit deployment and experiment approval. The managed executable currently rejects non-loopback destinations.

The [pinned SDK](https://github.com/koofr/go-koofrclient/blob/cbd7fc9ad6a6/client_files.go) distinguishes automatic renaming from forced overwrite. Disabling renaming and omitting overwrite does not establish a concurrent create-if-absent guarantee. A negative preflight, one observed rejection and a simulated conflict cannot establish that guarantee either. Ordinary writes stay frozen. Retain unknown outcomes, original receipts, both preserved versions and all prior charges.
