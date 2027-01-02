# Bug Report: MCP tool invocations return empty / never execute in AgentMesh sessions

- **Date:** 2027-01-02
- **Affected component:** AgentMesh session harness → `homelab-manager` MCP server (`https://manage.local.chriskingdon.com/mcp`, `ControlPlane.McpServer v1.0.0`)
- **Severity:** High (all live-platform workflows via MCP are blocked)
- **Status:** Diagnosed — server-side ruled out; failure is client/harness-side. Secondary repo-hygiene issue found during triage.

## Summary

MCP tool calls issued from an AgentMesh session (`mcp__homelab-manager__*`) do not execute — they come back empty and the intended action never runs. This reproduced across two consecutive sessions (2027-01-01 and 2027-01-02) on the `agentmesh/4890d03b` branch. Direct HTTP probes against the same MCP endpoint with the same session credentials prove the **server and every probed tool are healthy**, so the fault is in the session's tool-invocation path, not in ControlPlane.

A separate issue was found during triage: the PAT committed in the repo's `.agents/mcp_config.json` is dead (HTTP 401), and — because that file is tracked in git — the token must be treated as leaked.

## Symptom

1. Model issues an `mcp__homelab-manager__*` tool call (e.g. `list_hosts`, `get_host_sbom_chunks`, `execute_debug_command`, `query_job_logs`, `trigger_host_sbom_collection`).
2. The call does not execute; the turn continues as if the call returned nothing ("empty"). No error, no result, no audit trail on the ControlPlane side.
3. Tool *discovery* still works: the session lists ~96+ `homelab-manager` tools and `ToolSearch` returns correct schemas, so the MCP connection and `tools/list` are fine — only `tools/call` is broken.

## Evidence (2027-01-02, from inside an affected session)

Raw MCP protocol probes against `https://manage.local.chriskingdon.com/mcp` using the session's own configured key (`…4731`, masked):

| Step | Result |
| --- | --- |
| `initialize` | **200 OK**, `ControlPlane.McpServer 1.0.0`, protocol `2025-03-26` |
| `tools/list` | **200 OK**, 96 tools |
| `tools/call list_hosts` | **200 OK**, real data — 19 hosts (CHLOES-LAPTOP online, agent 1.19.1, …) |
| `tools/call list_hosts {targetType: proxmox_vm}` | **200 OK**, 15 hosts |
| `tools/call list_adapters` | **200 OK**, 5 adapters (Proxmox, K8s, UniFi, OPNsense, …) |
| `tools/call get_security_summary` | **200 OK**, 5,650 open findings |
| `tools/call get_host_details` | **200 OK**, full host record |
| `tools/call get_host_sbom_chunks` | **200 OK**, 8.6 KB telemetry for WIN-TITA-SERVER (run `113c8976-…`, status Complete) |

Meanwhile, in the *same session*, every attempt to invoke the equivalent tool through the harness tool-call path failed to execute (multiple retries across two sessions). Same endpoint, same credential, same tools — protocol-level calls succeed, harness-level calls vanish.

## Root-cause analysis

Three distinct findings, in order of importance:

### 1. PRIMARY — Harness drops MCP `tools/call` (client-side, all tools affected)

- **Blast radius: every tool.** All ~96 `mcp__homelab-manager__*` tools share one invocation path; read-only (`list_hosts`) and write/dispatch (`execute_debug_command`, `trigger_host_sbom_collection`) tools fail identically. Nothing is "working and something is broken" — the whole call path is down while discovery stays up.
- Correlates observed in affected sessions: non-Anthropic session model (`qwen4-ud-iq4_xs` via AgentMesh/PolyStrata), **deferred tool schemas** (tools not in the initial function list; must be loaded via `ToolSearch` before first call), and mid-session model switches / companion-auth 401s (`aip: credential reauthentication required`).
- Most likely suspects for the platform team: (a) deferred-schema tools are advertised to the model but not routable at call time; (b) tool-call routing breaks after a model switch; (c) calls are silently discarded instead of surfacing an error — the silent-empty behavior is itself the worst part, since the model can't distinguish "tool failed" from "tool returned nothing."

### 2. SECONDARY — Revoked PAT committed to the repo (`.agents/mcp_config.json`)

- The tracked file `.agents/mcp_config.json` (introduced in `243ab0f`, last touched in `075a874`) contains `X-ControlPlane-Key: cp_pat_d5de…` (masked).
- That token now gets **401 Unauthorized** on `initialize` and `tools/list` — revoked or rotated. Any client (or agent workflow) using the checked-in config fails on **every** tool with an auth error.
- Because the file is in git history, the token must be considered **leaked** even though it is currently dead: anyone with repo read access can see it, and it was valid at some point.

### 3. NOT A BUG (but still a blocker) — SBOM write gate is default-deny

- `trigger_host_sbom_collection` is additionally gated by `ControlPlane:Mcp:AllowSbomWrites` (default deny). Even after fix #1, the pending SBOM re-collection step will be policy-refused until that flag is enabled. This is by design; call it out so it isn't mistaken for a recurrence of this bug.

## Impact

- All live-platform operations requested via MCP from AgentMesh sessions are blocked: read-only diagnostics (Q1), SBOM chunk inspection/re-collection (Q3), job-log queries, and any dispatch tools.
- No partial degradation: no tool works through the session path, so there is no in-band fallback.
- The dead committed PAT means out-of-band clients using `.agents/mcp_config.json` get 401s that could be misread as "MCP server down" (it is not).

## Suggested fixes

1. **AgentMesh platform (primary):** reproduce with a deferred-schema HTTP MCP server; ensure `ToolSearch`-loaded tools are routable for `tools/call`; ensure model switches don't orphan the MCP connection; surface failed/discarded tool calls as explicit errors instead of empty results.
2. **ControlPlane repo:**
   - Remove the secret from `.agents/mcp_config.json` (replace with a `${ENV_VAR}` reference or a placeholder) and document that the PAT comes from the environment.
   - Treat `cp_pat_d5de…` as leaked: confirm revocation server-side and purge/rotate per the PAT rotation runbook. Consider `git filter-repo` if the token ever had production scope.
   - Add a CI secret-scan gate (gitleaks/trufflehog) so tracked agent-config files can't carry PATs again.
3. **Operational:** when the harness path is fixed, re-run the blocked steps: Q1 diagnostics, `get_host_sbom_chunks` review, Q3 re-collect (after enabling `ControlPlane:Mcp:AllowSbomWrites`).

## Answer to "are any MCP tools working?"

- **Through the session tool-call path: none.** All ~96 tools fail identically (empty/no-op). It is not specific to `execute_debug_command` / SBOM / job-log tools.
- **At the MCP protocol level: the server works for everything probed** (6 tools across read, telemetry, and inventory categories returned correct data on 2027-01-02). The backend needs no fix for this incident.