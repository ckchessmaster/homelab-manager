# Model Context Protocol (MCP) Server

ControlPlane includes a built-in Model Context Protocol (MCP) server that enables AI pair programmers (like Antigravity) to query live logs, inspect managed hosts, trigger upgrade jobs, and interact directly with the ControlPlane orchestration plane.

---

## 1. Enabling the MCP Server

To prevent unintended exposure in production environments, the MCP server is guarded by an environment parameter:

* **Environment Variable:** `ENABLE_MCP_SERVER=true`
* **Aspire AppHost Parameter:** `enable-mcp-server=true`

### In Development (Aspire AppHost)
In `src/Aspire/ControlPlane.AppHost/AppHost.cs`, the parameter is enabled by default:
```csharp
var enableMcpServer = builder.AddParameter("enable-mcp-server", "true");
api.WithEnvironment("ENABLE_MCP_SERVER", enableMcpServer);
```

### In Production / Standalone
Set the environment variable when launching `ControlPlane.Api`:
```bash
ENABLE_MCP_SERVER=false dotnet run --project src/ControlPlane.Api
```
When disabled (`false` or unset), all MCP server services, endpoints, and tool handlers are omitted from the ASP.NET Core service container and request pipeline.

---

## 2. Server Transport & Endpoint

* **Transport:** Streamable HTTP (JSON-RPC over HTTP with SSE streaming support)
* **Endpoint URL:** `http://localhost:5029/mcp`
* **Authentication:** Matches standard ControlPlane API credentials or local dev bypass.

---

## 3. Client Configuration

### Antigravity IDE Integration
The workspace is pre-configured via `.agents/mcp_config.json`:
```json
{
  "mcpServers": {
    "controlplane": {
      "serverUrl": "http://localhost:5029/mcp"
    }
  }
}
```

### Other MCP Clients (e.g. Claude Desktop, Cursor)
```json
{
  "mcpServers": {
    "controlplane": {
      "serverUrl": "http://localhost:5029/mcp"
    }
  }
}
```

---

## 4. Available MCP Tools

### Host Management & Discovery
| Tool Name | Category | Description |
| :--- | :--- | :--- |
| `list_hosts` | Inventory | Lists managed hosts with IP address, agent state (online, installed, pending reboot, updates count). |
| `get_host_details` | Inventory | Returns comprehensive host details, active jobs, Proxmox VM/node, and iDRAC targets. |
| `scan_discovery` | Discovery | Scans infrastructure (Proxmox VE, Kubernetes, UniFi, OPNsense) for unmanaged compute candidates. |
| `import_candidate_host` | Discovery | Imports a discovered candidate host into managed inventory with DNS/IP resolution. |

### Jobs, Logs & Shell Execution
| Tool Name | Category | Description |
| :--- | :--- | :--- |
| `list_pipelines` | Orchestration | Lists all modular upgrade and maintenance pipeline profiles in the catalog. |
| `trigger_upgrade_job` | Orchestration | Starts an upgrade workflow on a target host using a selected pipeline profile. |
| `list_jobs` | Jobs | Lists recent update jobs across the fleet with optional status or target host filtering. |
| `get_job` | Jobs | Retrieves current state, active step, failure reason, and execution timing for an update job. |
| `query_job_logs` | Logs | Queries sequence-ordered console logs (stdout, stderr, system) for an update or debug job with pagination (`fromSequenceId`, `limit`). |
| `execute_debug_command` | Debug | Dispatches an ad-hoc shell command (e.g. `uptime`, `df -h`) to an online agent and streams output. |

### Infrastructure Adapters & Network (Phase 5)
| Tool Name | Category | Description |
| :--- | :--- | :--- |
| `list_adapters` | Adapters | Summarizes configured adapters across Proxmox, Kubernetes, UniFi, OPNsense, and iDRAC with instance counts and health. |
| `test_adapter_connection` | Adapters | Tests connectivity to a specific adapter instance and returns latency, detected version, and node count. |
| `list_unifi_devices` | Network | Lists UniFi network devices (switches, APs, gateways) with port PoE status and power consumption. |
| `power_cycle_unifi_port` | Network | Power-cycles a PoE port on a UniFi switch to reboot a connected device (camera, AP, Pi). |
| `get_opnsense_status` | Firewall | Queries OPNsense firewall gateway status, WAN/LAN health, firmware version, and active DHCP leases. |

### Kubernetes Workloads (Phase 5)
| Tool Name | Category | Description |
| :--- | :--- | :--- |
| `list_workloads` | Workloads | Queries aggregated Kubernetes workloads (Deployments, StatefulSets, DaemonSets) across clusters with replica counts. |
| `restart_workload` | Workloads | Triggers a rolling rollout restart of a Kubernetes deployment. |
| `scale_workload` | Workloads | Adjusts the desired replica count for a Kubernetes deployment. |
| `list_helm_releases` | Helm | Queries deployed Helm releases in a Kubernetes cluster with revision, chart version, and health status. |
| `get_helm_catalog` | Helm | Returns the curated catalog of pre-configured homelab charts (Ingress, cert-manager, Longhorn, Pi-hole, etc.). |
| `install_helm_chart` | Helm | Deploys or upgrades a Helm chart onto a target cluster with optional repository URL and values YAML. |
| `uninstall_helm_release` | Helm | Uninstalls and removes a deployed Helm release from a target cluster namespace. |

### Hardware & BMC Management (Out-of-Band Redfish & In-Band Host IPMI)
| Tool Name | Category | Description |
| :--- | :--- | :--- |
| `get_hardware_sensors` | BMC / Hardware | Queries Dell iDRAC / DMTF Redfish power state, temperature sensors, and fan telemetry via direct BMC IP or in-band host agent IPMI (`hostId`). |
| `execute_hardware_power_action` | BMC / Hardware | Dispatches hardware power actions (`On`, `GracefulShutdown`, `ForceRestart`, `PowerCycle`, `ForceOff`) via out-of-band BMC or in-band baremetal host agent (`hostId`). |

### Proxmox VE Guest Power Management
Requires `Operator`. All power actions are audited with `InitiatedBy = "AI Agent via MCP"`. Physical Proxmox hypervisor nodes are out of scope — use the BMC hardware power tools above for their hardware power.

| Tool Name | Category | Description |
| :--- | :--- | :--- |
| `execute_proxmox_power_action` | Proxmox (Operator) | Dispatches a power lifecycle action to a managed Proxmox VE guest (QEMU VM or LXC container): `start` an offline guest, `shutdown` (graceful ACPI), `reboot` (graceful), `stop` (force power off), or `reset` (hard reset — QEMU VMs only; rejected for LXC). Returns the accepted Proxmox task `upid` (with `node`, `vmid`, `vmType`) for polling via `GET /api/v1/hosts/{id}/proxmox/tasks/{upid}`; upstream state conflicts (`already running`, `is locked`) and failures surface as `notfound`/`badrequest`/`conflict`/`upstreamerror` error codes. |

### Security Audit & Vulnerability Management
| Tool Name | Category | Description |
| :--- | :--- | :--- |
| `get_security_summary` | Security | Returns open Critical/High/Medium/Low vulnerability counts, CISA KEV-listed count, internet-facing count, Kubernetes misconfiguration count, rule-suppressed count, affected assets, fix-available counts, newly detected findings, and the latest scan run status. |
| `list_vulnerabilities` | Security | Lists security findings (vulnerabilities and Kubernetes misconfigurations) with filters for asset type (`host`, `workload`, `helm_release`, `appliance`), severity, status (`Open`, `Resolved`, `Ignored`), finding type (`vulnerability`/`misconfiguration`), exact `cveId` (case-insensitive), KEV-only, internet-facing-only, search, and fix availability. Findings carry enrichment fields (`isKev`, `epssScore`, `riskScore`, `cvssSource`, `isInternetFacing`, `exposedHostnames`) and sort KEV-first, then composite risk score, then severity. |
| `trigger_security_scan` | Security | Triggers an on-demand security audit scan across hosts, Kubernetes workloads/images, Helm releases, and OPNsense appliances (`scope`: `all`, `hosts`, `kubernetes`, `appliances`, `sbom`, `misconfigs`). |
| `update_vulnerability_status` | Security | Updates a security finding's lifecycle status (`Ignored` with an optional recorded `reason`, `Resolved`, or `Open`) for triage and snoozing. |

### Host SBOM Chunks, Auth Health & Fast OS Inventory (Chunked SBOM v1)
Read tools require `Viewer` and the dedicated write gates default to **deny**: `trigger_host_sbom_collection` additionally requires `Operator` **and** `ControlPlane:Mcp:AllowSbomWrites=true`; `rotate_host_auth_token` additionally requires `Admin` **and** `ControlPlane:Mcp:AllowHostAuthWrites=true`. All write actions are audited with `InitiatedBy = "AI Agent via MCP"`.

| Tool Name | Category | Description |
| :--- | :--- | :--- |
| `get_host_sbom_chunks` | Security (read) | Per-chunk telemetry for a host's chunked syft SBOM collection (`hostId`/`hostname`, optional `runId`, `includeWarnings`): overall rollup (`Completed`/`Partial`/`Failed`), and every chunk's root path, status, duration, compressed/uncompressed bytes, component count, skipped paths (reparse points/junctions/broken symlinks/OneDrive placeholders), bounded warning samples (e.g. `Access is denied`), and error summaries — no silent coverage drops. |
| `get_host_auth_health` | Security (read) | WS vs. HTTP agent auth-mode telemetry (unified Option A auth): per-host `wsAuthMode`/`httpAuthMode` (`HostToken`, `ApiKey`, `HostGuidLegacy`, `Bypass`, `Rejected`), `authMismatchDetected` (legacy GUID WebSocket + HTTP 401 uploads), token prefix hint, last upload status/error, and remediation guidance. **Never** returns token hashes or raw tokens. Omit `hostId`/`hostname` for a fleet summary; `onlyMismatched` filters. |
| `get_host_os_inventory` | Security (read) | Tier 1 fast native OS installed-software inventory (Windows Registry + winget, Linux `dpkg`/`rpm`/`apk`): `lastInventoryAt`, sources, package count, OS distro/version, staleness (>24h), warnings, and an optional filtered/paginated package list (`search`, `source`, `limit`, `includePackages`). |
| `trigger_host_sbom_collection` | Security (gated write) | Dispatches an agent-side chunked SBOM collection for one host with optional `roots[]`, `chunkIds[]` (targeted retries), `perChunkTimeoutMinutes` (`0` = unlimited, uncapped), `chunkConcurrency`, `splitUserDirs`, and `includeTier1Inventory`. Requires a live agent WebSocket session. Audited as `AI Agent via MCP`; gated by `ControlPlane:Mcp:AllowSbomWrites` (default `false`). |
| `rotate_host_auth_token` | Security (gated write, Admin) | Mints a fresh per-host scoped agent token (`cpat_...`). **The raw token is NEVER returned over MCP** — only the non-secret `tokenPrefix`, `issuedAt`, and remediation steps pointing at the authenticated Admin UI rotation modal or server-side SSH/WinRM re-adoption. Audited as `AI Agent via MCP`; gated by `ControlPlane:Mcp:AllowHostAuthWrites` (default `false`). |

### Multi-Host Remediation Script Execution (v1)
Read tools (`list_script_runs`, `get_script_run`, `get_cve_affected_hosts`) require `Viewer`. The gated-write tools (`stage_script_run`, `cancel_script_run`, `retry_failed_script_hosts`) require `Operator` **and** `ControlPlane:Mcp:AllowRemediationScriptWrites=true` (default `false` — default-deny). All write actions are audited with `InitiatedBy = "AI Agent via MCP"`.

**Approval contract (never bypassable):** `stage_script_run` persists an immutable `PendingApproval` run — exact script body, normalized SHA-256 digest, `osType`/`shell`, resolved host snapshot, and rollout policy. Nothing executes until a human approves the run (UI or `POST /api/v1/security/remediations/{runId}/approve`) presenting the **exact** `scriptSha256` (mismatch fails closed with 409). Approval requires `Admin` when `runElevated = true`, otherwise `Operator`. **Service identity:** v1 executes every script under the `controlplane-agent` service account (`LocalSystem` on Windows / `root` on Linux); `runElevated = false` does *not* drop OS privileges in v1 (sandboxing deferred to v2) — the UI approval modal and MCP responses state this explicitly.

**Execution safety:** canary-first staged rollout (explicit `canaryHostId` or deterministic first healthy host), `maxConcurrency` waves, `stopOnFailureThreshold`, per-host DB leases (`REMEDIATION_HOST:{hostId}`), pre-dispatch `AuthFailed`/`Offline`/OS-mismatch checks (a revoked host is never downgraded to legacy GUID auth), in-flight process-tree cancellation via `CANCEL_COMMAND`, agent-side timeout watchdog, and optional post-run SBOM re-scans (`triggerPostScan`) on hosts exiting 0.

**Logs:** a bounded UTF-8-safe 64 KiB preview (16 KiB head + 48 KiB tail, truncation flags + exact total byte counts) is stored in PostgreSQL for fast inspection; the gzipped FULL logs are archived by the agent to SeaweedFS (S3-compatible, `ControlPlane:RemediationLogs`) or the local disk PVC fallback and downloadable per host/stream.

**Secret & Defender hygiene:** staged script bodies are scanned for obvious inline-secret patterns (`Bearer `, PEM private-key blocks, `Password=`, `cpat_`, `AKIA`) and returned as non-blocking `secretWarnings` (matches are never echoed); scripts must never embed credentials. On Windows hosts, keep the agent temp/job directory excluded from Microsoft Defender real-time scans per the existing host auth-health guidance (`defenderTempExclusionStatus`) — Defender itself always stays enabled.

| Tool Name | Category | Description |
| :--- | :--- | :--- |
| `list_script_runs` | Remediation (read) | Lists remediation script runs with `status`, `osType`, `hostId`, `cveId`, and `findingId` filters plus pagination; returns per-run host status counts, digest, rollout policy, creator, and the fleet-wide pending-approval count. |
| `get_script_run` | Remediation (read) | Full run detail: immutable script body, SHA-256 digest, rollout policy, linked CVE/finding ids, audit actors, and per-host rows (status, exit code, duration, bounded stdout/stderr previews with truncation flags + total bytes, full-log archive state + download URLs, post-scan run id). |
| `get_cve_affected_hosts` | Remediation (read) | Resolves a CVE to its deduplicated affected hosts (host assets only) grouped by normalized OS (`windows`/`linux`) with agent online/auth-health signals and per-package findings — the direct input for staging a remediation run. |
| `stage_script_run` | Remediation (gated write) | Stages a `PendingApproval` run (targets from `hostIds`/`findingIds`/`cveIds` or all hosts matching `osType`; mixed-OS sets rejected). Returns the run id, digest, resolved hosts, secret warnings, and the approval notice — **never executes directly**. Gated by `ControlPlane:Mcp:AllowRemediationScriptWrites` (default `false`). |
| `cancel_script_run` | Remediation (gated write) | Cancels a `PendingApproval`/`Approved`/`Running` run: pending hosts converge to `Cancelled` and every running host receives a `CANCEL_COMMAND` that kills its full process tree on the node. Optional `reason` is recorded. |
| `retry_failed_script_hosts` | Remediation (gated write) | Stages a new `PendingApproval` child run (`parentRunId` linked) targeting only the `Failed`/`TimedOut`/`Offline`/`AuthFailed` hosts of an existing run. The child requires fresh human approval. |

### Identity & SSO (Authentik)
Read/audit tools require `Viewer`; `authentik_sync_now` requires `Operator`. The two gated-write tools additionally require `Operator` **and** `ControlPlane:Mcp:AllowAuthentikWrites=true` (separate from `AllowCloudflareWrites`, default `false`). All write actions are audited with `InitiatedBy = "AI Agent via MCP"`.

| Tool Name | Category | Description |
| :--- | :--- | :--- |
| `authentik_list_apps` | Identity | Lists cached Authentik applications with provider type, launch URL, bound groups, and protected-app flag. |
| `authentik_list_providers` | Identity | Lists cached OAuth2/OIDC providers with client ID, client type, redirect URIs, signing key, and bound app. |
| `authentik_get_health_status` | Identity | Returns outpost health, signing cert expiry warnings, failed-login spike metrics, last sync status, and drift finding count. |
| `authentik_get_drift_audit` | Identity | Returns Authentik findings from the unified `network_drift_findings` table (cert expiry, failed-login spike, redirect URI hygiene, orphaned OIDC apps). |
| `authentik_list_groups` | Identity | Lists Authentik groups available for OIDC policy/group bindings (live read-only API call). |
| `authentik_sync_now` | Identity | Triggers an immediate read-only sync snapshot and refreshes cross-layer drift findings. |
| `authentik_create_oidc_app` | Identity (gated write) | Atomically creates an OAuth2/OIDC Provider + Application + Group Binding(s). The raw `client_secret` is **never** returned over MCP: confidential clients get a `client_id` plus Authentik UI handoff instructions, and public (PKCE) clients have no secret. |
| `authentik_update_oidc_redirect_uris` | Identity (gated write) | Full-replaces redirect URIs on an OAuth2/OIDC provider after strict HTTPS validation. Protected apps require an explicit `confirmProtectedApp=true` acknowledgment to prevent self-lockout. |

---

## 5. AI Agent Operational Guidelines & Best Practices

1. **Investigation Before Mutation:**
   * Always inspect current system or host state before triggering destructive actions.
   * Check `get_host_details` and verify that the target agent `isOnline: true` before executing commands or upgrade jobs.
2. **Safe Staged Operations:**
   * When modifying Kubernetes workloads or rebooting nodes, verify workload health first via `list_workloads`.
   * For hardware power cycling, verify sensor health via `get_hardware_sensors` first.
3. **Monotonic Sequence Log Tracking:**
   * After launching a job (`trigger_upgrade_job` or `execute_debug_command`), track execution by polling `query_job_logs` with `fromSequenceId` set to the last received sequence number to avoid duplicate processing.
4. **Remediation Scripts Require Human Approval:**
   * `stage_script_run` only creates a `PendingApproval` run — it never executes anything. Resolve targets with `get_cve_affected_hosts`, stage with canary-first rollout, then hand the run id + SHA-256 digest to a human operator for approval (`Admin` when `runElevated`). Track progress with `list_script_runs`/`get_script_run` and stop damaged rollouts with `cancel_script_run`.
5. **Audit Trail:**
   * All actions dispatched via MCP tools are recorded in `update_jobs` with `InitiatedBy = "AI Agent via MCP"`.

