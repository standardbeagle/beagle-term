package beagleterm

import (
	"context"
	"encoding/json"
	"fmt"
)

// SessionInfoResult holds information about the current terminal session.
type SessionInfoResult struct {
	// SessionID is the unique identifier for this PTY session.
	SessionID string `json:"sessionId"`
	// SocketPath is the filesystem path of the Unix domain socket.
	SocketPath string `json:"socketPath"`
	// ConnectedClients is the number of clients currently connected to this session.
	ConnectedClients int `json:"connectedClients"`
}

// SessionInfo queries the terminal host for information about the current session.
func (c *Client) SessionInfo(ctx context.Context) (*SessionInfoResult, error) {
	raw, err := c.call(ctx, "session.info", nil)
	if err != nil {
		return nil, fmt.Errorf("beagleterm: session.info: %w", err)
	}

	var result SessionInfoResult
	if err := json.Unmarshal(raw, &result); err != nil {
		return nil, fmt.Errorf("beagleterm: parsing session.info result: %w", err)
	}

	return &result, nil
}
