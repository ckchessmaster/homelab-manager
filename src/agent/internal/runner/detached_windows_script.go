package runner

import (
	"fmt"
	"strings"
)

// psSingleQuote wraps s in PowerShell single quotes, doubling any embedded single quotes.
func psSingleQuote(s string) string {
	return "'" + strings.ReplaceAll(s, "'", "''") + "'"
}

// buildWindowsWrapperScript renders the run.ps1 wrapper used by launchDetached on Windows.
// escapedArgs must already be composed via windows.ComposeCommandLine (kept in the
// windows-only file so this builder stays testable on every platform via go test ./...).
//
// The output log FileStream is opened with an explicit 1-byte buffer: .NET's default
// 4096-byte buffer (used by [System.IO.File]::Open) withholds short progress lines until
// process exit, which made long-running Windows upgrades (e.g. ~57 minute cumulative
// updates) look hung in the streaming DAG console. With bufferSize=1 every chunk copied
// from the child process hits the OS file handle immediately and is tailable in real time.
func buildWindowsWrapperScript(jobDir, command string, escapedArgs string) string {
	var b strings.Builder
	b.WriteString("$ErrorActionPreference = 'Stop'\n")
	b.WriteString("$jobDir = " + psSingleQuote(jobDir) + "\n")
	b.WriteString("$pidTmp = Join-Path $jobDir 'pid.tmp'\n")
	b.WriteString("$pidFile = Join-Path $jobDir 'pid'\n")
	b.WriteString("Set-Content -Path $pidTmp -Value $PID -Encoding Ascii\n")
	b.WriteString("Move-Item -Path $pidTmp -Destination $pidFile -Force\n")
	b.WriteString("$outLog = Join-Path $jobDir 'output.log'\n")
	b.WriteString("$fs = New-Object System.IO.FileStream($outLog, [System.IO.FileMode]::Append, [System.IO.FileAccess]::Write, [System.IO.FileShare]::ReadWrite, 1)\n")
	b.WriteString("$syncFs = [System.IO.Stream]::Synchronized($fs)\n")
	b.WriteString("$exitCode = 1\n")
	b.WriteString("try {\n")
	b.WriteString("    $psi = New-Object System.Diagnostics.ProcessStartInfo\n")
	b.WriteString("    $psi.FileName = " + psSingleQuote(command) + "\n")
	b.WriteString("    $psi.Arguments = " + psSingleQuote(escapedArgs) + "\n")
	b.WriteString("    $psi.UseShellExecute = $false\n")
	b.WriteString("    $psi.RedirectStandardOutput = $true\n")
	b.WriteString("    $psi.RedirectStandardError = $true\n")
	b.WriteString("    $psi.CreateNoWindow = $true\n")
	b.WriteString("    $proc = [System.Diagnostics.Process]::Start($psi)\n")
	b.WriteString("    $tOut = $proc.StandardOutput.BaseStream.CopyToAsync($syncFs)\n")
	b.WriteString("    $tErr = $proc.StandardError.BaseStream.CopyToAsync($syncFs)\n")
	b.WriteString("    $proc.WaitForExit()\n")
	b.WriteString("    [System.Threading.Tasks.Task]::WaitAll(@($tOut, $tErr))\n")
	b.WriteString("    $syncFs.Flush()\n")
	b.WriteString("    $exitCode = [int]$proc.ExitCode\n")
	b.WriteString("} catch {\n")
	b.WriteString("    $errBytes = [System.Text.Encoding]::UTF8.GetBytes(($_ | Out-String))\n")
	b.WriteString("    $syncFs.Write($errBytes, 0, $errBytes.Length)\n")
	b.WriteString("    $syncFs.Flush()\n")
	b.WriteString("    $exitCode = 1\n")
	b.WriteString("} finally {\n")
	b.WriteString("    $syncFs.Dispose()\n")
	b.WriteString("}\n")
	b.WriteString("$ecTmp = Join-Path $jobDir 'exit_code.tmp'\n")
	b.WriteString("$ecFile = Join-Path $jobDir 'exit_code'\n")
	b.WriteString("Set-Content -Path $ecTmp -Value \"$exitCode\" -Encoding Ascii\n")
	b.WriteString("Move-Item -Path $ecTmp -Destination $ecFile -Force\n")
	b.WriteString("exit $exitCode\n")
	return b.String()
}

// buildWindowsScriptWrapperScript renders the run_script.ps1 wrapper used by
// launchDetachedScript for remediation script jobs on Windows. escapedShellArgs
// must already be composed via windows.ComposeCommandLine (kept in the
// windows-only file so this builder stays testable on every platform).
//
// Differences from the legacy job wrapper (buildWindowsWrapperScript):
//   - stdout.log and stderr.log get SEPARATE 1-byte-buffered FileStreams when
//     separateStreams is set (remediation runs), so each stream is tailable in
//     real time; the merged output.log layout is preserved otherwise,
//   - an optional timeout watchdog kills the CHILD process tree with
//     `taskkill /T /F` and writes the 'timed_out' marker (exit 124),
//   - the 'cancelled' marker (written by DetachedRunner.Cancel before
//     taskkill) forces exit 130 so polls converge to state 'cancelled',
//   - the script file is deleted immediately after exit when cleanupScript is
//     set (remediation scripts never sit on disk).
func buildWindowsScriptWrapperScript(jobDir, shellBin, scriptPath, escapedShellArgs string, timeoutSeconds int, separateStreams, cleanupScript bool) string {
	var b strings.Builder
	b.WriteString("$ErrorActionPreference = 'Stop'\n")
	b.WriteString("$jobDir = " + psSingleQuote(jobDir) + "\n")
	b.WriteString("$scriptPath = " + psSingleQuote(scriptPath) + "\n")
	b.WriteString("$pidTmp = Join-Path $jobDir 'pid.tmp'\n")
	b.WriteString("$pidFile = Join-Path $jobDir 'pid'\n")
	b.WriteString("Set-Content -Path $pidTmp -Value $PID -Encoding Ascii\n")
	b.WriteString("Move-Item -Path $pidTmp -Destination $pidFile -Force\n")

	outLogName := "output.log"
	errLogName := "output.log"
	if separateStreams {
		outLogName = "stdout.log"
		errLogName = "stderr.log"
	}
	b.WriteString("$outLog = Join-Path $jobDir " + psSingleQuote(outLogName) + "\n")
	b.WriteString("$fsOut = New-Object System.IO.FileStream($outLog, [System.IO.FileMode]::Append, [System.IO.FileAccess]::Write, [System.IO.FileShare]::ReadWrite, 1)\n")
	b.WriteString("$syncOut = [System.IO.Stream]::Synchronized($fsOut)\n")
	if separateStreams {
		b.WriteString("$errLog = Join-Path $jobDir " + psSingleQuote(errLogName) + "\n")
		b.WriteString("$fsErr = New-Object System.IO.FileStream($errLog, [System.IO.FileMode]::Append, [System.IO.FileAccess]::Write, [System.IO.FileShare]::ReadWrite, 1)\n")
		b.WriteString("$syncErr = [System.IO.Stream]::Synchronized($fsErr)\n")
	} else {
		b.WriteString("$fsErr = $fsOut\n")
		b.WriteString("$syncErr = $syncOut\n")
	}

	b.WriteString("$exitCode = 1\n")
	b.WriteString("$timedOut = $false\n")
	b.WriteString("try {\n")
	b.WriteString("    $psi = New-Object System.Diagnostics.ProcessStartInfo\n")
	b.WriteString("    $psi.FileName = " + psSingleQuote(shellBin) + "\n")
	b.WriteString("    $psi.Arguments = " + psSingleQuote(escapedShellArgs) + "\n")
	b.WriteString("    $psi.UseShellExecute = $false\n")
	b.WriteString("    $psi.RedirectStandardOutput = $true\n")
	b.WriteString("    $psi.RedirectStandardError = $true\n")
	b.WriteString("    $psi.CreateNoWindow = $true\n")
	b.WriteString("    $proc = [System.Diagnostics.Process]::Start($psi)\n")
	b.WriteString("    $tOut = $proc.StandardOutput.BaseStream.CopyToAsync($syncOut)\n")
	b.WriteString("    $tErr = $proc.StandardError.BaseStream.CopyToAsync($syncErr)\n")
	if timeoutSeconds > 0 {
		b.WriteString(fmt.Sprintf("    if (-not $proc.WaitForExit(%d)) {\n", timeoutSeconds*1000))
		b.WriteString("        $timedOut = $true\n")
		b.WriteString("        Set-Content -Path (Join-Path $jobDir 'timed_out.tmp') -Value 'timed_out' -Encoding Ascii\n")
		b.WriteString("        Move-Item -Path (Join-Path $jobDir 'timed_out.tmp') -Destination (Join-Path $jobDir 'timed_out') -Force\n")
		b.WriteString("        try { & taskkill.exe /PID $proc.Id /T /F 2>$null | Out-Null } catch { }\n")
		b.WriteString("        try { $proc.WaitForExit(10000) | Out-Null } catch { }\n")
		b.WriteString("    }\n")
	} else {
		b.WriteString("    $proc.WaitForExit()\n")
	}
	b.WriteString("    [System.Threading.Tasks.Task]::WaitAll(@($tOut, $tErr))\n")
	b.WriteString("    $syncOut.Flush()\n")
	b.WriteString("    if ($timedOut) { $exitCode = 124 } else { $exitCode = [int]$proc.ExitCode }\n")
	b.WriteString("} catch {\n")
	b.WriteString("    $errBytes = [System.Text.Encoding]::UTF8.GetBytes(($_ | Out-String))\n")
	b.WriteString("    $syncOut.Write($errBytes, 0, $errBytes.Length)\n")
	b.WriteString("    $syncOut.Flush()\n")
	b.WriteString("    $exitCode = 1\n")
	b.WriteString("} finally {\n")
	if cleanupScript {
		b.WriteString("    Remove-Item -Path $scriptPath -Force -ErrorAction SilentlyContinue\n")
	}
	b.WriteString("    $syncOut.Dispose()\n")
	if separateStreams {
		b.WriteString("    $syncErr.Dispose()\n")
	}
	b.WriteString("}\n")
	b.WriteString("if (Test-Path (Join-Path $jobDir 'cancelled')) { $exitCode = 130 }\n")
	b.WriteString("$ecTmp = Join-Path $jobDir 'exit_code.tmp'\n")
	b.WriteString("$ecFile = Join-Path $jobDir 'exit_code'\n")
	b.WriteString("Set-Content -Path $ecTmp -Value \"$exitCode\" -Encoding Ascii\n")
	b.WriteString("Move-Item -Path $ecTmp -Destination $ecFile -Force\n")
	b.WriteString("exit $exitCode\n")
	return b.String()
}