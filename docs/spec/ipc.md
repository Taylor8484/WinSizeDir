# SPEC section 9: IPC and cache behavior (ADR-007)

Part of the FolderSize specification. `SPEC.md` holds scope, the decision register and the map of all sections. Section numbers are kept so cross-references such as "see §10" still work.

## 9. IPC and cache behavior (ADR-007)

Use a local-only Windows named-pipe endpoint with an explicit DACL, remote clients rejected, bounded messages, authenticated client identity from Windows, impersonation when required, and protocol versioning. Do not trust a client-supplied user SID, process name or administrator flag. Keep all authorization in the service. The CLI follows the same policy as Explorer; no hidden unrestricted read endpoint.

Proposed protocol operations (not wire format): `GetCapabilities`, `GetFolderSizesBatch`, `SubscribeInvalidations` (or equivalent bounded generation-based refresh), `GetIndexStatus`, and separately authorized administrative operations such as `RebuildVolume` or configuration changes. Bulk query is preferred to one IPC round trip per folder. Define request/response correlation, max batch size, message limits, timeout, cancellation, backpressure, version mismatch, reconnection and per-client rate limiting. Do not expose arbitrary SQL, filesystem reads, process manipulation, raw privileged metadata or path discovery through the API.

A request identifies a local folder by validated volume identity and file reference, or by a path resolved securely by the service under the caller's context. Resolve identifiers off Explorer's property-hook path when expensive. Validate path/identity and avoid confused-deputy and path substitution races; reject unsupported path/device/namespace forms. Batch response includes identity, optional logical bytes, index generation/freshness and explicit status (`Ready`, `Pending`, `Unavailable`, `NotAuthorized`, `Unsupported`, `Stale`, `Error`; names provisional). Do not leak existence or other metadata to unauthorized callers through error differences. No arbitrary folder listing endpoint.

Both service and DLL caches are bounded. Cache keys and invalidations must account for authorization context, session and index generation; no cross-user sharing of authorized answers. Cache miss should not be represented as 0 bytes. Negative results have bounded lifetimes. Notifications must not leak restricted paths/identities and must be scoped to authorized subscribers or use a non-sensitive generation signal. Reconnect and privilege changes invalidate cached authorization as appropriate. Choose invalidation over stale display when security cannot be established.
