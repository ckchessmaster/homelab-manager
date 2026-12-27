using ControlPlane.Api.Features.Orchestration;
using Xunit;

namespace ControlPlane.Api.Tests;

/// <summary>
/// Contract tests for the shared package upgrade command builder used by both the Temporal
/// AgentActivities path and the legacy DAG PackageUpgradeStep. Guards the Windows Server
/// 2025 reliability fixes: skip already-downloaded updates, one-by-one installs with
/// per-update ResultCode/HResult logging, and real failure exit codes.
/// </summary>
public class UpgradeCommandBuilderTests
{
    private static string WindowsScript(string? osFamily = "windows")
    {
        var (command, args) = UpgradeCommandBuilder.Build(osFamily);
        Assert.Equal("powershell.exe", command);
        Assert.Equal("-NoProfile", args[0]);
        Assert.Equal("-NonInteractive", args[1]);
        Assert.Equal("-ExecutionPolicy", args[2]);
        Assert.Equal("Bypass", args[3]);
        Assert.Equal("-Command", args[4]);
        return args[^1];
    }

    [Theory]
    [InlineData("windows")]
    [InlineData("Windows")]
    [InlineData("WINDOWS")]
    [InlineData("windows_server_2025")]
    public void Build_WindowsVariants_ReturnPowerShellScript(string osFamily)
    {
        WindowsScript(osFamily);
    }

    [Fact]
    public void Build_Windows_SkipsAlreadyDownloadedUpdates()
    {
        var script = WindowsScript();

        // Only updates that are NOT downloaded are collected for the download phase.
        Assert.Contains("if (-not $u.IsDownloaded) { [void]$toDownload.Add($u) }", script);
        Assert.Contains("already downloaded; skipping download phase", script);
        Assert.Contains("$downloader.Updates = $toDownload", script);

        // The old script blindly re-downloaded everything: $downloader.Updates = $results.Updates
        Assert.DoesNotContain("$downloader.Updates = $results.Updates", script);
    }

    [Fact]
    public void Build_Windows_InstallsOneByOneWithPerUpdateResults()
    {
        var script = WindowsScript();

        // Fresh single-item collection per install => one-by-one execution.
        Assert.Contains("$single = New-Object -ComObject Microsoft.Update.UpdateColl", script);
        Assert.Contains("[void]$single.Add($u)", script);
        Assert.Contains("$installer.Updates = $single", script);
        Assert.Contains("Installing: ", script);

        // Per-update ResultCode + HResult diagnostics.
        Assert.Contains("$uRes = $res.GetUpdateResult(0)", script);
        Assert.Contains("'0x{0:X8}' -f $uRes.HResult", script);
        Assert.Contains("Finished: ", script);
        Assert.Contains("SucceededWithErrors", script);

        // Summary line for the DAG console.
        Assert.Contains("[UPGRADE] Summary: ", script);
        Assert.Contains("RebootRequired=", script);
    }

    [Fact]
    public void Build_Windows_ExitsNonZeroOnFailedDownloadOrInstall()
    {
        var script = WindowsScript();

        // Download phase failure (ResultCode >= 4 => Failed/Aborted) aborts before install.
        Assert.Contains("$downloadResult.ResultCode -ge 4", script);
        // Install phase: per-update and aggregate failures both exit 1 (old script always exited 0).
        Assert.Contains("$code -ge 4", script);
        Assert.Contains("if ($failed -gt 0)", script);
        Assert.Contains("exit 1", script);
        Assert.Contains("$failedItems -join '; '", script);

        // No batch install of the whole results collection.
        Assert.DoesNotContain("$installer.Updates = $results.Updates", script);
    }

    [Fact]
    public void Build_Windows_EnumeratesPendingUpdatesWithProgressMetadata()
    {
        var script = WindowsScript();

        Assert.Contains("IsInstalled=0 and Type='Software' and IsHidden=0", script);
        Assert.Contains("No pending Windows updates found.", script);
        Assert.Contains("MaxDownloadSize", script);
        Assert.Contains("downloaded=", script);
        Assert.Contains("rebootBehavior=", script);
        Assert.Contains("AcceptEula", script);
        Assert.Contains("EulaAccepted", script);
    }

    [Fact]
    public void Build_Windows_IsSingleLineAndWithinCreateProcessLimit()
    {
        var script = WindowsScript();

        // The script is passed through windows.ComposeCommandLine and PowerShell -Command;
        // embedded newlines are a known hazard, and CreateProcess caps command lines at 32,767 chars.
        Assert.DoesNotContain("\n", script);
        Assert.DoesNotContain("\r", script);
        Assert.True(script.Length < 32_767, $"Windows upgrade script is {script.Length} chars; must stay below the 32,767-char CreateProcess limit.");
    }

    [Theory]
    [InlineData("rhel")]
    [InlineData("centos")]
    [InlineData("fedora")]
    [InlineData("RHEL")]
    public void Build_RhelFamilies_UseResilientDnfScript(string osFamily)
    {
        var (command, args) = UpgradeCommandBuilder.Build(osFamily);

        Assert.Equal("sh", command);
        Assert.Equal("-c", args[0]);
        Assert.Contains("dnf upgrade -y --refresh", args[1]);
        Assert.Contains("dnf check", args[1]);
    }

    [Theory]
    [InlineData("ubuntu")]
    [InlineData("debian")]
    [InlineData("")]
    [InlineData(null)]
    public void Build_DebianAndUnknownFamilies_UseResilientAptScript(string? osFamily)
    {
        var (command, args) = UpgradeCommandBuilder.Build(osFamily);

        Assert.Equal("sh", command);
        Assert.Equal("-c", args[0]);
        Assert.Contains("apt-get dist-upgrade -y", args[1]);
        Assert.Contains("DEBIAN_FRONTEND=noninteractive", args[1]);
        Assert.Contains("dpkg --configure -a", args[1]);
    }
}