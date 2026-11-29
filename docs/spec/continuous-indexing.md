# SPEC section 7: Continuous indexing (ADR-005)

Part of the FolderSize specification. `SPEC.md` holds scope, the decision register and the map of all sections. Section numbers are kept so cross-references such as "see §10" still work.

## 7. Continuous indexing (ADR-005)

Use `FSCTL_QUERY_USN_JOURNAL` and `FSCTL_READ_USN_JOURNAL` as the main NTFS change mechanism. The journal identifies changes, not byte deltas. Use blocking/cancellable reads or a measured equivalent to avoid busy polling. Track journal ID, valid range and next-to-read cursor per volume.

### Event processing

| Event | Required outcome |
|---|---|
| Create | Retrieve current state; add real entry contributions |
| Delete | Remove prior state only after confirmed deletion / identity invalidation |
| Extend/truncate/overwrite/close | Re-query size; compare with stored state |
| Rename / move | Replace entry relationships; adjust old and new ancestor paths |
| Folder move, same volume | Transfer cached subtree contribution; do not rescan descendants in normal steady state if hierarchy complete |
| Cross-volume move | Independent deletion and creation on respective volume indexes |
| Hard-link change | Obtain complete current link set; reconcile multiplicities across parents |
| Security change | Invalidate relevant authorization and previously delivered results according to policy |
| Journal gap / reset | Mark stale, rebuild or use approved recovery path; never silently skip history |

For each batch: collect touched IDs; read current metadata and complete relevant link state; compare against stored state; calculate net changes; coalesce ancestor deltas; commit object/entry/totals/checkpoint in one transaction; invalidate caches and send bounded notifications. Do not rely on one journal event corresponding to one size change. Re-query on close and handle actively written files; near-real-time is eventual, not per-write guaranteed.

When using the fallback, `OpenFileById` plus metadata queries alone may not enumerate all link names. Prove a correct current link-set strategy (e.g. supported link enumeration or targeted parent reconciliation) separately. If state is incomplete or a read fails temporarily, retry with bounded backoff or durably retain unresolved work before advancing the cursor; mark affected results stale/unknown. A deleted file and an access/sharing/transient error must not be treated the same. Test file reference reuse, renames, directory moves and out-of-order sampling.

Proposed normal collection window: 500 ms, normal maximum batch wait about 2 s (not a hard latency guarantee). Tune with measurements. Bound batch size, backlog, parallelism and memory; use backpressure and allow recovery under sustained churn. On restart resume only if journal ID and checkpoint range are valid. No scheduled full-drive rescan during healthy normal operation; targeted reconciliation and necessary rebuilds are allowed.
