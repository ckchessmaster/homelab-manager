# Changelog

All notable changes to the **ControlPlane** (Homelab Orchestration & Management Plane) project will be documented in this file.

The format is based on [Keep a Changelog](https://keepachangelog.com/en/1.1.0/),
and this project adheres to [Semantic Versioning](https://semver.org/spec/v2.0.0.html).

---

## Unreleased

### Added
* **Proxmox VE VM/LXC Guest Power Management**:
  * **Power lifecycle actions for Proxmox guests**: new `POST /api/v1/hosts/{id}/proxmox/power` (Operator) dispatches `start`, `shutdown` (graceful ACPI), `reboot`, `stop` (force power off), and `reset` (hard reset, QEMU VMs only) to managed QEMU VMs and LXC containers via the Proxmox VE REST API (`/nodes/{node}/{qemu|lxc}/{vmid}/status/{action}`), returning `202 Accepted` with the task UPID. Physical hypervisor nodes are rejected (`400`) — their hardware power stays on the existing BMC/iDRAC controls; `reset` on LXC is rejected (`400`) because Proxmox VE does not expose `status/reset` for LXC.
  * **Async task tracking**: `GET /api/v1/hosts/{id}/proxmox/tasks/{upid}` (Viewer) normalizes Proxmox task status (`status`, `exitStatus`, `isStopped`, `isSuccess`, `hasWarnings`) so clients can poll to completion; terminal states invalidate `ProxmoxVitalsCache` so inventory reflects the new power state immediately. Upstream state conflicts ("already running", "not running", "is locked") map to `409`; unreachable Proxmox VE maps to `502`.
  * **Stopped-guest visibility**: `HostResponse.proxmox.status` now carries the live cluster-snapshot power state (`running`/`stopped`/`paused`) for managed guests even when `vitals` is `null` (stopped guests have no telemetry), so offline VMs/LXCs are discoverable and actionable in the Hosts inventory.
  * **Hosts UI power controls**: semantic `Stopped`/`Paused` badges plus inline quick power-on (`Start VM`) for stopped guests across the desktop table, grouped view, and mobile cards (44px touch targets); a full power action menu per guest (Hard Reset hidden for LXC); a confirmation dialog with per-action warning copy that never closes on API error (400/403/409/502/network surfaced visibly); and a bounded task-progress banner (1.5s polls, 90s deadline, abort-safe across list refetches/host switches) reporting success/warning/failure. Guest power controls also live in the host details drawer (Operator-gated).
  * **MCP tool**: `execute_proxmox_power_action` (Operator) for AI-agent-driven guest power management, always audited with `InitiatedBy = "AI Agent via MCP"`.
  * **Demo mode**: `MockProxmoxClient` now simulates per-guest power state (including stopped `lab-worker-offline` VM 109) with realistic UPIDs and running/stopped transitions.
* **Multi-Host Remediation Script Execution & MCP Tools v1**:
  * **Staged, human-approved remediation runs**: new `script_runs` / `script_run_hosts` tables (additive EF migration `AddMultiHostRemediationScriptRuns`) persist an immutable script body + normalized SHA-256 digest, `osType`/`shell`, resolved host snapshot, and rollout policy (canary-first, `maxConcurrency`, `stopOnFailureThreshold`, `triggerPostScan`). Staged runs sit in `PendingApproval` and NEVER execute until a human approves them presenting the exact digest (409 on mismatch); approval requires `Admin` when `runElevated = true`, otherwise `Operator`. v1 executes under the agent service account (`LocalSystem`/`root`) — surfaced explicitly in UI/MCP (privilege-drop sandboxing deferred to v2).
  * **Cross-platform detached execution**: `START_DETACHED_COMMAND` envelopes now carry script content/digest/OS/shell; the Go agent validates OS/shell against `runtime.GOOS` (fail-closed — the silent `sh`/`bash` → `powershell.exe` rewrite in `process.go` was REMOVED), re-verifies the SHA-256 before launch, writes `jobDir/script.{ps1|sh}` with CRLF/LF normalization, streams separate 1-byte-buffered `stdout.log`/`stderr.log` (legacy `output.log` kept for update jobs), enforces an agent-side timeout watchdog (exit 124 + `timed_out` marker), deletes the script file immediately on exit, and supports `CANCEL_COMMAND` process-tree kills (`DetachedRunner.Cancel`: `systemctl stop` / negative-PGID SIGTERM→SIGKILL on Unix, `taskkill /T /F` on Windows).
  * **Full-log archiving**: agents gzip + POST full logs to `POST /api/v1/agents/{hostId}/script-runs/{runHostId}/logs` (unified agent auth, upload-throttled, bounded retries with permanent-failure markers, restart recovery). `IScriptLogArchiveStore` persists to SeaweedFS (S3-compatible gateway, minimal pure-.NET SigV4, self-signed-tolerant named HttpClient) or a local disk PVC (unique temp + atomic rename, RWX-safe). PostgreSQL keeps a bounded UTF-8-safe 64 KiB preview (16 KiB head + 48 KiB tail, truncation flags, exact totals) for fast UI/MCP reads; full logs stream/download per host.
  * **Resilient rollout engine**: `RemediationExecutionDispatcher` (singleton + hosted service) runs canary-first waves with per-host DB leases (`REMEDIATION_HOST:{hostId}` + run-ownership leases, heartbeat renewal, release on every early-return path), pre-dispatch `AuthFailed`/`Offline`/OS-mismatch checks (revoked hosts are never downgraded to legacy GUID auth), bounded-deadline polling with preview accumulation, post-run targeted SBOM re-scans via `ISbomCollectionDispatcher`, startup + periodic orphan recovery, and `Completed`/`CompletedWithErrors`/`Failed`/`Cancelled` convergence.
  * **REST + MCP surface**: `GET/POST /api/v1/security/remediations` (+ approve/cancel/retry-failed/full-log endpoints) and six MCP tools — `list_script_runs`, `get_script_run`, `get_cve_affected_hosts` (Viewer reads) plus `stage_script_run`, `cancel_script_run`, `retry_failed_script_hosts` (Operator, gated by new `ControlPlane:Mcp:AllowRemediationScriptWrites=false` default-deny). `list_vulnerabilities` gained an exact `cveId` filter and `ISecurityAuditService.GetCveAffectedHostsAsync` projects CVE → deduplicated hosts grouped by OS with agent health signals. Staged bodies are scanned for inline-secret patterns (non-blocking warnings; matches never echoed).
  * **Minimal v1 UI**: lazy `Remediations` sub-tab in the Security Audit view (pending-approval queue, run detail with immutable script body/digest/rollout policy, per-host status + preview tabs + truncation banners + full-log links, Approve/Cancel/Retry dialogs with visible 403/409/500/network error banners, stage-script form) plus a pending-approval badge on the Security sidebar item and `?tab=security&securityTab=remediations&runId=…` deep links. Desktop table / mobile card split, 44px touch targets.
  * **Packaging**: Helm `remediationLogs` block (provider Auto/S3/Local, SeaweedFS S3 settings + optional existingSecret, local PVC mount) and `mcp.allowRemediationScriptWrites` mapping; ingress `proxy-body-size` raised to 128m for dual-stream log uploads.
* **Trivy Security Scanning Enhancements (Phases 1-4)**:
  * **Exploitability enrichment**: Findings are now enriched with CISA KEV catalog membership (with remediation due dates), FIRST.org EPSS probabilities/percentiles, NVD API v2 CVSS scores (rate-limited, capped per scan, optional `SecurityAudit__NvdApiKey`), and Microsoft MSRC CVRF v3.0 KB→CVE expansion for Windows advisories. Defender definition/MSRT updates classify as deterministic `Low` heuristic findings instead of `Unknown`.
  * **Composite TruRisk-style `RiskScore` (0-100)** combining CVSS base weight, EPSS, KEV bonus (85 floor), internet-exposure modifiers, and unfixable penalties; findings sort `KEV → RiskScore → Severity → LastSeenAt` across REST API and MCP `list_vulnerabilities`.
  * **Severity normalization fixes**: `OsvClient` now parses `CVSS_V4`, always extracts numeric CVSS scores, maps Debian/Ubuntu `ecosystem_specific.urgency`, and normalizes `DEBIAN-CVE-*`/`UBUNTU-CVE-*` ids to canonical `CVE-*`; Trivy CLI/Operator parsers extract `CvssScore` (previously hardcoded null); `agent_native` apt rows are deduplicated against OSV findings for the same package+version.
  * **Suppression rules**: New `security_suppression_rules` table with fingerprint/cve/advisory/package matching, optional asset scoping, expiry, and required reasons; KEV findings are never suppressed and previously suppressed findings auto-resurface (with push alert) when their CVE enters the KEV catalog. Full CRUD via REST (`/api/v1/security/suppression-rules`) and a new Security Audit UI tab.
  * **Host SBOM pipeline (Phase 2)**: `controlplane-agent` gained a scoped `syft` collector (`collect_sbom` command) streaming gzipped CycloneDX SBOMs to `POST /api/v1/agents/{hostId}/sbom` (gzip-bomb caps, node-token auth); the API scans stored SBOMs centrally with the pinned `trivy sbom`, surfacing unmanaged runtimes (nvm/volta Node.js, global npm/pip/conda, Go/Rust binaries, JARs) with OS-package dedup. New Host SBOMs UI tab with per-host toggle (Admin), on-demand collection (Operator), and freshness metadata.
  * **Kubernetes misconfiguration scanning (Phase 3)**: In-app `trivy k8s --scanners misconfig` runs per cluster during K8s scans (`trivy_k8s` findings stored as `findingType: misconfiguration` with resolution guidance in the inspector); graceful RBAC-forbidden degradation; toggle via settings.
  * **Cloudflare exposure correlation (Phase 4)**: Cached Cloudflare DNS records + K8s Ingress hostnames stamp `isInternetFacing`/`exposedHostnames` on workload findings (+10 risk modifier) without ever triggering a live drift audit; snapshot summary persisted under `cloudflare_exposure_snapshot`.
  * **Scan scopes**: `POST /api/v1/security/scan` accepts `sbom` and `misconfigs` in addition to `all`/`hosts`/`kubernetes`/`appliances` (single daily schedule retained per Q6=C).
* **Trivy supply-chain hardening**: `docker/api/Dockerfile` now downloads the pinned `v0.77.0` release tarball and verifies its SHA-256 checksum instead of piping `install.sh` into `sh` (avoids `v0.69.4` / floating `latest` per CVE-2026-33634).
* **Managed `syft` provisioning & SBOM collection diagnostics**:
  * **Automatic syft companion binary**: host SBOM collection previously failed fleet-wide with `syft is not installed or not on PATH` because nothing provisioned syft on managed hosts. The API now downloads, SHA-256-verifies (against the official `syft_{version}_checksums.txt`), extracts, and caches the pinned `anchore/syft` release (default `1.58.0`, configurable via `SecurityAudit:SyftVersion` / `SYFT_VERSION`) and serves the raw executable from `GET /api/v1/agents/tools/syft/{arch}` (+ `/checksum` metadata) for `linux/amd64`, `linux/arm64`, and `windows/amd64`. Managed hosts need no direct internet egress.
  * **Agent auto-install**: `controlplane-agent` resolves syft from a sidecar next to the agent binary, `PATH`, or `/usr/local/bin`, and otherwise downloads it from the ControlPlane API on first `collect_sbom` — failing closed when the `X-Syft-Sha256` header is missing or the digest mismatches. `syft` scan failures now surface the real exit status + stderr instead of being masked by the downstream upload HTTP error.
  * **Installer scripts**: `install-agent.sh` / `install-agent.ps1` (and the API fallback scripts) install the checksum-verified syft companion best-effort next to the agent binary; new `--skip-syft` / `-SkipSyft` switches opt out.
  * **Collection status visibility**: SBOM collection attempts are now persisted (`LastSbomCollectAttemptAt` / `LastSbomCollectStatus` / `LastSbomCollectError`, additive EF migration `AddSbomCollectionStatus`), dispatched through a shared deduplicating `ISbomCollectionDispatcher`, logged at Warning on failure, and exposed via `GET /api/v1/security/sboms`. The Host SBOMs UI shows `Collecting…` / `Failed` badges with the API error diagnostic, disables duplicate collects while in flight, and polls only while a collection is active.
  * **Diagnostics fix**: the SBOM upload endpoint's misleading `expected Content-Encoding: gzip` error now correctly describes the gzip magic-byte/Content-Type check.
  * **Fleet-wide SBOM collection**: new `POST /api/v1/security/sboms/collect-all` (Operator) dispatches `collect_sbom` to every online agent-managed host with per-host scanning enabled in one action — returning a dispatched/skipped summary with per-host skip reasons (agent offline, scanning disabled, already in progress) — plus a "Collect all" button in the Host SBOMs panel toolbar. Per-host in-flight deduplication is handled by the shared `ISbomCollectionDispatcher`.
* **Configurable SBOM exclude patterns (no agent rollout required)**: new custom syft excludes at two scopes — global `SbomExtraExcludes` (Security Audit settings card, Admin) and per-host patterns (`PATCH /api/v1/hosts/{hostId}/sbom-settings`, nullable `hosts.agent_sbom_exclude_patterns_json` column, additive EF migration `AddHostSbomExcludePatterns`). The dispatcher merges both (order-preserving dedup, capped at 100) into repeatable `--exclude <pattern>` args on `collect_sbom`; agents merge them with their static per-OS and Linux `/proc/mounts` excludes (validated: invalid patterns warn-and-skip, never abort the scan). Wire-compatible: older agents ignore unknown `--exclude` args. Patterns are validated server-side (`SbomExcludePatternValidator`: scan-root-relative `./`, `*/`, `**/` globs, no drive letters, 400 on invalid) and edited in the UI via a global textarea and a per-host "Excludes" dialog with an `N excludes` badge.
* **Linux dynamic mount excludes**: the agent now reads `/proc/mounts` at collection time and excludes network/virtual/container filesystems (`nfs*`, `cifs`, `fuse.*`, `overlay*`, `tmpfs`, …) plus Kubernetes/Longhorn storage mounts (CSI `globalmount`, pod volume trees, `/longhorn/` paths on plain ext4/xfs) by path — live PVC data no longer gets crawled on hosts with custom kubelet roots.
* **Chunked Cross-Platform SBOM Collection & Fast OS Inventory v1**:
  * **Two-tier collection**: a fast native installed-software inventory (Tier 1 — Windows Registry Uninstall + best-effort `winget`; Linux `dpkg-query`/`rpm -qa`/`apk`, new `host_os_inventory` table, `POST /api/v1/agents/{hostId}/inventory`, 6h cadence + on-demand dispatch) is decoupled from the deep chunked `syft` scan (Tier 2). The 10s WS heartbeat stays strictly pending-updates.
  * **Per-root chunked syft scanning (Windows & Linux)**: deterministic top-level chunk plans (plus extra fixed drives on Windows and optional `C:\Users\*` per-user splitting), configurable fleet (`SbomMaxConcurrentCollections`, default 4, dynamic gate) and per-host chunk concurrency, **uncapped** per-chunk timeout (`SbomScanTimeoutMinutes`: `0` = unlimited, `>= 1` no upper cap; the PR #36 liveness heartbeat + `StaleRunTimeoutMinutes` reaper remain the dead-pod detector), structured per-chunk timing/byte/error telemetry, and **server-side per-chunk upload & deterministic CycloneDX merge** (`POST /api/v1/agents/{hostId}/sbom/chunks`, `host_sbom_chunks` table, `Completed`/`Partial`/`Failed` rollups — a crash in chunk N never discards chunks 1..N-1).
  * **Windows reparse/junction/broken-symlink/OneDrive safety**: new `mounts_windows.go` pre-flight skips NTFS reparse points, broken symlinks (`.antigravitycli`), and cloud placeholders (`System.sav`), normalizes MSYS `/c/...` paths, captures `Access is denied` (`.config`) as bounded chunk warnings without aborting siblings, and preserves all 42 baseline `windowsExcludes` (Go↔C# parity test intact) with chunk-root-relative translation; Linux `/proc/mounts` dynamic excludes remain active per chunk.
  * **Dedicated scratch dir & throttling**: syft runs from `%ProgramData%\ControlPlaneAgent\tmp` / `/var/lib/controlplane-agent/tmp` at `BELOW_NORMAL_PRIORITY_CLASS` (Linux `nice -n 10` + best-effort `ionice -c3`); Microsoft Defender **stays enabled at all times** — the temp-dir exclusion is strictly opt-in via the `-ExcludeTempDirFromDefender` installer switch, with read-only `DefenderTempExclusionStatus` telemetry.
  * **Unified agent auth (Option A)**: per-host scoped tokens (`cpat_` + 256-bit CSPRNG, SHA-256 hashed at rest, constant-time compare, revocable) valid on BOTH the WS `/agent-hub` and every agent HTTP upload; shared `ApiKey` keeps working; legacy GUID-only WS sessions stay temporarily accepted but are flagged `HostGuidLegacy` + `AuthMismatchDetected` (the WIN-TITA-SERVER 401 failure mode) with UI warning, `GET /api/v1/agents/auth-health`, Admin rotate/revoke/re-adopt endpoints, and per-host tokens now minted at adoption time instead of embedding the master ApiKey.
  * **MCP**: 3 read-only tools (`get_host_sbom_chunks`, `get_host_auth_health`, `get_host_os_inventory`) + 2 gated-write tools (`trigger_host_sbom_collection` behind `ControlPlane:Mcp:AllowSbomWrites`, `rotate_host_auth_token` behind `ControlPlane:Mcp:AllowHostAuthWrites` — never returns raw tokens), both default-deny, audited as `AI Agent via MCP`.
  * **Docs**: `docs/runbooks/windows-sbom-and-token-rotation.md` (opt-in Defender snippet, rotation/re-adoption runbook, 3-host rollout checklist) + updated `docs/mcp-server.md`.

### Fixed
* **Phantom foreign-OS vulnerabilities on Proxmox hypervisors (`proxmox`, Debian 13)**: the `trivy_sbom` detector reported a whole set of Debian 12 (`bookworm`) packages (`sudo 1.9.13p3-1+deb12u2`, `curl 7.88.1-10+deb12u12`, `openssl 3.0.15-1~deb12u1`, …) next to the real Debian 13 Tier-1 inventory — syft was sweeping a secondary OS rootfs (LXC container rootfs / ZFS subvolume) while scanning `dir:/`. The Linux static excludes now skip `./var/lib/lxc/**` (each LXC container is a complete — often different — OS with its own dpkg database), and dynamic `/proc/mounts` excludes now also skip `zfs`/`zfu` dataset mounts that sit OUTSIDE the canonical Linux FHS top-level directories: Proxmox ZFS-root pool legacy mounts (`rpool` at `/rpool`, custom pools at operator-chosen paths) expose CT subvolumes `subvol-<id>/rootfs` and VM disks `vm-<id>/disk-N` to the scanner, but datasets mounted at FHS paths (`/var`, `/usr`, `/home`, `/opt`, …) are the host OS on split-dataset ZFS-on-root layouts and stay in scope — a blanket fs-type rule would silently wipe the real dpkg inventory. The Linux chunk planner likewise never plans an excluded top-level mount as a chunk (its own-root exclude is necessarily dropped by the chunk translation, which would scan the tree in full anyway). `SbomDefaultExcludes` mirror + parity test updated; the dynamic-mounts note now mentions ZFS. Stale `trivy_sbom` findings auto-resolve after the next successful SBOM pass with the new agent.
* **Fleet-wide SBOM collection collided with the upload throttle on fleets with 3+ online hosts**: the agent streams syft stdout through an `io.Pipe` into `POST /api/v1/agents/{hostId}/sbom`, so each running collection held one of the endpoint's 2 upload-throttle slots for its ENTIRE scan (up to ~180s); unbounded `collect-all` dispatch left the third+ host's upload waiting past the 60s slot budget and failing with HTTP 503. `SbomCollectionDispatcher` now gates concurrent collections to the throttle capacity (`MaxConcurrentCollections = UploadThrottleConcurrency`), queueing the remainder in waves (per-host dedup still applies; queued hosts show `Collecting…` immediately) instead of racing the throttle. The collect-all summary message now reports the ACTUAL per-reason skip counts (offline / scanning disabled / already in progress) instead of a hardcoded guess, notes when dispatches are queued, and the Host SBOMs UI notice surfaces the per-host skip reasons returned by the API.
* **Host SBOM collection aborted on every managed host after syft provisioning landed**: syft's directory-source resolver only accepts `--exclude` patterns that are scan-root-relative and prefixed with `./`, `*/`, or `**/` (it slash-normalizes the scan root and every indexed path, then matches doublestar globs). The agent's absolute patterns (`/proc/**`, …) and Windows-native patterns (`C:\Windows\WinSxS\**`, `**\.cache\**`, …) were rejected with `invalid exclusion pattern(s)`, so `syft` exited 1 and the (empty) gzipped upload failed CycloneDX validation with HTTP 400/401. `SelectExcludes` now emits root-relative, forward-slash patterns for both platforms (verified end-to-end against syft 1.58.0: resolver acceptance plus an A/B package-lock probe proving `./proc/**` and `**/.cache/**` exclude correctly), and a new unit test asserts every pattern satisfies the resolver's prefix/slash rules.
* **SBOM collection timeout on chatty hosts (`CHLOES-LAPTOP`, `CHRIS-DESKTOP`, `kube-host-02`)**: the agent's stderr drain (`io.ReadAll(io.LimitReader(stderr, 64 KiB))`) stopped reading once syft emitted 64 KiB of `WARN unable to access path=...` lines; the OS pipe buffer filled and blocked syft until the 15m/60m scan timeout fired, with the diagnostic tail frozen mid-line. The drain now runs continuously through a 64 KiB tail ring buffer (`tailBuffer`), so syft never blocks and timeout errors report the actual FINAL stderr lines (line-aligned, never truncated mid-word).
* **Linux exclude gap (`kube-host-02`)**: `unixExcludes` only skipped `./var/lib/kubelet/pods/**`, missing custom kubelet roots (`/data/kubelet/**`), CSI plugin mounts (`plugins/kubernetes.io/csi/driver.longhorn.io/.../globalmount/...`), and live Longhorn PVC data. The static list now covers the whole `./var/lib/kubelet/**` tree, `/data/{kubelet,containerd,docker,longhorn}` + `./var/lib/longhorn/**`, and any nested `**/kubelet/{pods,plugins}/**`; dynamic `/proc/mounts` excludes catch the rest.
* **Windows exclude gap (`CHLOES-LAPTOP`, `CHRIS-DESKTOP`)**: `windowsExcludes` now skips `./AgentMesh/workspaces/**` (restricted `.state/auth-vault` ACLs that produced `Access is denied` stalls plus large session clones), `./XboxGames/**`, `./SWSetup/**`, `./ProgramData/Docker/**`, and `./ProgramData/containerd/**`.
* **Release pipeline failed to publish GitHub Releases when the tagged commit lagged `main` (`gh release create --target` → HTTP 403)**: GitHub's workflow-scope enforcement (changelog 2023-11-02, [cli/cli#9514](https://github.com/cli/cli/issues/9514)) rejects `GITHUB_TOKEN` on the releases API when a release targets a bare commit SHA that is behind the default branch and the intervening diff touches workflow files — the v1.17.7 release run failed exactly this way after PR #30 changed `ci.yml` while the tag pointed at the previous commit, even though the identical workflow published v1.17.8 (target == HEAD) seconds later. The publish step now omits `--target` and lets GitHub resolve the release against the existing tag ref, which is outside the enforcement; `--target` must not be re-added.
* **SBOM dispatch gate decoupled from the upload throttle (supersedes the 2-slot parity gate above)**: with the two-phase collector, syft output is buffered to a temp file and uploaded only after the scan, so a running scan holds NO upload-throttle slot — yet a single stalled Windows host still monopolized 1 of only 2 dispatch slots and starved the fleet queue. `SbomCollectionDispatcher.MaxConcurrentCollections` is now an independent constant set to **4** (bounds concurrent syft scans on the shared hypervisors), while `HostSbomEndpoints.UploadThrottleConcurrency` stays **2** (bounds concurrent gzip decompression/validation memory on the 1Gi API pods — each upload can transiently hold up to 25 MB compressed + 150 MB inflated). The collect-all summary reports the dispatch-gate capacity ("Collections run 4 at a time; the remainder are queued").
* **Windows `syft` scans stalled on heavy non-software trees (`WIN-TITA-SERVER`, workstation fleets)**: `windowsExcludes` now also skips package-manager caches (`**/node_modules/**`, `**/.nuget/**`, `**/.cargo/**`, `**/.m2/**`, `**/.gradle/**`, `**/.git/**`), VM/disk images (`**/*.vhdx`, `**/*.vmdk`, `**/*.iso`), game libraries (`**/SteamLibrary/**`, `**/Program Files (x86)/Steam/**`), per-user roaming app data (`**/AppData/Roaming/**`), and personal media/doc trees (`**/Users/*/Downloads/**`, `**/Users/*/Documents/**`, `**/Users/*/Videos/**`, `**/Users/*/Pictures/**`). Trade-off: npm/Electron packages under `node_modules` and per-user roaming app data no longer appear in Windows host SBOMs; global runtimes under `Program Files`, `Program Files (x86)`, `ProgramData`, and `AppData/Local/Programs` remain scanned. The scan source stays a full `dir:%SystemDrive%\`.
* **Orphaned ad-hoc SBOM jobs and stuck `Collecting` host statuses are now reaped**: API pod evictions/crashes mid-collection left `Running` `adhoc-command`/`command` `UpdateJob` rows (e.g. jobs `681726b1` / `f8a7567a` on `WIN-TITA-SERVER`) and hosts pinned to `LastSbomCollectStatus = 'Collecting'` forever — and because `AgentLivenessBackgroundService` suppresses `HostOffline` push alerts for hosts with active jobs, orphaned rows also silently disabled offline alerting. `SecurityAuditWorker` now runs an **age-based** reaper at startup and every 15-minute tick — even when scheduled security scans are disabled — flipping rows older than `max(StaleRunTimeoutMinutes, SbomScanTimeoutMinutes + 4m dispatcher headroom)` to `Failed` with diagnostics (the cutoff auto-stretches for long configured scan timeouts, so active work is never reaped prematurely) and broadcasting `JobStatusChanged` best-effort. Strictly age-based (never a blind startup sweep), so it is safe across concurrent API replicas; provider-portable by design (status filter in SQL, age filter in memory — the EF Core SQLite provider cannot translate `DateTimeOffset` column-vs-parameter comparisons).
* **Stale-SBOM reaper no longer kills actively queued/running collections**: `SbomCollectionDispatcher.RunAsync` stamped `LastSbomCollectAttemptAt` BEFORE queueing on the dispatch gate and never refreshed it, so under the default 30m cutoff a wave-2 host still actively RUNNING past the cutoff — and wave-3+ hosts legitimately QUEUED behind stalled peers — were flipped to `Failed` by the new age-based reaper (the queued hosts were then silently skipped by the post-gate status guard). The dispatcher now **heartbeats** `LastSbomCollectAttemptAt` every 60s — and again immediately on gate acquisition — for as long as the collection is in flight, via a single atomic `ExecuteUpdateAsync` (portable PostgreSQL/SQLite) that touches only the stamp column and only while the persisted status is `Collecting`. The reaper's age check therefore measures time since the last LIVENESS SIGNAL: queued/running hosts survive indefinitely, and a collection orphaned by a pod crash stops heartbeating and is reaped after the cutoff exactly as before.
* **`trivy-cache` emptyDir evictions (`exitCode 137` on both `controlplane-api` replicas)**: the 2Gi `trivy-cache` emptyDir was exceeded by the vulnerability DB + Java DB + fanal/image extraction artifacts ("Usage of EmptyDir volume \"trivy-cache\" exceeds the limit \"2Gi\""). The Helm default `securityAudit.trivyCache.sizeLimit` is raised to **6Gi** (`values.yaml` + template fallback; `existingClaim` remains available for RWX setups), and every trivy-touching scan run now ends with a best-effort `trivy clean --scan-cache --quiet` (30s bound, never fails the run, `CancellationToken.None` so cancelled/timed-out runs also reclaim) that drops ephemeral scan artifacts while KEEPING the vulnerability/Java DBs cached.
* **SBOM upload 401s were silent and credential parsing brittle**: rejections on `POST /api/v1/agents/{hostId}/sbom` (stale node tokens from hosts adopted before `ApiKey` was configured — the `WIN-TITA-SERVER` failure mode where the WebSocket hub still accepts the host-GUID session, the host appears online and accepts `collect_sbom`, then the upload 401s) now emit a structured Warning with hostname, host id, and a secret-free failure reason (token/key VALUES are never logged). `IsAgentAuthorized` trims bearer/query `token` values and the configured `ApiKey`, and a whitespace-only `Authorization: Bearer ` header falls through to the `?token=` credential instead of producing a spurious 401. The security contract is unchanged: when `ApiKey` is set it is REQUIRED (constant-time compare); the host GUID is never accepted. `AgentHubMiddleware` is intentionally untouched until the fleet token audit follow-up.

### Changed
* `security_findings` schema extended (finding_type, is_kev, kev_due_date, epss_score/percentile, risk_score, cvss_source, enriched_at, is_internet_facing, exposed_hostnames_json, suppression fields) with new indexes; new `host_sboms` table; EF migration `EnhanceSecurityScanningPipeline`.
* `hosts` schema extended with nullable SBOM collection status columns (`agent_sbom_last_collect_attempt_at`, `agent_sbom_last_collect_status`, `agent_sbom_last_collect_error`); EF migration `AddSbomCollectionStatus` (additive, no raw provider-specific SQL).
* `hosts` schema extended with nullable per-host SBOM exclude patterns (`agent_sbom_exclude_patterns_json`, JSON array string — no provider-specific array types); EF migration `AddHostSbomExcludePatterns` (additive, PostgreSQL + SQLite portable). `PUT /api/v1/security/settings` and `PATCH /api/v1/hosts/{hostId}/sbom-settings` accept the new exclude fields (both partial-update safe: omitting a field preserves it, `[]` clears).
* Security Audit settings gained toggles for SBOM scanning, K8s misconfig scanning, NVD/MSRC enrichment, and KEV auto-resurface; MCP `get_security_summary` reports KEV/internet-facing/misconfig/suppressed counts.
* Helm chart: dedicated `securityAudit.syftCache` volume (512Mi emptyDir or `existingClaim`) mounted at `/app/syft-cache` — the size-limited 256Mi `agent-dist` volume cannot hold three ~60-90 MB syft binaries; `securityAudit.syftVersion` pins the served release.

## v1.17.7

### Fixed
* **Kubernetes misconfiguration hardening (Trivy `KSV-0020` / `KSV-0021` / `KSV-0110`, all 6 findings)**: the Helm chart now runs the API and frontend workloads under dedicated non-root identities above 10000 — `runAsUser`/`runAsGroup`/`fsGroup` `10001` for `api` and `10002` for `frontend`, with `fsGroupChangePolicy: OnRootMismatch` on both pod security contexts — and both container images create a matching `controlplane` user/group at those numeric IDs (`USER 10001:10001` / `USER 10002:10002`) so chart manifests and image identities agree. The API pod also sets `HOME=/tmp` so `$HOME`-fallback subprocesses (Helm, kubectl) write into the writable `/tmp` emptyDir while `readOnlyRootFilesystem: true` is active. `KSV-0110` (workload in the `default` namespace) is suppressed via path-scoped `.trivyignore.yaml` exceptions for the two Deployment templates, consistent with the chart's other templates intentionally omitting `metadata.namespace` (Helm renders per install namespace); `trivy config charts/controlplane` now reports zero findings.

## v1.13.1

### Fixed
* **Agent release binary version injection (`ldflags` symbol case mismatch)**:
  * Fixed `.github/workflows/release.yml` passing `-X main.version=${VERSION}` instead of `-X main.Version=${VERSION}` when cross-compiling `controlplane-agent`, which caused Go's linker to silently ignore the release version and ship `v1.13.0` binaries that still reported `1.12.3` in heartbeats (triggering repeated mass-update loops).
  * Added a `-version` CLI flag to `controlplane-agent` and a post-build CI verification gate asserting the compiled binary reports the expected release version.
  * Unified `MassAgentUpdateService.TriggerMassUpdateAsync` and `GetVersionInfoAsync` version comparison via `IsAgentOutdated` so `v`-prefixed versions are handled consistently across both endpoints.
  * Synchronized all SemVer version references across Helm chart, API/CLI csprojs, `AgentBinaryService`, Go agent `Version`, and frontend package/e2e fixtures to `1.13.1`.
* **Multi-Replica VM & GPU Resource Vitals**:
  * Propagated live agent heartbeat metrics (CPU, RAM, disk, and GPU utilization/VRAM/temperature) across active-active `controlplane-api` replicas via `PostgresAgentMessageBus` (`BuildBoundedPresenceEnvelope`) and `AgentConnectionManager.GetLatestMetrics` so VMs/hosts connected to peer pods no longer appear without resource usage.
  * Added short-TTL cached Proxmox VE VM/LXC fallback telemetry (`cpu`, `maxcpu`, memory, disk, uptime) in `HostService` and `ProxmoxVitalsCache` for VMs without an installed or online agent (such as Home Assistant OS), and surfaced live VM vitals and GPU usage inside hypervisor `HostedVms` summaries.
  * Added standard Windows install path fallbacks (`System32` / `NVIDIA Corporation\NVSMI`) for `nvidia-smi.exe` in `controlplane-agent`, and enhanced `HostVitalsBadge` compact mode to surface VRAM percentage and GPU tooltips on VMs.

## v1.13.0

### Added
* **End-to-End GPU Telemetry & Hardware Inventory**:
  * Added live GPU utilization, VRAM usage, temperature, and power draw collection in `controlplane-agent` (Linux via `nvidia-smi` + `/sys/class/drm`, Windows via `nvidia-smi` + `Win32_VideoController` / CIM) and Redfish/iDRAC PCIe fallback.
  * Added GPU inventory cards, live GPU vitals badges, GPU health evaluation, configurable GPU temperature thresholds, and MCP telemetry support.

## v1.12.3

### Fixed
* **Standalone-PWA touch scrolling regression**:
  * Removed the `@media (display-mode: standalone)` rule in `src/frontend/src/index.css` that set `overscroll-behavior-y: contain` on `html, body`. Combined with `overflow-x: hidden`, this trapped touch-scroll gestures on `body` and prevented scroll chaining to the viewport when running as an installed PWA (standalone mode), while the same build scrolled normally in a mobile browser.
  * Added a Playwright stylesheet regression guard in `mobile-scroll.spec.ts` ensuring no page-root (`html`, `body`, `:root`) CSS rule sets `overscroll-behavior` / `overscroll-behavior-y` to `contain` or `none` (including inside `@media`, `@layer`, or `@supports` blocks).

## v1.12.2

### Fixed
* **Mobile touch scrolling & overlay scroll-lock hardening**:
  * Added a reference-counted body scroll lock (`lockBodyScroll`) used by `Dialog` and `Sheet`: nested overlays can no longer release the background scroll lock while another overlay is still open, and the lock is always fully released on close. The lock now pins both `<html>` and `<body>` so background scrolling is prevented on iOS Safari as well.
  * Scrollable overlay bodies (`SheetBody`, `DialogBody`) use `overscroll-behavior: contain` with `min-h-0` so drawer/modal content scrolls independently without chaining to the page behind.
  * Removed the global `max-width: 100vw` clamp from `html, body` (a mobile layout/scroll quirk source); horizontal clipping remains via `overflow-x: hidden`.
  * Added real touch-drag Playwright regressions (Pixel 7 & iPhone 14 profiles) covering main-view touch scrolling and scrollability after opening/closing the More drawer and host inspector.
* **Stale version shown in the UI**:
  * Added an anonymous `GET /api/version` endpoint returning the deployed API's assembly `InformationalVersion` (single source of truth: `ControlPlane.Api.csproj` `<Version>`).
  * Frontend now resolves the runtime version via the `useAppVersion()` hook (fetched once, cached indefinitely) and renders it in the desktop sidebar, mobile "More" drawer, auth gate, and System & Settings header. Falls back to the build-time `package.json` version (labeled `(build)`) when the API is unreachable, e.g. frontend-only local dev.
  * Removed all hardcoded `v1.9.0` version literals from frontend components so the displayed version can never drift from the deployed backend again.

## v1.12.1

### Added
* **Installable Mobile PWA & Web Push Notifications** *(shipped in v1.12.0, released cleanly in v1.12.1)*:
  * Added branded ControlPlane PWA icon suite (`icon-192.png`, `icon-512.png`, `icon-maskable-512.png`, `apple-touch-icon.png`, `badge-72.png`), `manifest.webmanifest`, App-Shell Service Worker (`sw.js`), offline banner, in-app install guide, and non-blocking update toast.
  * Added zero-dependency `.NET 10` Web Push Notifications (`RFC 8291` / `RFC 8292` VAPID) with encrypted P-256 key management, per-device subscription preferences, and Settings UI controls across Docker Nginx, Helm chart, and Standby CLI.
* **Automated PR & Main-Branch CI**:
  * Enabled `push` and `pull_request` triggers (`branches: [main]`) with concurrency cancellation in `.github/workflows/ci.yml`.
  * Added Vitest unit and component test execution (`npm test`) to both `ci.yml` and `release.yml`.

### Fixed
* **Release CI Compilation Failure (`CS1503`)**:
  * Fixed `WebPushCrypto.EncryptPayload` passing a `ReadOnlySpan<byte>` to `HKDF.Extract` instead of `byte[]` (`userAuthSecret.ToArray()`), resolving the `.NET 10` Release build failure in `v1.12.0`.
* **Playwright CI Runner Portability**:
  * Guarded workstation-specific `/home/ckingdon/...` paths in `src/frontend/playwright.config.ts` with `fs.existsSync` so `e2e-tests` runs cleanly on GitHub Actions `ubuntu-latest` runners.

---

## v1.11.2

### Added
* **Backend Helm Repository URL Persistence & Local Repo Discovery**:
  * Added `IHelmRepoStore` (`HelmRepoStore`) backed by `ControlPlaneDbContext.SystemSettings` (dual-provider EF Core LINQ for PostgreSQL and SQLite) to persist chart and release repository URLs on install/upgrade and supply resolved repository hints during update checks and release detail lookups.
  * Added `IHelmClient.ListRepositoriesAsync` (`helm repo list -o json`) to discover configured local Helm repositories as fallback hints.

### Fixed
* **Helm Chart Update Detection Across Artifact Hub, `index.yaml`, and OCI Registries**:
  * Fixed `HelmUpdateService.QueryArtifactHubAsync` using `?name=` (ignored by Artifact Hub, returning only the global top-20 starred packages) instead of `?ts_query_web=...&limit=60&deprecated=false`.
  * Fixed Artifact Hub candidate ranking (`Official` -> `Stars` -> `ProductionOrganizationsCount` -> `VerifiedPublisher`) and filtered out deprecated packages so low-star third-party mirrors no longer shadow official repositories.
  * Added pre-release fallback via `/api/v1/packages/helm/{repo}/{chart}` (`available_versions`) and `-pre` tag recognition so charts whose newest release is a pre-release (e.g. `cilium 1.21.0-pre.4`) still report newer stable updates.
  * Fixed `QueryIndexYamlAsync` stopping at 2,000 lines, bleeding into subsequent chart blocks, and picking the first entry instead of the highest compatible SemVer.
  * Normalized `docker.io` / `index.docker.io` to `registry-1.docker.io` and added `Link` pagination in `QueryOciTagsAsync`.
  * Enforced cache TTL expiration (30 minutes for valid results, 5 minutes for unverified/failed checks) in `HelmUpdateService.GetCached`.
  * Updated `HelmClient.ParseChartField` to parse `v`-prefixed chart versions (e.g. `cert-manager-v1.14.4`).
* **Helm Releases UI Status & Initial Check Responsiveness**:
  * `WorkloadService.ListHelmReleasesAsync` now waits up to 3 seconds for uncached update checks on initial load, while `useHelmReleases` polls every 3 seconds until all releases receive update metadata.
  * Fixed `HelmReleasesView` and `HelmReleaseDetailDrawer` displaying `"Up to date"` when `latestVersion` was `null`; unverified charts now display `"Unverified"` with the diagnostic tooltip.

---

## v1.11.1

### Added
* **Fleet Batch Force-Termination & History Management**:
  * Added `POST /api/v1/orchestration/temporal/batch/{batchId}/terminate` (force-terminates parent and child Temporal workflows and cancels matching active `UpdateJobs`), `POST /api/v1/orchestration/temporal/batch/terminate-all` (sweeps all active/stuck batches and orphaned Temporal workflows), `POST /api/v1/orchestration/temporal/batch/purge`, and `DELETE /api/v1/orchestration/temporal/batch/{batchId}`.
  * Added **Kill** / **Kill All Stuck**, **Delete** / **Clear Fleet History**, and **Force Kill** controls to `WorkflowsView` and `FleetRollingDashboardModal`.

### Fixed
* **Fleet Batch Status Persistence & Expired/Canceled Display**:
  * Fixed `GET /api/v1/orchestration/temporal/batch` and `/active` defaulting to `"Pending"` whenever Temporal workflow lookup threw `NotFound` (after retention expiry or Temporal reset); missing workflows are now persisted as `"Expired"` instead of remaining `"Pending"` forever.
  * Persisted `LastKnownStatus`, `CompletedHosts`, `FailedHosts`, `ActiveHostname`, `IsPaused`, and `FinishedAt` inside `StoredRollingBatch` so closed/completed batches retain progress counts and avoid redundant Temporal queries, and removed SQLite-incompatible `DateTimeOffset` SQL ordering/comparisons in batch endpoints.
  * Normalized Temporal's `"Canceled"` status to `"Cancelled"` and recognized `"Terminated"`, `"TimedOut"`, `"PartiallyFailed"`, and `"Expired"` in both backend endpoints and frontend status badges/polling.
  * Updated `POST /api/v1/orchestration/temporal/batch/{batchId}/signals/cancel` to fall back to force-termination if cooperative signaling fails and persist `"Cancelled"` state immediately.

---

## v1.11.0

### Added
* **Durable Detached Agent Command Execution (`START_DETACHED_COMMAND` / `POLL_DETACHED_COMMAND`)**:
  * Compute node agents (`controlplane-agent`) now execute long-running package upgrades detached from the agent service lifecycle (`systemd-run` transient units with `setsid` fallback on Linux; detached process groups on Windows) with persisted job directories, incremental log-offset streaming, atomic `exit_code` files, idempotent re-start semantics, and 24-hour job directory retention cleanup.
  * `HostUpgradeWorkflow` now splits `UpgradePackages` into idempotent `StartPackageUpgradeAsync` + adaptive workflow-level `PollPackageUpgradeStatusAsync` loops (with automatic legacy fallback for pre-1.11.0 agents), surviving WebSocket disconnects, `systemd`/`udev` restarts, and single-replica ingress/Temporal restarts without 30-minute orphaned hangs.
* **Boot-ID Telemetry & Reconnection Verification**:
  * Agents now report OS `bootId` (`/proc/sys/kernel/random/boot_id` on Linux, `NtQuerySystemInformation` boot time on Windows), per-connection `sessionId`, and `capabilities` (`["detached_commands", "boot_id"]`) in heartbeats.
  * `HostUpgradeWorkflow` polls `CheckAgentReconnectedAsync` requiring a verified `bootId` change (or observed disconnect + fresh session for legacy agents), eliminating post-reboot false-positive races.
* **Dynamic Topology-Aware Rolling Upgrade Serialization & Bounded Post-Drain Readiness Gate**:
  * `RollingUpgradeWorkflow` inspects live Kubernetes node/pod topology before each wave (`InspectClusterTopologyAsync`) and enforces `MaxParallelism = 1` for control-plane/etcd nodes and nodes currently hosting critical infrastructure pods (`ingress-nginx`, `temporal`, `redis`, `controlplane-api`, `postgres`/`cnpg`, `coredns`), keeping the active orchestrator node last.
  * Added a bounded post-drain readiness gate (default `90s`, max `120s`, `warn_and_proceed` on timeout) in `HostUpgradeWorkflow` to wait for evicted critical pods to reschedule Ready without ever hanging indefinitely.
* **Inter-Pod RPC Response Bus & Dependency Health Endpoint**:
  * Added `RpcResponse` routing on `IAgentMessageBus` / `PostgresAgentMessageBus` (bounded under PostgreSQL's 8,000-byte `pg_notify` limit) and exposed `/healthz/dependencies` for Temporal health observability.

### Changed
* **Temporal Activity & Compensation Retry Policies**: Configured bounded retry policies across all `HostUpgradeWorkflow` activities and Saga compensations (`UncordonNodeAsync`, `RollbackSnapshotAsync`), and added transient-offline retries to `RunHealthProbesAsync` and Standby `PostFlightHealthProbeStep`.
* **Clean `controlplane-api` Self-Eviction**: `KubernetesAdapter.DrainNodeAsync` now evicts regular pods first and `controlplane-api` pods last (self pod strictly last), allowing Temporal retries on surviving replicas instead of rebooting nodes underneath running API pods. Added `POD_NAME`, `terminationGracePeriodSeconds: 45`, and a 5-second `preStop` hook to `charts/controlplane/templates/api-deployment.yaml`.
* **Readiness Probe Decoupling**: Moved `TemporalHealthCheck` from the `ready` tag to `dependencies` so 30–60s single-replica Temporal restarts no longer pull `controlplane-api` out of Service endpoints and drop agent WebSockets.

### Fixed
* **`CordonNode` Timeout Misclassification**: Added strict `LookupNodeStatusAsync` that only skips cordoning on explicit HTTP `404 NotFound`; Kubernetes API timeouts, network errors, and 5xx responses now propagate for retry instead of rebooting nodes undrained.
* **Reconnection & Reboot-Ack Races**: Fixed `AgentConnectionManager.HandleRemotePresenceAsync` resolving `_reconnectWaiters` on routine inter-pod `"Heartbeat"` events (and fabricating `IsSimulated = true` sessions), fixed `WaitForRebootCommencingAsync` returning `true` on timeout, and seeded `WorkflowLogEmitter` sequence counters from DB `MAX(SequenceId)` across pod failover.
* **Proxmox `WARNINGS: <N>` Task Handling**: `ProxmoxTaskStatus.IsSuccess` and `ProxmoxTaskPoller` now treat `WARNINGS: <N>` exit statuses (such as post-rollback `qmstart`) as successful with a structured warning log instead of throwing `InvalidOperationException`.
* **Temporal OAuth2 M2M Credentials & Hostname Mismatch Logging**: Trimmed whitespace/newlines from `Temporal__Auth__*` settings, added actionable empty-secret diagnostics and automatic `client_secret_basic` fallback on `400 invalid_client`, and throttled `AgentHeartbeatHandler` hostname mismatch warnings to once per hour per host.

---

## v1.10.2

### Changed
* **ControlPlane API Memory Limit**: Raised the default `api.resources.limits.memory` in
  `charts/controlplane` from `512Mi` to `1Gi`. The API routinely sits above 350 MiB in production and
  now fans out to the kubelet stats summary for PVC inventory usage, so the previous limit left almost
  no headroom on the second replica.

### Fixed
* **PVC Inventory Usage Reporting (Workloads -> Storage)**:
  * The PVC inventory derived `usedBytes` from the Longhorn volume `status.actualSize`, which is the
    physical size the storage layer retains for a volume: live data plus snapshot layers plus blocks the
    guest filesystem already freed. Because Longhorn snapshots the current head whenever a volume is
    expanded, every resized claim instantly reported a full bar (for example a 20Gi workspace holding
    159 MB of files showed 28.4 GiB and 100%) even though its filesystem sat at 1% usage.
  * `KubernetesAdapter.GetStorageOverviewAsync` now reads live filesystem usage per claim from the kubelet
    stats summary (`/api/v1/nodes/<node>/proxy/stats/summary`, matched through `pvcRef`), so the bar and
    percentage reflect the mounted filesystem. Longhorn's physical size is returned separately as
    `longhornPhysicalBytes` and rendered as a labelled `on disk` value with an explanatory tooltip and
    legend, never as filesystem usage.
  * Removed a fallback that invented usage as 38% of capacity for bound claims without a Longhorn record.
    Unknown usage is now reported as unknown. Claims with no running pod show on-disk size only, since the
    kubelet has no filesystem for them.
  * Requires the cluster credential to permit `nodes/proxy` `get`. Where it is not granted, the inventory
    degrades to on-disk size instead of a percentage rather than guessing.

---

## v1.10.1

### Fixed
* **Content Security Policy (CSP) OIDC Origin Scoping**:
  * Fixed an issue where path-scoped OIDC authority URLs (e.g. `https://authentik.domain.com/application/o/app-slug/`) caused browsers to block OAuth2 token exchange (`/application/o/token/`) and userinfo endpoints (`/application/o/userinfo/`) with Content Security Policy violations.
  * Updated `charts/controlplane/templates/frontend-configmap.yaml` and `docker/frontend/40-configure-csp.sh` to parse and whitelist the OIDC authority's root origin (`scheme://host[:port]`) in CSP `connect-src` and `frame-src`.

---

## v1.10.0

### Added
* **Generic OpenID Connect (OIDC) Authentication & IdP Agnostic Architecture**:
  * **Backend JWT Authentication Engine (`OidcJwtOptions`, `OidcRoleClaimsTransformation`)**: Completely migrated from Zitadel-specific authentication to generic OpenID Connect. Added configuration options supporting any standard OIDC identity provider (Authentik, Dex, Keycloak, etc.) via `Oidc:Authority` / `Oidc:IssuerUrl`. The audience automatically falls back to `ClientId` if unspecified.
  * **Configurable Claims & Strict Role Transformation**: Implemented `OidcRoleClaimsTransformation` to extract roles from configurable claims (`Oidc:RoleClaimType`, default `groups`) and map custom IdP groups (e.g. `admin`, `authentik Admins`) to canonical ControlPlane roles (`Admin`, `Operator`, `Viewer`). Username resolution maps cleanly to `Oidc:NameClaimType` (`preferred_username`).
  * **Generic Temporal M2M OAuth2 Token Provider (`ITemporalTokenProvider`, `TemporalOAuth2TokenProvider`)**: Replaced Zitadel-coupled token acquisition with a generic OAuth2 `client_credentials` provider for Temporal workflow orchestrator communication.
  * **Frontend OIDC PKCE Integration (`authConfig`, `roleUtils`, `AuthProvider`)**: Standardized frontend authentication on generic `VITE_OIDC_*` variables with dynamic fallback to `/api/v1/auth/config`. Updated role mapping utilities and login button branding.
  * **Lightweight Dex Identity Provider for Local Development (`ControlPlane.AppHost`)**: Replaced the legacy Zitadel container stack and YARP proxy in Aspire with a single-container Dex identity provider (`dexidp/dex:v2.41.1`) pre-configured with local test users (`admin`, `operator`, `viewer`) and direct Authentik proxy compatibility.
  * **Production Helm Chart Modernization (`charts/controlplane`)**: Updated chart configuration from Zitadel to `oidc.*`, updated frontend CSP script injection, defaulted `oidc.audience` fallback, and removed legacy compose directory.

---

## v1.9.0

### Added
* **Global Workflow Approval Alerting & Quick-Review System**:
  * **App Header Indicator (`AppHeader`)**: Added a persistent amber vitals pill with pulsing shield icon visible across all application views on desktop and mobile, displaying active waiting approval counts and opening the review modal directly.
  * **Navigation Badges (`AppSidebar` & `MobileBottomNav`)**: Dynamic warning badge on the `Workflows & DAGs` sidebar item and pulsing badge dot on mobile bottom navigation whenever an update pipeline reaches a human gate.
  * **Persistent Approval Toast (`ApprovalToastNotification`)**: Floating high-contrast glassmorphic notification banner with direct "Review & Approve" action and dismissible reminder lifecycle.
  * **Global Quick Approval Modal (`QuickApprovalModal`)**: Modal accessible from any tab without losing view state, supporting multi-job queues, single-click "Approve Reboot", "Reject & Abort" (with optional reason prompt), batch "Approve All", and deep links to the visual DAG canvas.
  * **Workflows & DAGs Table Integration (`WorkflowsView`)**: Added dedicated "Awaiting Approval" filter tab, glowing amber status badge, and prominent "Review Approval" row actions.
  * **Host Inventory Amber Gate Badges (`HostTable`, `HostMobileCardList`, `GroupedHostView`)**: Distinct amber "Awaiting Approval" badges with shield icons on host rows, opening the approval modal on click.
* **Windows Server License Evaluation & Automatic Rearm Engine**:
  * **Agent Evaluation Collector**: Added automatic detection of Windows evaluation status, remaining grace days, and rearm counts via `slmgr.vbs` and WMI.
  * **Durable Rearm Workflow (`IWindowsLicenseRearmWorkflow`)**: Temporal workflow coordinating preflight checks, non-destructive rearm execution, coordinated reboot, and health verification.
  * **Operator UI & Badges**: Added `WindowsLicenseBadge`, evaluation warnings in Host Inventory, and modal with one-click rearm trigger.

---

## v1.8.1

### Fixed
* **Multi-Pod Command Result Resolution (`AgentCommandExecutor`)**:
  * Added `IAgentMessageBus.OnJobLogReceived` subscription to `AgentCommandExecutor`. When an agent command is forwarded to a peer replica, the originating pod now receives the streamed log frames and `complete` / `exit_code` events across the inter-pod message bus, successfully resolving `WaitForCompletionAsync` without timing out.
* **Proxmox VM Hypervisor Recovery Following Rollback**:
  * Implemented `StartVmAsync` across `IProxmoxClient`, `ProxmoxClient`, and `MockProxmoxClient` using Proxmox VE API `POST /api2/json/nodes/{node}/qemu/{vmid}/status/start`.
  * Updated `ProxmoxActivities.RollbackSnapshotAsync` to automatically power on the virtual machine immediately after `qmrollback` completes, preventing nodes from remaining permanently powered off in stopped state following snapshot restoration.
* **Hypervisor Snapshot Pruning & Idempotency**:
  * Enhanced `ProxmoxActivities.CreateSnapshotAsync` to query existing snapshots via `ListVmSnapshotsAsync` and automatically prune pre-existing snapshots bearing identical names before creating a new baseline snapshot, eliminating Proxmox duplicate snapshot errors.
* **Orchestration Foreign Key Protection & On-the-Fly Job Upsert**:
  * Added `HostId` parameter to `UpdateJobStatusInput` and forwarded target host ID from `HostUpgradeWorkflow` Step 0.
  * Enhanced `UpdateJobActivities.UpdateStatusAsync` and `WorkflowLogEmitter` to automatically upsert missing `UpdateJob` database records when `HostId` is available.
  * Guarded `step_logs` database persistence against unpersisted jobs, preventing PostgreSQL foreign key constraint violations (`FK_step_logs_update_jobs_JobId`) when sub-workflows emit logs before job creation.
* **Decoupled API Liveness and Readiness Probes**:
  * Mapped a lightweight dedicated `/healthz/live` endpoint checking process liveness without external database dependencies, preserving pod survival during transient database failovers.
  * Updated Helm chart `api.livenessProbe` to probe `/healthz/live` while maintaining readiness checks against `/healthz`.
  * Updated frontend Nginx proxy configuration to forward `/healthz` subpaths cleanly to the API upstream.

---

## v1.8.0

### Added
* **Active-Active Multi-Replica Support (Zero-Broker Inter-Pod Bus via PostgreSQL `LISTEN`/`NOTIFY`)**:
  * **Inter-Pod Message Bus (`IAgentMessageBus`, `PostgresAgentMessageBus`, `InMemoryAgentMessageBus`)**: Built an asynchronous brokerless communication plane using PostgreSQL's native `LISTEN`/`NOTIFY` on channel `controlplane_bus` for Kubernetes cluster mode, with a clean in-memory fallback for SQLite Standby mode preserving Invariant 1 (Dual-Topology Portability).
  * **Global Cross-Pod Agent Presence & Liveness Sync**: Updated `AgentConnectionManager` to track remote pod presence alongside local WebSocket sessions. In-flight heartbeats, connections, and disconnections are fanned out immediately across pods. Cold-booting pods automatically seed remote presence on startup via database records so newly launched replicas recognize online agents without waiting.
  * **Inter-Pod Command Forwarding**: Commands issued via REST, MCP, or UI directed at agents connected to peer pods are transparently routed across the message bus to the owning pod and dispatched to the active WebSocket session, completely eliminating split-brain drops.
  * **Deterministic Reboot Acknowledgment Fanout**: Reboot commencing signals received from agents are published across the message bus, unblocking `WaitForRebootCommencingAsync` callers on any replica.
  * **Cross-Pod Real-Time Terminal Streaming (`JobLogHubBridge`)**: Added `JobLogHubBridge` to subscribe to inter-pod `JobLog` and `JobStatus` events, forwarding frames directly to local SignalR `JobLogHub` client groups. Users connected to any pod can watch real-time console logs regardless of which pod the target agent is connected to.
  * **Production High Availability Scale**: Restored `replicaCount: 2` in production Helm chart with 100% stable fleet connectivity across all 13 node agents.

---

## v1.7.0

### Added
* **Resilient In-Cluster Upgrades & Deadlock Elimination**:
  * **Self-Pod Eviction Exemption**: Updated `KubernetesAdapter.IsEvictable` to exempt ControlPlane API pods (`app.kubernetes.io/part-of=controlplane` & `app.kubernetes.io/component=api`) from eviction during `DrainNodeAsync`. Prevents orchestrator suicide during node updates, allowing the active worker to finish package upgrades and trigger host reboots.
  * **Orchestrator-Last Rolling Update Queue Sorting**: Added `SortTargetsOrchestratorLast` to `RollingUpgradeWorkflow`. Automatically detects the Kubernetes node hosting the orchestrator pod via Downward API `KUBERNETES_NODE_NAME` and moves that node to the end of the batch queue so all other cluster nodes are updated, verified, and uncordoned first.
  * **Kubernetes Node 'Ready' Condition Gate**: Added `WaitForNodeReadyAsync` in `IKubernetesAdapter` and `AwaitNodeReadyAsync` in `KubernetesActivities`. In `HostUpgradeWorkflow`, explicitly verifies that the rebooted node reaches condition `Ready == True` before restoring scheduling via `UncordonNodeAsync`.
  * **Database & CloudNativePG Failover Resiliency**: Extended Npgsql EF Core connection resiliency to 10 retries with up to 30-second backoff and configured TCP keepalives (`Keepalive=15`) and increased connection timeouts (`Timeout=30`, `CommandTimeout=60`), preventing database dropouts and workflow aborts during 15–45 second CloudNativePG primary failovers.
  * **High Availability Helm Chart Primitives**:
    * Created `api-pdb.yaml` with a `PodDisruptionBudget` (`minAvailable: 1`) protecting ControlPlane API pods.
    * Increased default `api.replicaCount` to 2 and enabled default `podAntiAffinity` on `kubernetes.io/hostname`.
    * Injected `KUBERNETES_NODE_NAME` via Downward API into `api-deployment.yaml`.
  * **Go Compute Node Agent Multi-Hub Fallback**:
    * Added `CONTROLPLANE_STANDBY_HUB_URL` / `-standby-hub-url` flag and configuration support in `src/agent/internal/config`.
    * Implemented automatic failover in the agent WebSocket loop to connect to the Standby runner when the in-cluster hub is unreachable during full-cluster maintenance.

---

## v1.6.0

### Added
* **Private Helm Repositories & OCI Registry Authentication**:
  * **Private OCI Registry Support (`oci://...`)**: Added first-class support for installing and upgrading Helm charts from private OCI registries (such as GitHub Container Registry `ghcr.io`, Docker Hub, Harbor, Quay, AWS ECR, and Azure ACR). Dynamically synthesizes an isolated temporary Docker config (`--registry-config`) with restricted permissions and cleans it up after execution.
  * **Classic HTTP/HTTPS Repository Authentication**: Added `--username`, `--password`, and `--pass-credentials` flags when installing from authenticated HTTP/HTTPS Helm repositories (Nexus, Artifactory, ChartMuseum).
  * **Kubernetes Secret Resolution**: Seamlessly resolves credentials from existing cluster secrets (`kubernetes.io/dockerconfigjson`, `kubernetes.io/dockercfg`, or `Opaque` credentials) so existing `imagePullSecrets` can be linked directly to Helm chart deployments.
  * **Registry Credential Store (`IRegistryCredentialStore`)**: Introduced a thread-safe registry credential store that caches credentials, discovers host Docker/Helm configurations (`~/.config/helm/registry/config.json`, `~/.docker/config.json`), and authenticates bearer token exchanges (e.g. against `https://ghcr.io/token`) during background chart version and update discovery.
  * **MCP Operational Tooling**: Enriched the `install_helm_chart` tool with optional `registryUsername`, `registryPassword`, and `registrySecretName` parameters for autonomous AI pair programming.
  * **Interactive Frontend UI**: Added an expandable **Private Repository & Registry Authentication** card in `<InstallHelmModal />` with one-click selection between Public, Username & Token (with masked input and GHCR PAT guidance), and existing Cluster Secret dropdown selection.
  * **Security & Credential Sanitization**: Enforced strict masking (`********`) of sensitive tokens and passwords across all process outputs, log streams, and error diagnostics.

---

## v1.5.2

### Fixed
* **Kubernetes Custom Resource Definitions (CRDs) Discovery & Management**:
  * **Alphabetical CRD Truncation**: Resolved an issue in `KubernetesAdapter.ListAllWorkloadsAsync` where custom resources beyond the first 25 alphabetically sorted CRDs (such as Opstree Redis operator CRDs under `redis.redis.opstreelabs.in`) were omitted from "All Resources" and CRD view filtering. Expanded CRD discovery up to 250 CRDs with 10 concurrent query workers and support for both namespaced and cluster-scoped custom objects.
  * **Custom Resource Conflict Resolution & Dry-Run**: Fixed `KubernetesAdapter.ApplyManifestYamlAsync` to handle existing custom resources during create/apply. Instead of failing with unhandled 409/422 conflicts when updating without a specified resourceVersion, it resolves existing objects, injects current `metadata.resourceVersion`, strips stale `status`, and applies updates via native `MergePatch` with fallback to `Replace`.
  * **Accurate API Version & Group Resolution**: Enhanced manifest parsing in `ApplyManifestYamlAsync` to parse `apiVersion` (group/version) directly from YAML documents, correctly routing custom resource manifests to their intended API versions (e.g. `v1beta2` vs `v1beta1`).
  * **Clean YAML Export for CRDs**: Enhanced `KubernetesAdapter.GetResourceYamlAsync` to strip cluttering server-managed metadata (`managedFields`, `resourceVersion`, `uid`, `generation`, `creationTimestamp`, and `status`) when exporting custom resource YAML, allowing seamless in-place editing.
  * **Dry-Run & Error Transparency**: Updated both the backend result messaging and `<CreateResourceModal />` to surface detailed server warnings and ensure dry-run/apply results report failure when 0 resources are processed, preventing false success indications.

---

## v1.5.1

### Fixed
* **Out-of-Band BMC (iDRAC / Redfish) Inventory & Host Resolution**:
  * **Network BMC Resolver**: Resolved an issue in `IdracClientFactory.ResolveByHostIdAsync` where instances configured with `ConnectionMode = "network"` were ignored when linking hosts to their out-of-band Redfish controllers. Added fallback to single configured BMC instances.
  * **Physical vs Virtual Disk Priority**: Updated `HostHardwareService.GetHardwareInventoryAsync` so that when an out-of-band BMC (iDRAC / Redfish) returns true physical disks, it detects virtual RAID controller LUNs (such as PERC H710P/H730P or MegaRAID volumes), surfaces the controller in **Storage Controllers & RAID**, and populates **Physical Disks & SMART** with the underlying physical drives.
  * **Dell Bay Slot Parsing**: Enhanced `RedfishClient.GetDrivesAsync` with regex fallback to extract drive bay numbers (`Bay 0`, `Bay 1`) from Dell drive identifiers (`Disk.Bay.N:...`).
  * **Live BMC Vitals on Host Overview**: Updated `HostService.GetHostVitalsAsync` to resolve network BMC telemetry (live power draw, ambient/CPU thermals) without requiring redundant manual IP linkage.

---

## v1.5.0

### Added
* **OPNsense Adapter Enhancements & Security Center**:
  * **Interface Parsing & Zone Inspection**: Resolved empty interface tables by implementing defensive JSON parsing in `OPNsenseClient` that handles numeric metadata tokens, evaluates booleans dynamically, and falls back to `/api/diagnostics/interface/getInterfaceConfig`. Surfaces all active zones (`[CAMERA]`, `[GUEST]`, `[IOT]`, `[KUBERNETES]`, `[LAN]`, `[SERVERS]`, `[TRUSTED]`, `[WAN]`, `[WAN2]`) in `<OPNsenseInterfacesTable />` with search filtering and one-click MAC copy.
  * **Firmware Updates & On-Demand Checking**: Added on-demand update trigger (`POST /api/adapters/opnsense/{instanceId}/firmware/check`) and `<OPNsenseFirmwareBanner />` with upgrade package counts, reboot required warnings, and direct WebGUI updater deep-links.
  * **HAProxy & ACME Telemetry**: Deep inspection of HAProxy frontends, backends, sessions, and server UP/DOWN health (`os-haproxy`) and Let's Encrypt SSL/TLS certificate expiry countdowns (`os-acme-client`) with graceful plugin fallback notices.
  * **Firewall States & Suricata IDS Alerts**: Active Packet Filter (PF) live states table utilization, filter rule counts, network aliases, and real-time Suricata IDS alert feed with alert dismissal, UI-only threat signature ignoring, and an Ignored Rules management dialog.
  * **Hardware Vitals & Live ARP Discovery**: Live CPU load averages (1m / 5m / 15m), Memory gauge, Disk gauge, thermal sensors, and ARP neighbor table with one-click node adoption.
  * **MCP Operational Tools**: Enriched `get_op_nsense_status` and added `check_opnsense_updates` tool for AI pair programmers.
* **Hardware Inventory, Monitoring & Wear-Out Telemetry**:
  * **Comprehensive Storage Telemetry**: Physical disk inventory tracking media types (NVMe, SATA, SAS), SMART health status, wear-out percentages, and operating temperatures.
  * **RAID Controllers & PSUs**: In-band and out-of-band telemetry for storage controllers (battery backup unit health, firmware) and redundant PSUs with input wattage and line status.
  * **Hardware Threshold Alerts**: Configurable temperature and wear-out threshold indicators in hardware inventory and settings.
* **Demo Mode & Standalone Presentation Architecture**:
  * Added demo mode adapters across all infrastructure providers (Proxmox, Kubernetes, UniFi, OPNsense, Redfish, iDRAC, Helm, Home Assistant) using scrubbed RFC 5737 documentation subnets and generic homelab domains.
  * Added one-click demo state reset modal.

---

## v1.4.2

### Added
* **Multi-Homed Host & Multi-IP Adoption Support**:
  * Enhanced Proxmox QEMU/LXC adapter with `TryGetGuestIpAddressesAsync` to collect all active IPv4 interfaces from guest agents.
  * Added `AllIpAddresses` and `AgentInstalled` properties to discovery candidates and `DetectedIps` to `HostResponse`.
  * Added multi-IP dropdown selector with manual IP override in both `<AdoptNodeModal />` and `<ImportCandidateModal />`, allowing one-click selection of alternative network interfaces (e.g. VLAN 20, 30, 70, 80) or custom IP input for multi-homed nodes like `nvr-host`.
  * Multi-IP interface badge in DiscoveryView desktop and mobile candidate cards showing additional detected IP count.

### Fixed
* **Discovery Candidate State & Adoption Blockers**:
  * Resolved false-positive "Managed" status on discovered candidates where a host record existed in inventory but the background agent daemon was not yet deployed (`!candidate.agentInstalled`).
  * Added distinct "Pending Agent" badge and direct "Adopt Agent" workflow button in `<DiscoveryView />` (desktop and mobile) for unadopted nodes.
  * Re-enabled checkbox selection on "Pending Agent" candidates to allow batch adoption.
  * Fixed conflict rejection in `ImportCandidateAsync` so importing existing unmanaged or partially-adopted candidates safely updates their network IP and adapter metadata without failing.
* **Hub URL Resolution & Local Dev Preservation**:
  * Fixed `ResolveHubUrl` and `ResolveLanAddress` in `NodeAdoptionService` to prevent stripping the `/agent-hub` path from WebSocket connection strings.
  * Added automatic LAN address resolution for remote target nodes when the UI requested WebSocket URL points to `localhost` or `127.0.0.1`, while strictly preserving loopback routing for local development and automated testing environments.

---

## v1.4.1

### Fixed
* **Remote Agent Self-Update & Reverse Proxy URL Protocol**:
  * Fixed an issue where clicking the agent update button in the web UI failed to update remote compute node agents behind reverse proxies or ingress controllers (e.g. Traefik, NGINX).
  * Configured `ForwardedHeadersOptions` with `KnownIPNetworks.Clear()` and `KnownProxies.Clear()` in ASP.NET Core pipelines (`Program.cs` and `ServeCommand.cs`) to properly respect `X-Forwarded-Proto` and `X-Forwarded-Host` from ingress controllers in containerized environments.
  * Corrected download URL synthesis across `AgentHubMiddleware`, `MassAgentUpdateService`, and `AgentManagementEndpoints` to automatically detect HTTPS reverse proxy termination and normalize WebSocket schemes (`wss://` $\to$ `https://`, `ws://` $\to$ `http://`), preventing agents from receiving insecure `http://` URLs that redirected or failed TLS validation.
  * Added agent protocol tracking and acknowledgment for `UPDATE_COMMENCING` and `UPDATE_APPLIED` status messages during in-band binary upgrades.
  * Enhanced Go compute node agent with optional insecure TLS skip (`--insecure`) during binary downloads for homelabs operating with custom or self-signed internal certificates.
  * Hardened AES encryption master key provider fallback to use `/tmp` when `.controlplane` user directory is read-only.
  * Added comprehensive unit tests in `MassAgentUpdateTests` verifying forwarded headers, scheme normalization, and secure download URL generation.

---

## v1.4.0

### Added
* **Mobile-First Responsive Navigation & Ergonomics**:
  * Persistent `<MobileBottomNav />` with bottom thumb-reach navigation for primary tabs (**Hosts**, **Workloads**, **Discovery**, **Workflows**), pending reboot alert beacons, and safe-area insets (`env(safe-area-inset-bottom)`).
  * Slide-up "More" drawer providing fast access to secondary views (**Adapters**, **System & Settings**, **Storage & Runtime**).
  * Viewport-adaptive shell hiding the desktop sidebar and adapting header padding on viewports `<768px`.
  * `useMediaQuery` and `useIsMobile` hooks for responsive layout management.
* **Mobile Inventory & Candidate Card Views**:
  * Added `<HostMobileCardList />` rendering touch-friendly cards with platform badges, IP links, status pills, and action menus.
  * Added responsive mobile card view for discovered candidates in `<DiscoveryView />`.
  * Viewport-conditional unmounting (`isMobile ? <MobileCardList /> : <Table />`) preventing horizontal overflow and DOM collisions.
* **Mobile DAG Workflow Timeline**:
  * Implemented `<MobileDagTimeline />` to degrade complex 2D ReactFlow canvas DAG graphs into an accessible, touch-friendly vertical execution timeline on mobile devices.
* **Touch Primitives & Defensive UI Hardening**:
  * Touch-optimized `<MetricStrip />` with snap-scrolling, minimum 44×44px interactive targets, and defensive guards against `NaN` metrics.
  * Responsive `<TableToolbar />` with fluid full-width search and controls on mobile viewports.
  * Safe-area padding and 44px dismiss controls in `<Sheet />` inspectors and modal dialogs.
* **Frontend Testing & Verification Infrastructure**:
  * Configured Vitest, `@testing-library/react`, `@testing-library/jest-dom`, and `jsdom` with co-located component test suites (`*.test.tsx`).
  * Configured Playwright multi-project responsive test matrix covering Desktop Chrome, Mobile Chrome (`Pixel 7`), and Mobile Safari (`iPhone 14`).
* **Agentic Mobile & Quality Governance**:
  * Updated `AGENTS.md`, `.agents/rules/frontend-react.md`, and `DESIGN_SYSTEM.md` establishing mandatory verification gates (`npm test`, `npm run lint`, `npm run test:e2e`, and `dotnet test`) and mobile-first design invariants for all future coding agents.

---

## v1.3.1

### Added
* **Backend Application Logs UI & System Diagnostics**:
  * Reorganized navigation: renamed **Settings & Security** to **System & Settings** in the primary navigation sidebar.
  * Added segmented sub-navigation in the new System & Settings view:
    * **Backend Logs**: Interactive console and diagnostics viewer.
    * **Security & Tokens**: Authentication mode, active API headers, and Personal Access Tokens management.
    * **Agent Binaries**: Compute node agent binary matrix and GitHub release synchronizer.
    * **Storage & Runtime**: Dual-topology PostgreSQL/SQLite status, process uptime, memory footprint, and host diagnostics.
  * Implemented `SystemLogsView` with:
    * Compact top `<MetricStrip>` showing total buffered logs, errors (with critical alert badge), warnings, information events, and ring buffer capacity.
    * Unified `<TableToolbar>` with live text search, log level filter (All Levels, Information+, Warning+, Errors Only), and category filter.
    * Live tail toggle with real-time polling (2.5s interval) and pulsing status beacon.
    * Auto-scroll toggle, download/export to `.log` file, and safe buffer clear with confirmation dialog.
    * Right-sliding `<Sheet>` inspector drawer displaying full log message, exception stack trace with one-click copy, and raw JSON payload.
  * Implemented high-performance, thread-safe in-memory circular buffer (`SystemLogBuffer`) with capacity of 2,500 entries.
  * Wired `SystemLogProvider` into the ASP.NET Core `ILoggerFactory` pipeline to capture application logs across all subsystems.
  * Added REST endpoints in `SystemEndpoints`: `GET /api/v1/system/logs`, `GET /api/v1/system/logs/stats`, `DELETE /api/v1/system/logs`, and `GET /api/v1/system/info`.
  * Added `QuerySystemLogs` and `ClearSystemLogs` Model Context Protocol (MCP) tools to `ControlPlaneMcpTools` for AI assistant diagnostics.
* **Agent Binary Auto-Sync Engine**:
  * Implemented `IAgentBinarySyncService` and `AgentBinaryBackgroundService` to automatically synchronize static Go agent binaries from GitHub releases at startup and periodically.
  * Added interactive binary distribution management card (`AgentBinariesCard`) with manual sync trigger and force re-download options.

### Fixed
* **Windows Compute Node Agent Service Installation (`install.ps1`)**:
  * Fixed Windows Service failure (`Cannot start service ControlPlaneAgent on computer '.'`) caused by improper backslash escaping in Windows registry `ImagePath`.
  * Added missing `[switch]$Insecure` parameter to both `install-agent.ps1` and `FallbackInstallScript` in `AgentManagementEndpoints.cs`.
  * Enabled automatic SSL certificate validation bypass in PowerShell when `-Insecure` is specified to allow downloading agent binaries from self-signed HTTPS endpoints.
  * Forwarded `--insecure` CLI flag to the Go agent daemon service command line when installed in insecure mode.
  * Packaged `install-agent.ps1` into `/app/scripts/` inside the production Docker image.

---

## v1.3.0

### Added
* **Personal Access Tokens (PAT) & Machine Keys Engine**:
  * Implemented scoped, revocable API tokens (`cp_pat_...`) with SHA-256 cryptographic hashing, prefix tracking, fine-grained RBAC roles (`Admin`, `Operator`, `Viewer`), and custom expiration policies (30d, 90d, 1y, or non-expiring).
  * Dual-topology storage support for both PostgreSQL (`api_tokens` table via EF Core migration) and Standby Runner SQLite.
  * Added `GET /api/v1/tokens`, `POST /api/v1/tokens`, and `DELETE /api/v1/tokens/{id}` REST endpoints.
  * Extended `ApiKeyAuthenticationHandler` and `CompositeAuthenticationHandler` to automatically authenticate PAT tokens via either `X-ControlPlane-Key` header or `Authorization: Bearer cp_pat_...`.
* **Personal Access Tokens UI in Settings**:
  * Added interactive PAT management card in the Settings tab, allowing administrators to generate scoped tokens, view expiration/last-used metadata, and revoke tokens immediately.
  * Added modal displaying newly generated raw tokens with one-click copy and pre-formatted Model Context Protocol (MCP) JSON client configurations for Cursor, Claude Desktop, and Antigravity.
* **Configurable Model Context Protocol (MCP) Server in Helm**:
  * Disabled the embedded MCP server (`/mcp`) by default in `charts/controlplane/values.yaml` (`mcp.enabled: false`).
  * Added configurable Helm values for MCP ingress routing (`mcp.ingress.enabled` and `mcp.ingress.path: /mcp`), allowing administrators to safely expose MCP over custom ingress hosts or keep it internal.
  * Added MCP streaming proxy configuration in both frontend Nginx and `frontend-configmap.yaml` with SSE buffering disabled (`proxy_buffering off`, `proxy_cache off`).
* **Node Agent Insecure TLS Flag**:
  * Added `--insecure` CLI flag and `CONTROLPLANE_INSECURE=true` environment variable to `controlplane-agent` (Go) daemon to bypass TLS verification (`InsecureSkipVerify: true`) when connecting to homelab servers with self-signed certificates.
  * Exposed `--insecure` checkbox in single-node and mass-adoption frontend modals.

### Fixed
* **Agent Adoption Port & Scheme Resolution**:
  * Fixed frontend agent adoption modals (`AdoptNodeModal.tsx` and `MassAdoptHostsModal.tsx`) hardcoding `:5029` and `ws://` in `getInitialHubUrl()`. In cluster mode, ingress operates on port 80/443 without port 5029 exposed; the frontend now dynamically derives the hub URL from `window.location.host` and matching WebSocket protocols (`wss://` / `ws://`).
  * Added `ResolveHubUrl` in backend `NodeAdoptionService` to automatically replace `localhost` or loopback addresses with the backend host or configured `ControlPlane:HubUrl`.
* **Remote Adoption Diagnostic Capture**:
  * Added automatic capture of remote `journalctl -u controlplane-agent -n 15` output upon handshake timeout, outputting the exact daemon failure or TLS refusal directly in adoption step 5.
* **Database Query Portability**:
  * Resolved SQLite `DateTimeOffset` in-memory sorting compatibility in `ApiTokenService` to maintain strict dual-topology invariants across PostgreSQL and Standby SQLite modes.

---

## v1.2.8

### Added
* **Embedded Static Agent Binaries for Node Adoption**: Multi-stage Docker build packaging precompiled static Go node agents (`controlplane-agent-linux-amd64`, `controlplane-agent-linux-arm64`, `controlplane-agent-windows-amd64.exe`) directly into `/app/agent-dist` within the `controlplane-api` image, enabling one-click SSH bootstrap adoption in Kubernetes without missing binary errors.
* **Configurable Agent Distribution Directory**: Added `AGENT_DIST_DIR` environment variable and `ControlPlane:AgentDistDir` configuration support in `NodeAdoptionService` to support custom or volume-mounted binary locations.
* **CiliumNetworkPolicy Support**: Added optional `CiliumNetworkPolicy` resource (`charts/controlplane/templates/cilium-networkpolicy.yaml`) enabled via `networkPolicy.cilium.enabled` (default `false`) to permit ControlPlane API egress to the Kubernetes API server (`kube-apiserver`) in Cilium CNI clusters.
* **Dynamic Frontend OIDC Bootstrap**: Added unauthenticated `GET /api/v1/auth/config` endpoint in the API to serve active auth mode, Zitadel authority, client ID, and role mappings to the React SPA at runtime, eliminating hardcoded build-time URLs.
* **Configurable Custom Role Mapping**: Supported mapping custom IdP roles, groups, or claims (e.g. `homelab-admins`, `devops`, `family`) to ControlPlane canonical roles (`Admin`, `Operator`, `Viewer`) in both backend JWT claims transformation and frontend permissions evaluation.
* **Helm Role Configuration**: Added `zitadel.clientId` and `zitadel.roles` (with `admin`, `operator`, and `viewer` lists) to `values.yaml` and mapped them into `configmap.yaml`.
* **Dynamic Nginx Reverse Proxy Template**: Added `frontend-configmap.yaml` Helm template that dynamically sets Nginx's `upstream api_upstream` to match the exact release-specific API service name (`{{ include "controlplane.fullname" . }}-api`), preventing upstream resolution crashes regardless of the Helm release name.
* **Granular CSP Domain Configuration**: Added `frontend.csp.extraConnectSrc` and `frontend.csp.extraFrameSrc` options in `values.yaml` and `frontend-configmap.yaml` to allow administrators to whitelist additional specific domains while maintaining strict least-privilege security without wildcards.
* **Standalone Container CSP Entrypoint Hook**: Added `/docker-entrypoint.d/40-configure-csp.sh` to dynamically configure Nginx CSP headers from environment variables (`ZITADEL_AUTHORITY`, `CSP_CONNECT_SRC`, `CSP_FRAME_SRC`) in standalone Docker and Docker Compose deployments.
* **Native OCI Helm Registry Support**: Added native OCI registry support in `HelmClient` and `InstallHelmModal` without passing the unsupported `--repo` flag.
* **Identity Provider Display**: Displayed active Zitadel authority URL on the login page when OIDC mode is active.

### Fixed
* **Zitadel Client ID Default Fallback**: Fixed `Zitadel__ClientId` falling back to chart default `"controlplane"` instead of `.Values.zitadel.audience` when `zitadel.clientId` is omitted in `values.yaml`, resolving `Errors.App.NotFound` from Zitadel during OIDC authorization.
* **Frontend Content Security Policy (CSP) OIDC Scoping**: Dynamically scoped `connect-src` and `frame-src` in the frontend Nginx reverse proxy to include `.Values.zitadel.authority`, allowing the React SPA to query OIDC metadata (`/.well-known/openid-configuration`), fetch JWKS, exchange authorization codes, and perform silent token renewal without violating CSP.
* **Database Connection Configuration**: Made explicit `Database__Host`, `Database__Database`, `Database__Username`, and `Database__Port` always take precedence over stale connection strings (e.g. from chart defaults or prior installs) in `DependencyInjection.cs`.
* **ASP.NET Core Environment Configuration Mapping**: Supported both hierarchical colon-delimited (`Database:Host`) and double-underscore (`Database__Host`) configuration keys, ensuring environment variables injected via Kubernetes `ConfigMap` and `Secret` are correctly bound.
* **CloudNativePG Secret Resolution**: Supported external password secrets (e.g. `passwordSecretName`) mounted by CloudNativePG, checking keys `password`, `PASSWORD`, `DB_PASSWORD`, and preventing namespace-local short URI hostnames from breaking cross-namespace DNS.
* **Helm Deployment Rolling Updates**: Added dynamic checksum annotations (`checksum/config` and `checksum/secret`) to `api-deployment.yaml` and `frontend-deployment.yaml` so `helm upgrade` triggers a rolling restart when configuration values change.
* **NetworkPolicy In-Cluster & Egress Rules**: Permitted cross-namespace in-cluster egress (PostgreSQL in `cnpg-services`, Temporal in `temporal`, Kubernetes API) and outbound HTTPS/HTTP (port 443 for Zitadel IdP and OCI registries) in `networkpolicy.yaml`.
* **Temporal Server URL Default**: Defaulted `temporal.serverUrl` to empty string in `values.yaml` so custom `temporal.address` values populate both `Temporal__Address` and `Temporal__ServerUrl`.
* **Database Secret Sanitization**: Updated `charts/controlplane/templates/secret.yaml` to store database password under `Database__Password` instead of generating a hardcoded `ConnectionStrings__ControlPlaneDatabase`, eliminating stale default host references.
* **Migration Target Diagnostics**: Enhanced `InitializeDatabaseAsync` startup logs to explicitly output the resolved target PostgreSQL host and database name (`DataSource/Database`).
* **Frontend Nginx Upstream Resolution**: Fixed frontend Nginx crash (`host not found in upstream "controlplane-api:8080"`) when installing the Helm chart with custom release names (e.g. `homelab-manager`).
* **Default Image Repository References**: Fixed image repository references in default `values.yaml` to point to `ghcr.io/ckchessmaster/controlplane-api` and `ghcr.io/ckchessmaster/controlplane-frontend`.
* **Runtime Config Fallbacks**: Added runtime configuration fallbacks (`localStorage` and `window.__CONTROLPLANE_CONFIG__`) for local development and offline environments.

---

## v1.2.0

### Initial General Availability (GA) Release

ControlPlane v1.2.0 is the foundational release of the resilient homelab orchestration platform. It replaces brittle push-and-wait configuration management (Ansible) and solves the chicken-and-egg upgrade dilemma through a hybrid agent/agentless topology, durable Temporal workflows, unified infrastructure adapters, and built-in Model Context Protocol (MCP) integration.

---

### Highlights & Key Features

#### 1. Dual-Topology Architecture (Cluster & Standby Mode)
* **Cluster Mode**: High-availability Kubernetes deployment powered by ASP.NET Core (.NET 10) and PostgreSQL (CloudNativePG / Bitnami).
* **Standby Takeover Mode**: Single-binary CLI runner (`ControlPlane.Cli`) backed by SQLite that takes over cluster maintenance during physical node and hypervisor upgrades without circular database dependencies.
* **Outbound-Only Go Node Agent**: Lightweight, statically compiled compute node daemon (`controlplane-agent`, <15MB binary, <10MB RSS) with zero listening ports, dialing outbound to ControlPlane over secure WebSockets (`wss://`).

#### 2. Durable Temporal Workflow Orchestration
* **Durable Sagas & DAG Execution**: State-machine-driven update pipelines (`Pending` -> `Running` -> `Verifying` -> `Completed` / `RolledBack`) with automated compensations and approval gates.
* **Dual Temporal Support**: Configurable to run with local containerized Temporal for inner-loop development or external Kubernetes Temporal clusters.
* **Strict Namespace & Queue Isolation**: Default binding to dedicated `homelab-manager` namespace and `homelab-manager-tasks` task queue.
* **Zitadel M2M OAuth2 / OIDC Token Injection**: Proactive in-memory token refresh service injecting Bearer authorization metadata over gRPC to authenticated Temporal clusters.
* **Temporal Health Checks & Diagnostics**: Startup diagnostics and gRPC connectivity health probing via `DescribeNamespaceAsync`.

#### 3. Modular Agentless Infrastructure Adapters
* **Hypervisors (Proxmox VE)**: Node vitals, LXC/QEMU inventory, automated candidate discovery, snapshot management, and OS detection.
* **Firewalls & Routers (OPNsense)**: Real-time firewall status, gateway diagnostics, and candidate discovery across DHCP/ARP tables.
* **Switches & Power (Ubiquiti UniFi)**: Switch port inventory, PoE power cycling for hung smart home bridges and access points.
* **Out-of-Band Hardware BMCs (Dell iDRAC & DMTF Redfish)**: Hardware sensor metrics, temperatures, power actions, chassis indicator LED controls, fan curve telemetry, and next-boot device selection.
* **Smart Home (Home Assistant)**: Instance discovery, integration health checks, backup generation, and supervised core updates.
* **Kubernetes Orchestrator**: Workload inventory (Deployments, StatefulSets, DaemonSets, Pods), rolling restarts, and replica scaling.

#### 4. React 19 Visual Terminal Canvas
* **Modern High-Density UI**: Built with React 19, TypeScript, Vite, Tailwind CSS, and shadcn/ui adhering to homelab design system guidelines (`zinc-950` canvas base, `sky-500` accents).
* **Visual Workflow Canvas**: Interactive node-based DAG visualization and execution tracing powered by `@xyflow/react`.
* **SignalR ANSI Terminal**: Real-time terminal streaming using `xterm.js` and SignalR with monotonic sequence ordering `(job_id, sequence_id, stream_type, log_line, timestamp)`.
* **Zitadel OIDC Authentication**: PKCE authentication with role-based UI component protection (`Viewer`, `Operator`, `Admin`).

#### 5. Embedded Model Context Protocol (MCP) Server
* Built-in streamable HTTP MCP server registered at `/mcp` exposing 30+ infrastructure tools for AI pair programmers and autonomous operations.
* Full audit trail tagging destructive operations (reboots, PoE cycles, BMC power commands) with `InitiatedBy = "AI Agent via MCP"`.

#### 6. Production Helm Chart & Cloud-Native Packaging
* Production-grade Kubernetes Helm chart in `charts/controlplane` with automated OCI distribution to GitHub Container Registry (`ghcr.io/ckingdon/charts/controlplane`).
* Flexible secrets integration supporting CloudNativePG (`passwordSecretName`), external secrets (`existingSecret`), and Zitadel client secrets (`clientSecretName`).
* Nginx and Traefik ingress configurations optimized for long-lived WebSocket and SignalR terminal streaming connections.

---

### Security
* **AES-256-GCM Encryption at Rest**: All sensitive credentials, API tokens, and passwords stored securely via `ISecretEncryptionService` with automatic masking in all API responses.
* **Zero Inbound Ports on Compute Nodes**: Node agents strictly initiate outbound connections with mutual heartbeat keep-alives.
