//go:build windows

package packages

import (
	"context"
	"fmt"
	"os/exec"
	"strings"
	"time"

	"golang.org/x/sys/windows/registry"
)

// wingetEnrichTimeout bounds the best-effort `winget list` enrichment so a
// hung winget process can never stall the Registry inventory.
const wingetEnrichTimeout = 30 * time.Second

// uninstallRegistryPaths are the three Uninstall-key roots scanned for
// installed software (64-bit HKLM, 32-bit WOW6432Node mirror, and per-user
// HKCU). Entries are deduplicated by (Name, Version) across all hives.
var uninstallRegistryPaths = []struct {
	root registry.Key
	hive string
	path string
}{
	{registry.LOCAL_MACHINE, "HKLM", `SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall`},
	{registry.LOCAL_MACHINE, "HKLM", `SOFTWARE\WOW6432Node\Microsoft\Windows\CurrentVersion\Uninstall`},
	{registry.CURRENT_USER, "HKCU", `SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall`},
}

// registryEntry is one raw Uninstall-key record before deduplication.
type registryEntry struct {
	Name        string
	Version     string
	Publisher   string
	InstallDate string
	Hive        string
}

// collectOsInventory builds the Tier 1 Windows inventory from the Uninstall
// registry keys, enriched best-effort by `winget list`. Registry collection
// failure degrades to an empty package list with a warning; a winget failure
// only appends a warning and never fails the Registry inventory.
func collectOsInventory(ctx context.Context) (*OsInventorySnapshot, error) {
	snapshot := &OsInventorySnapshot{
		CollectedAt: time.Now().UTC(),
		OsDistro:    "windows",
		OsVersion:   windowsDisplayVersion(),
		Sources:     []string{"registry"},
	}

	entries, regWarnings := collectRegistryEntries()
	snapshot.Warnings = append(snapshot.Warnings, regWarnings...)

	packages := make([]InstalledPackage, 0, len(entries))
	for _, e := range entries {
		packages = append(packages, InstalledPackage{
			Name:        e.Name,
			Version:     e.Version,
			Publisher:   e.Publisher,
			Source:      "registry:" + e.Hive,
			InstallDate: NormalizeInstallDate(e.InstallDate),
		})
	}
	snapshot.Packages = DedupeInstalledPackages(packages)

	// Best-effort winget enrichment: adds MS Store / portable installs the
	// Uninstall keys miss. Failure is a warning, never fatal.
	wingetPackages, err := collectWingetPackages(ctx)
	if err != nil {
		snapshot.Warnings = append(snapshot.Warnings, fmt.Sprintf("winget list enrichment failed: %v", err))
	} else if len(wingetPackages) > 0 {
		snapshot.Sources = append(snapshot.Sources, "winget")
		snapshot.Packages = DedupeInstalledPackages(append(snapshot.Packages, wingetPackages...))
	}

	return snapshot, nil
}

// windowsDisplayVersion reads the human-readable Windows version
// (e.g. '22H2') from the NT current-version registry key.
func windowsDisplayVersion() string {
	k, err := registry.OpenKey(registry.LOCAL_MACHINE, `SOFTWARE\Microsoft\Windows NT\CurrentVersion`, registry.QUERY_VALUE)
	if err != nil {
		return ""
	}
	defer k.Close()
	displayVersion, _, _ := k.GetStringValue("DisplayVersion")
	return strings.TrimSpace(displayVersion)
}

// collectRegistryEntries enumerates the three Uninstall-key roots and returns
// raw entries plus non-fatal warnings for hives that could not be opened.
func collectRegistryEntries() ([]registryEntry, []string) {
	var entries []registryEntry
	var warnings []string

	for _, target := range uninstallRegistryPaths {
		key, err := registry.OpenKey(target.root, target.path, registry.ENUMERATE_SUB_KEYS)
		if err != nil {
			// HKCU is frequently absent for service accounts; only warn for HKLM.
			if target.hive == "HKLM" {
				warnings = append(warnings, fmt.Sprintf("could not open registry key %s\\%s: %v", target.hive, target.path, err))
			}
			continue
		}

		names, err := key.ReadSubKeyNames(-1)
		_ = key.Close()
		if err != nil {
			warnings = append(warnings, fmt.Sprintf("could not enumerate %s\\%s: %v", target.hive, target.path, err))
			continue
		}

		for _, name := range names {
			entry, ok := readUninstallEntry(target.root, target.path, name, target.hive)
			if ok {
				entries = append(entries, entry)
			}
		}
	}

	return entries, warnings
}

// readUninstallEntry reads one Uninstall subkey into a registryEntry. Keys
// without a DisplayName (placeholders, update stubs) are skipped.
func readUninstallEntry(root registry.Key, basePath, subkeyName, hive string) (registryEntry, bool) {
	sub, err := registry.OpenKey(root, basePath+`\`+subkeyName, registry.QUERY_VALUE)
	if err != nil {
		return registryEntry{}, false
	}
	defer sub.Close()

	displayName, _, _ := sub.GetStringValue("DisplayName")
	displayName = strings.TrimSpace(displayName)
	if displayName == "" {
		return registryEntry{}, false
	}

	displayVersion, _, _ := sub.GetStringValue("DisplayVersion")
	publisher, _, _ := sub.GetStringValue("Publisher")
	installDate, _, _ := sub.GetStringValue("InstallDate")

	return registryEntry{
		Name:        displayName,
		Version:     strings.TrimSpace(displayVersion),
		Publisher:   strings.TrimSpace(publisher),
		InstallDate: installDate,
		Hive:        hive,
	}, true
}

// collectWingetPackages runs `winget list --disable-interactivity
// --accept-source-agreements` with a bounded timeout and parses its table
// output. Errors (missing binary, timeout, non-zero exit) are returned to the
// caller, which converts them into a snapshot warning.
func collectWingetPackages(ctx context.Context) ([]InstalledPackage, error) {
	wingetPath, err := exec.LookPath("winget.exe")
	if err != nil {
		if p, lookErr := exec.LookPath("winget"); lookErr == nil {
			wingetPath = p
		} else {
			return nil, fmt.Errorf("winget is not installed or not on PATH")
		}
	}

	runCtx, cancel := context.WithTimeout(ctx, wingetEnrichTimeout)
	defer cancel()

	cmd := exec.CommandContext(runCtx, wingetPath, "list", "--disable-interactivity", "--accept-source-agreements")
	out, err := cmd.Output()
	if err != nil {
		return nil, fmt.Errorf("winget list exited with error: %w", err)
	}

	return parseWingetListOutput(string(out)), nil
}
