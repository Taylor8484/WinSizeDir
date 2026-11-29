# SPEC section 11: Deployment, operations and UX (ADR-010)

Part of the FolderSize specification. `SPEC.md` holds scope, the decision register and the map of all sections. Section numbers are kept so cross-references such as "see §10" still work.

## 11. Deployment, operations and UX (ADR-010)

Installer should install the service and approved Explorer adapter as separately manageable components. WiX MSI is a candidate, not a final choice. Require admin elevation only for installation, protected configuration and management operations. Ordinary queries and user preferences use normal user privileges. Support clean install, upgrades, rollback, repair and uninstall; do not modify Windows binaries. Store program files in protected install paths; do not execute from user-writable paths. Use Service Control Manager restart/backoff and orderly cancellation/checkpointing. Do not create service crash/restart loops.

Default behavior: fixed local NTFS volumes, explicit drive exclusions, background indexing starts automatically, no tray icon, no telemetry. Expose health: service running, indexed volumes, progress, last successful update, journal gap, unavailable volume, rebuilding, adapter compatibility/disabled state, and aggregate resource usage. Minimize diagnostic exposure of file names/paths. Optional settings UI only after CLI and core are stable. No auto-update network service required; document offline upgrade process and compatibility map update procedure. Uninstall should remove registration and service and offer explicit removal/retention of index files; never remove user files. Service updates must handle schema migration/rebuild and adapter version mismatch safely.
