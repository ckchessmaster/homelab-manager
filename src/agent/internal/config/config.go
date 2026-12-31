package config

import (
	"flag"
	"fmt"
	"os"
	"path/filepath"
	"strings"
	"time"
)

type Config struct {
	HubURL            string
	StandbyHubURL     string
	APIBaseURL        string
	Token             string
	NodeID            string
	HeartbeatInterval time.Duration
	// InventoryInterval is the Tier 1 fast OS inventory cadence: the inventory
	// is collected at startup and every interval (default 6h) and uploaded to
	// POST {apiBase}/api/v1/agents/{nodeId}/inventory.
	InventoryInterval time.Duration
	TestMetrics       bool
	ShowVersion       bool
	Version           string
	Insecure          bool
}

// DefaultInventoryIntervalHours is the compiled-in Tier 1 inventory cadence
// (hours) used when --inventory-interval is unset or non-positive.
const DefaultInventoryIntervalHours = 6

func (c *Config) GetHubURLs() []string {
	urls := []string{}
	if c.HubURL != "" {
		urls = append(urls, c.HubURL)
	}
	if c.StandbyHubURL != "" && c.StandbyHubURL != c.HubURL {
		urls = append(urls, c.StandbyHubURL)
	}
	return urls
}

func LoadConfig(version string) (*Config, error) {
	cfg := &Config{
		Version: version,
	}

	var intervalSec int
	var inventoryIntervalHours int

	flag.StringVar(&cfg.HubURL, "hub-url", getEnv("CONTROLPLANE_HUB_URL", "ws://localhost:5000/agent-hub"), "WebSocket URL of the ControlPlane hub")
	flag.StringVar(&cfg.StandbyHubURL, "standby-hub-url", getEnv("CONTROLPLANE_STANDBY_HUB_URL", ""), "Fallback WebSocket URL of the Standby runner")
	flag.StringVar(&cfg.APIBaseURL, "api-url", getEnv("CONTROLPLANE_API_URL", ""), "Optional HTTP(S) base URL of the ControlPlane API for SBOM uploads (defaults to the hub URL with ws->http / wss->https)")
	flag.StringVar(&cfg.Token, "token", getEnv("CONTROLPLANE_TOKEN", ""), "Authentication node token")
	flag.StringVar(&cfg.NodeID, "node-id", getEnv("CONTROLPLANE_NODE_ID", ""), "Persistent Node ID (UUID)")
	flag.IntVar(&intervalSec, "heartbeat-interval", 10, "Heartbeat interval in seconds")
	flag.IntVar(&inventoryIntervalHours, "inventory-interval", DefaultInventoryIntervalHours, "Tier 1 OS inventory collection interval in hours (collected at startup and every interval; non-positive falls back to the 6h default)")
	flag.BoolVar(&cfg.TestMetrics, "test-metrics", false, "Test mode: gather and output metrics to stdout, then exit")
	flag.BoolVar(&cfg.ShowVersion, "version", false, "Print the agent version and exit")
	flag.BoolVar(&cfg.Insecure, "insecure", getEnvBool("CONTROLPLANE_INSECURE", false), "Allow insecure/self-signed TLS certificates for hub connection")

	flag.Parse()

	cfg.HeartbeatInterval = time.Duration(intervalSec) * time.Second

	if inventoryIntervalHours <= 0 {
		inventoryIntervalHours = DefaultInventoryIntervalHours
	}
	cfg.InventoryInterval = time.Duration(inventoryIntervalHours) * time.Hour

	// Ensure HubURL has scheme
	if !cfg.ShowVersion && !cfg.TestMetrics && cfg.HubURL == "" {
		return nil, fmt.Errorf("--hub-url is required")
	}

	// Resolve or load NodeID if not provided
	if cfg.NodeID == "" {
		cfg.NodeID = resolveNodeID()
	}

	return cfg, nil
}

func resolveNodeID() string {
	// 1. Check /etc/controlplane/node-id
	nodeIDFile := "/etc/controlplane/node-id"
	if data, err := os.ReadFile(nodeIDFile); err == nil {
		id := strings.TrimSpace(string(data))
		if id != "" {
			return id
		}
	}

	// 2. Check /etc/machine-id
	if data, err := os.ReadFile("/etc/machine-id"); err == nil {
		id := strings.TrimSpace(string(data))
		if id != "" {
			return id
		}
	}

	// 3. Fallback to hostname
	if h, err := os.Hostname(); err == nil && h != "" {
		return h
	}

	return "default-node"
}

func SaveNodeID(nodeID string) error {
	dir := "/etc/controlplane"
	if err := os.MkdirAll(dir, 0755); err != nil {
		return err
	}
	return os.WriteFile(filepath.Join(dir, "node-id"), []byte(nodeID), 0644)
}

func getEnv(key, fallback string) string {
	if val := os.Getenv(key); val != "" {
		return val
	}
	return fallback
}

func getEnvBool(key string, fallback bool) bool {
	if val := os.Getenv(key); val != "" {
		lower := strings.ToLower(strings.TrimSpace(val))
		return lower == "true" || lower == "1" || lower == "yes"
	}
	return fallback
}
