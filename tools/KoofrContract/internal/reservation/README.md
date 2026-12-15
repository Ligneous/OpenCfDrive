# Offline reservation experiment

No network integration, live approval, user credential or automatic state creation. A test provisions one private, trusted local directory and pins its initial record. Run `go test -count=1 ./internal/reservation` from the Go module.

Two processes race for one exclusive record. Successful durable reservation consumes the nonce and charges both incoming and displaced bytes before a sender could run. A crash leaves the outcome unknown. A separate observer must establish finality, compare the full expected membership and verify retention before settlement. Never refund uncertain charges. Only exact conditional replacement, deletion and empty-folder checks are modeled. No generic upload, permanent removal, root removal or fallback.

The issuer and observer are synthetic. The model assumes immutable grant inputs, trustworthy time, a private stable directory and exclusive-create semantics. It does not withstand truncation of the complete history to an earlier valid prefix, copying the ledger or substitution by its owner. Sign and independently anchor the latest sequence before considering this for a broker. Validate the exact multipart request on the wire and account-wide retention headroom independently. Unknown headroom prevents displacement. This package is not imported by the acceptance command.
