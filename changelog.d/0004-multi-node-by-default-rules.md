# Make Multi-Node Scaling the Default in Project Rules

- Updated `RULES.md` (Rule for new requests, Rules 9, 13, 24, plus a new `Multi-node defaults` section) to mandate horizontal multi-machine safety across web and worker nodes by default (stateless nodes, shared backing stores, pluggable drivers, `lease_token` fencing, authoritative database clocks, and stale-lease fencing tests).
- Updated `REVIEW.md` to treat single-machine assumptions as an **Important** blocking finding and added a multi-node invariant under `Always check`.
- Updated `AGENTS.md` to reflect multi-node defaults and sync `src/Kern.Data/` and `src/Kern.Generators/` in the layout section.
- Recorded decision `8. Multi-node by default` in `docs/decisions.md`.
