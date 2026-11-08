package main

import (
	"encoding/json"
	"fmt"
	"os"
	"path/filepath"
	"runtime"
)

// ControlInfo matches the JSON structure in ~/.local/state/beagle-term/control.json
type ControlInfo struct {
	SocketPath string `json:"socketPath"`
	AuthKey    string `json:"authKey"`
	Pid        int    `json:"pid"`
	StartedAt  string `json:"startedAt"`
}

// Discover finds the control socket path and auth key.
// Priority: env vars > info file
func Discover() (socketPath, authKey string, err error) {
	// 1. Check environment variables (set by BeagleTerm when spawning PTY sessions)
	socketPath = os.Getenv("BEAGLE_CONTROL_SOCKET")
	authKey = os.Getenv("BEAGLE_CONTROL_KEY")
	if socketPath != "" && authKey != "" {
		return socketPath, authKey, nil
	}

	// 2. Read discovery info file
	infoPath := getInfoPath()
	data, err := os.ReadFile(infoPath)
	if err != nil {
		return "", "", fmt.Errorf("no running BeagleTerm found (checked env vars and %s): %w", infoPath, err)
	}

	var info ControlInfo
	if err := json.Unmarshal(data, &info); err != nil {
		return "", "", fmt.Errorf("invalid control info at %s: %w", infoPath, err)
	}

	if info.SocketPath == "" || info.AuthKey == "" {
		return "", "", fmt.Errorf("incomplete control info at %s", infoPath)
	}

	return info.SocketPath, info.AuthKey, nil
}

// ConnectAndAuth discovers the socket, connects, and authenticates.
func ConnectAndAuth() (*Client, error) {
	socketPath, authKey, err := Discover()
	if err != nil {
		return nil, err
	}

	client, err := Connect(socketPath)
	if err != nil {
		return nil, err
	}

	if err := client.Authenticate(authKey); err != nil {
		client.Close()
		return nil, err
	}

	return client, nil
}

func getInfoPath() string {
	stateDir := os.Getenv("XDG_STATE_HOME")
	if stateDir == "" {
		home, _ := os.UserHomeDir()
		if home == "" {
			if runtime.GOOS == "windows" {
				home = os.Getenv("USERPROFILE")
			} else {
				home = os.Getenv("HOME")
			}
		}
		stateDir = filepath.Join(home, ".local", "state")
	}
	return filepath.Join(stateDir, "beagle-term", "control.json")
}
