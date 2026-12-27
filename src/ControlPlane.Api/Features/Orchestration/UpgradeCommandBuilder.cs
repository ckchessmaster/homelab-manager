namespace ControlPlane.Api.Features.Orchestration;

/// <summary>
/// Single source of truth for package upgrade commands shared by both execution paths:
/// the Temporal <c>AgentActivities</c> (detached + legacy) and the DAG <c>PackageUpgradeStep</c>.
/// Keeping one implementation guarantees identical behavior (and identical logs) regardless of
/// which orchestrator dispatched the upgrade.
/// </summary>
public static class UpgradeCommandBuilder
{
    /// <summary>
    /// Builds the (command, args) pair used to upgrade packages on the target host.
    /// </summary>
    public static (string Command, string[] Args) Build(string? rawOsFamily)
    {
        var osFamily = rawOsFamily?.ToLowerInvariant() ?? "";

        if (osFamily.Contains("rhel") || osFamily.Contains("centos") || osFamily.Contains("fedora"))
        {
            return (
                "sh",
                new[]
                {
                    "-c",
                    "dnf upgrade -y --refresh || { STATUS=$?; echo \"[UPGRADE] dnf upgrade returned status $STATUS. Checking system consistency...\"; if dnf check >/dev/null 2>&1; then echo \"[UPGRADE] dnf check passed: package database consistent.\"; exit 0; fi; exit $STATUS; }"
                });
        }

        if (osFamily.Contains("windows"))
        {
            return (
                "powershell.exe",
                new[]
                {
                    "-NoProfile",
                    "-NonInteractive",
                    "-ExecutionPolicy",
                    "Bypass",
                    "-Command",
                    BuildWindowsUpgradeScript()
                });
        }

        // Resilient Debian / Ubuntu noninteractive dist-upgrade with automated remediation and lock timeout
        return (
            "sh",
            new[]
            {
                "-c",
                "export DEBIAN_FRONTEND=noninteractive\n" +
                "export NEEDRESTART_MODE=a\n" +
                "unset NEEDRESTART_SUSPEND\n" +
                "export APT_LISTCHANGES_FRONTEND=none\n" +
                "export UCF_FORCE_CONFOLD=1\n" +
                "apt-get update -o Acquire::Retries=3 -o DPkg::Lock::Timeout=60 || true\n" +
                "apt-get dist-upgrade -y \\\n" +
                "  -o Dpkg::Options::=\"--force-confdef\" \\\n" +
                "  -o Dpkg::Options::=\"--force-confold\" \\\n" +
                "  -o Dpkg::Options::=\"--force-confmiss\" \\\n" +
                "  -o DPkg::Lock::Timeout=60 \\\n" +
                "  -o Acquire::Retries=3 \\\n" +
                "  --fix-missing\n" +
                "STATUS=$?\n" +
                "if [ $STATUS -ne 0 ]; then\n" +
                "  echo \"[UPGRADE] apt-get dist-upgrade returned exit code $STATUS. Attempting auto-remediation (dpkg --configure -a, apt-get install -f)...\"\n" +
                "  dpkg --configure -a --force-confdef --force-confold || true\n" +
                "  apt-get install -f -y -o Dpkg::Options::=\"--force-confdef\" -o Dpkg::Options::=\"--force-confold\" -o DPkg::Lock::Timeout=60 || true\n" +
                "  echo \"[UPGRADE] Resuming package upgrade following auto-remediation...\"\n" +
                "  apt-get dist-upgrade -y \\\n" +
                "    -o Dpkg::Options::=\"--force-confdef\" \\\n" +
                "    -o Dpkg::Options::=\"--force-confold\" \\\n" +
                "    -o Dpkg::Options::=\"--force-confmiss\" \\\n" +
                "    -o DPkg::Lock::Timeout=60 \\\n" +
                "    -o Acquire::Retries=3 \\\n" +
                "    --fix-missing\n" +
                "  STATUS=$?\n" +
                "fi\n" +
                "exit $STATUS"
            });
    }

    /// <summary>
    /// Windows Server update script (single line, safe under windows.ComposeCommandLine and the
    /// 32,767-char CreateProcess limit). Behavior contract:
    /// 1. Searches pending non-hidden software updates; exits 0 when none are pending.
    /// 2. Enumerates every update with size / downloaded / rebootBehavior for live progress logs.
    /// 3. Accepts EULAs and downloads ONLY updates that are not already downloaded
    ///    (WIN-TITA-SERVER had 4 pre-downloaded updates the old script needlessly re-downloaded).
    /// 4. Fails fast (exit 1) when the download phase reports ResultCode >= 4 (Failed/Aborted).
    /// 5. Installs updates ONE BY ONE with per-update ResultCode + HResult logging, so a hung or
    ///    failing cumulative update is visible in the streaming DAG console instead of disappearing
    ///    into one silent batch Install() call.
    /// 6. Exits 1 when any update reports ResultCode >= 4 (the old script always exited 0, masking
    ///    failed installs as successes); otherwise exits 0.
    /// </summary>
    internal static string BuildWindowsUpgradeScript()
    {
        return "$ErrorActionPreference = 'Stop'; " +
            "try { " +
            "  Write-Output '[UPGRADE] Initializing Windows Update session...'; " +
            "  $session = New-Object -ComObject Microsoft.Update.Session; " +
            "  $searcher = $session.CreateUpdateSearcher(); " +
            "  $results = $searcher.Search(\"IsInstalled=0 and Type='Software' and IsHidden=0\"); " +
            "  $total = $results.Updates.Count; " +
            "  if ($total -eq 0) { Write-Output '[UPGRADE] No pending Windows updates found.'; exit 0 }; " +
            "  Write-Output ('[UPGRADE] Found ' + $total + ' pending update(s).'); " +
            "  $updates = @($results.Updates); " +
            "  $toDownload = New-Object -ComObject Microsoft.Update.UpdateColl; " +
            "  $i = 0; " +
            "  foreach ($u in $updates) { " +
            "    $i++; " +
            "    $sizeMB = [math]::Round($u.MaxDownloadSize / 1MB, 1); " +
            "    Write-Output ('[UPGRADE] [' + $i + '/' + $total + '] ' + $u.Title + ' (' + $sizeMB + ' MB, downloaded=' + $u.IsDownloaded + ', rebootBehavior=' + $u.RebootBehavior + ')'); " +
            "    if (-not $u.EulaAccepted) { $u.AcceptEula() }; " +
            "    if (-not $u.IsDownloaded) { [void]$toDownload.Add($u) } " +
            "  }; " +
            "  if ($toDownload.Count -eq 0) { " +
            "    Write-Output ('[UPGRADE] All ' + $total + ' update(s) are already downloaded; skipping download phase.') " +
            "  } else { " +
            "    Write-Output ('[UPGRADE] Downloading ' + $toDownload.Count + ' update(s)...'); " +
            "    $downloader = $session.CreateUpdateDownloader(); " +
            "    $downloader.Updates = $toDownload; " +
            "    $downloadResult = $downloader.Download(); " +
            "    Write-Output ('[UPGRADE] Download finished with ResultCode=' + $downloadResult.ResultCode); " +
            "    if ($downloadResult.ResultCode -ge 4) { [Console]::Error.WriteLine('[UPGRADE] Error: Download phase failed with ResultCode=' + $downloadResult.ResultCode); exit 1 } " +
            "  }; " +
            "  $installer = $session.CreateUpdateInstaller(); " +
            "  $succeeded = 0; $warned = 0; $failed = 0; $rebootRequired = $false; $failedItems = @(); " +
            "  $i = 0; " +
            "  foreach ($u in $updates) { " +
            "    $i++; " +
            "    $single = New-Object -ComObject Microsoft.Update.UpdateColl; " +
            "    [void]$single.Add($u); " +
            "    $sizeMB = [math]::Round($u.MaxDownloadSize / 1MB, 1); " +
            "    Write-Output ('[UPGRADE] [' + $i + '/' + $total + '] Installing: ' + $u.Title + ' (' + $sizeMB + ' MB)...'); " +
            "    $installer.Updates = $single; " +
            "    $res = $installer.Install(); " +
            "    $uRes = $res.GetUpdateResult(0); " +
            "    $code = $uRes.ResultCode; " +
            "    if ($code -eq 2) { $label = 'Succeeded' } elseif ($code -eq 3) { $label = 'SucceededWithErrors' } elseif ($code -eq 4) { $label = 'Failed' } elseif ($code -eq 5) { $label = 'Aborted' } else { $label = 'Unknown' }; " +
            "    $hr = '0x{0:X8}' -f $uRes.HResult; " +
            "    Write-Output ('[UPGRADE] [' + $i + '/' + $total + '] Finished: ' + $u.Title + ' -> ResultCode=' + $code + ' (' + $label + ') HResult=' + $hr + ' RebootRequired=' + $res.RebootRequired); " +
            "    if ($code -eq 2) { $succeeded++ } " +
            "    elseif ($code -eq 3) { $warned++; Write-Output ('[UPGRADE] Warning: ' + $u.Title + ' installed with errors (ResultCode=3, HResult=' + $hr + ').') } " +
            "    elseif ($code -ge 4) { $failed++; $failedItems += ($u.Title + ' (ResultCode=' + $code + ', HResult=' + $hr + ')'); [Console]::Error.WriteLine('[UPGRADE] Error: ' + $u.Title + ' failed to install (ResultCode=' + $code + ', HResult=' + $hr + ').') } " +
            "    if ($res.RebootRequired) { $rebootRequired = $true } " +
            "  }; " +
            "  Write-Output ('[UPGRADE] Summary: ' + $succeeded + '/' + $total + ' succeeded, ' + $warned + ' with errors, ' + $failed + ' failed. RebootRequired=' + $rebootRequired + '.'); " +
            "  if ($rebootRequired) { Write-Output '[UPGRADE] Reboot is required by one or more updates.' }; " +
            "  if ($failed -gt 0) { [Console]::Error.WriteLine('[UPGRADE] Error: ' + $failed + ' update(s) failed: ' + ($failedItems -join '; ')); exit 1 }; " +
            "  exit 0 " +
            "} catch { " +
            "  Write-Error $_.Exception.Message; " +
            "  exit 1 " +
            "}";
    }
}