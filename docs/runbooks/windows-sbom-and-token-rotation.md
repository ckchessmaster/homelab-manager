# Runbook: Windows Chunked SBOM Collection & Per-Host Token Rotation

This runbook covers the operational procedures introduced by **Chunked Cross-Platform
SBOM Collection & Fast OS Inventory v1**: the opt-in Microsoft Defender temp-dir
exclusion, per-host scoped token rotation/re-adoption, and the fleet rollout
checklist for the three affected Windows hosts.

---

## 1. Security Ground Rules

- **Windows Defender real-time protection stays ENABLED at all times.** Nothing in
  the ControlPlane agent or installer ever disables Defender at runtime. The only
  supported modification is an **opt-in exclusion** scoped strictly to the dedicated
  agent/syft temp working directory.
- **Raw tokens are secrets.** A per-host token (`cpat_...`) is shown exactly once
  (Admin UI rotation modal or the one-time `POST /auth-token/rotate` response with
  `Cache-Control: no-store`). It is stored only as a SHA-256 hash. Never paste a raw
  token into chat transcripts, issues, or MCP sessions — the MCP
  `rotate_host_auth_token` tool deliberately never returns it.
- **Legacy GUID-only WebSocket sessions are a migration crutch.** They keep hosts
  visible but their HTTP uploads 401 once an `ApiKey` or per-host token is
  configured. The UI flags these hosts with an amber **Auth Mismatch (401)** badge.

---

## 2. Opt-in Defender Exclusion (temp dir ONLY)

The chunked syft collector runs from a dedicated scratch directory:

- Windows: `%ProgramData%\ControlPlaneAgent\tmp`
- Linux: `/var/lib/controlplane-agent/tmp`

Excluding that directory from Defender scans speeds up syft I/O on busy Windows
hosts. This is **strictly opt-in**:

### Via the installer (preferred)

```powershell
# Re-run the agent installer with the explicit switch:
.\install-agent.ps1 -ExcludeTempDirFromDefender
```

The installer creates `%ProgramData%\ControlPlaneAgent\tmp` with restrictive ACLs
(SYSTEM + Administrators only) and runs:

```powershell
Add-MpPreference -ExclusionPath "$env:ProgramData\ControlPlaneAgent\tmp"
```

It then logs that Defender real-time protection remains **enabled** and only the
temp working directory was excluded.

### Manual equivalent (documented snippet)

```powershell
# Inspect current exclusions (read-only):
Get-MpPreference | Select-Object -ExpandProperty ExclusionPath

# Confirm real-time protection is ON (must stay True):
Get-MpComputerStatus | Select-Object RealTimeProtectionEnabled

# Opt-in exclusion — ONLY the dedicated agent temp dir, nothing else:
New-Item -ItemType Directory -Force -Path "$env:ProgramData\ControlPlaneAgent\tmp" | Out-Null
icacls "$env:ProgramData\ControlPlaneAgent\tmp" /inheritance:r /grant "SYSTEM:(OI)(CI)F" "Administrators:(OI)(CI)F"
Add-MpPreference -ExclusionPath "$env:ProgramData\ControlPlaneAgent\tmp"
```

The agent reports the exclusion state as **read-only telemetry**
(`DefenderTempExclusionStatus`: `Present` | `Absent` | `Unknown` | `NotApplicable`)
in chunk uploads; the UI and `get_host_sbom_chunks` surface it as a badge. The
agent binary NEVER calls `Add-MpPreference`.

---

## 3. Per-Host Token Rotation & Re-Adoption

### Diagnose

1. UI → **Host SBOMs** (or Agents): look for the amber **Auth Mismatch (401)** badge,
   or query `GET /api/v1/agents/auth-health` / MCP `get_host_auth_health` with
   `onlyMismatched=true`.
2. A mismatched host shows `wsAuthMode: HostGuidLegacy`, `httpAuthMode: Rejected`
   (or `HostGuidLegacy` + 401), `lastHttpUploadStatus: 401`, and a `remediation` string.

### Rotate (one-time token)

1. UI → host row → **Auth / Rotate Token** (Admin only) → `HostAuthRotationDialog`.
2. Check **revoke previous token** (default) → **Generate New Per-Host Token**.
3. Copy the one-time Windows/Linux re-enroll command from the dialog **immediately**
   (it is cleared from component state when the dialog closes).
4. Run the command on the host (updates the service `--token` and restarts the agent).
5. The agent reconnects over WS with `HostToken` auth and its next HTTP upload
   returns 200; the mismatch badge clears.

Equivalent REST calls (Admin):

```
POST /api/v1/hosts/{hostId}/auth-token/rotate   body: { "revokeExisting": true }  → 201 (one-time token)
POST /api/v1/hosts/{hostId}/auth-token/revoke
POST /api/v1/hosts/{hostId}/re-adopt            body: <AdoptNodeRequest with SSH/WinRM creds>
```

### Re-adopt remotely (SSH/WinRM)

`POST /api/v1/hosts/{hostId}/re-adopt` (or the **Re-adopt Host Now** button in the
rotation dialog) runs `NodeAdoptionService`, which mints a **fresh** per-host token
and injects it directly into the remote service definition
(`sc.exe config binPath=` on Windows, systemd `ExecStart` on Linux). Provide the
SSH/WinRM credentials in the request body; they are never stored.

### Newly adopted hosts

Adoption now defaults to a freshly minted per-host scoped token instead of
embedding the shared master `ApiKey` into every node's service command line
(falls back to `ApiKey ?? hostId` only if token issuance fails).

---

## 4. Fleet Rollout Checklist

### WIN-TITA-SERVER (currently v1.17.16 — the 401 host)

1. [ ] Confirm the mismatch is flagged: `get_host_auth_health` → `authMismatchDetected: true`,
       `lastHttpUploadStatus: 401`, `wsAuthMode: HostGuidLegacy`.
2. [ ] Rotate to a per-host token (UI dialog) or re-adopt over WinRM/SSH with the new agent binary.
3. [ ] Upgrade the agent to the release containing chunked collection.
4. [ ] Run Tier 1 inventory (should complete in seconds via Registry + winget).
5. [ ] Run Tier 2 chunked SBOM → confirm `HTTP 200`, `authMode: HostToken`,
       `authMismatchDetected: false`, and chunk telemetry in `get_host_sbom_chunks`
       shows `Completed`/`Partial` per chunk.

### CHRIS-DESKTOP (currently v1.17.18 — the 1h-timeout / reparse-point host)

1. [ ] Upgrade the agent (optionally test `-ExcludeTempDirFromDefender`; verify
       `Get-MpComputerStatus RealTimeProtectionEnabled` stays `True`).
2. [ ] Verify Tier 1 Registry + winget inventory completes in seconds.
3. [ ] Verify Tier 2 chunked syft completes per chunk (no monolithic 1h hang):
       `/c/System.sav` reparse loops and `.antigravitycli` broken symlinks appear
       cleanly in `sampleWarnings` / `skippedPathsCount` WITHOUT aborting sibling
       chunks, and the merged CycloneDX SBOM upserts deterministically.

### CHLOES-LAPTOP (currently v1.17.16 — the `.config` Access-is-denied host)

1. [ ] Upgrade the agent; verify the syft subprocess runs at
       `BELOW_NORMAL_PRIORITY_CLASS` (check Task Manager / `Get-Process`).
2. [ ] Confirm `.config` `Access is denied` is logged as a bounded chunk warning
       (`warningCount`, `sampleWarnings`) while sibling chunks succeed and merge.

### Linux regression smoke test

1. [ ] Upgrade one Linux host (e.g. `kube-host-02`).
2. [ ] Verify dynamic `/proc/mounts` excludes remain active inside chunked mode.
3. [ ] Verify Tier 1 `dpkg`/`rpm` (and `apk` where present) populates
       `host_os_inventory` (UI → Inventory drawer, or `get_host_os_inventory`).
4. [ ] Verify the central `trivy sbom` scan succeeds with zero regressions to
       PR #36 (liveness heartbeat) / PR #41 (EmptyDir sizing, scan lease recovery,
       Windows `rearmsRemaining`).

---

## 5. Timeout & Concurrency Knobs (Settings → Security Audit)

| Setting | Default | Semantics |
| :--- | :--- | :--- |
| `sbomScanTimeoutMinutes` | 15 | Per-chunk syft budget. `0` = **unlimited** (no wall-clock deadline; the 60s dispatcher heartbeat + `StaleRunTimeoutMinutes` reaper remain the dead-pod detector). Any integer `>= 1` — **no upper cap**. Negative → HTTP 400. |
| `sbomMaxConcurrentCollections` | 4 | Fleet-wide simultaneous collections (min 1, resizable without restart). |
| `sbomPerHostChunkConcurrency` | 1 | Chunks one host scans in parallel (min 1). |
| `sbomSplitUserDirs` | false | Split `C:\Users\*` into per-user chunks. |

Because the timeout is uncapped, **do not** reason about the reaper in terms of the
scan timeout: live collections always heartbeat `LastSbomCollectAttemptAt` every
60s, and orphans are reaped within `max(5, StaleRunTimeoutMinutes)`.