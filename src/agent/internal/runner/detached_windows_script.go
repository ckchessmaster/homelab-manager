package runner

import (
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