package main

import (
	"encoding/json"
	"fmt"
	"os"
	"path/filepath"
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
	// It holds the control socket's key: one anybody else could have written (or read) names a socket of theirs.
	if _, serr := os.Lstat(infoPath); serr == nil {
		if why := whyNotSecretFile(infoPath); why != "" {
			return "", "", fmt.Errorf("refused the control info at %s: %s", infoPath, why)
		}
	}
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
	// The 'state' path setting, else $XDG_STATE_HOME/beagle-term, else ~/.local/state/beagle-term.
	return filepath.Join(stateDir(currentPathSettings()), "control.json")
}
