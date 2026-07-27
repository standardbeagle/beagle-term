package beagleterm

import (
	"context"
	"encoding/json"
	"fmt"
)

// backgroundStartParams is the parameter struct for background.start.
type backgroundStartParams struct {
	Command string   `json:"command"`
	Args    []string `json:"args,omitempty"`
	Cwd     string   `json:"cwd,omitempty"`
}

// StartBackground requests the terminal host to start a background process.
// It returns the unique request ID assigned to this background task.
// Args and cwd are optional; pass nil/empty as appropriate.
func (c *Client) StartBackground(ctx context.Context, command string, args []string, cwd string) (string, error) {
	if command == "" {
		return "", fmt.Errorf("beagleterm: background command must not be empty")
	}

	params := &backgroundStartParams{
		Command: command,
		Args:    args,
		Cwd:     cwd,
	}

	raw, err := c.call(ctx, "background.start", params)
	if err != nil {
		return "", fmt.Errorf("beagleterm: background.start: %w", err)
	}

	var result struct {
		RequestID string `json:"requestId"`
	}
	if err := json.Unmarshal(raw, &result); err != nil {
		return "", fmt.Errorf("beagleterm: parsing background.start result: %w", err)
	}

	return result.RequestID, nil
}
