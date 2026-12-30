package main

import (
	"errors"
	"os"
)

// activityMCPTool is `bctl activity report` for an agent: its own activity state, status line and
// status badges, sent as process.reportActivity about the terminal the MCP server runs in
// (BEAGLE_PROCESS_ID), proven by its token (callerToken, added by Client.Call). Badges are the
// terminal's own: the daemon refuses a report about another terminal, or with no token behind it.
func activityMCPTool() mcpTool {
	badgesProp := map[string]any{
		"type": "array",
		"description": "Status badges to set: [{key, value, action?}]. Each shows as key=value on your terminal's " +
			"dock card and desktop row (key: a letter then letters, digits, _ . -, up to 24; value up to 48 " +
			"characters; at most 4 per terminal). With an action id the user can click it, and you get a " +
			"process.badgeClicked event {key, action, value} — wait for it with events_watch " +
			"(types [\"process.badgeClicked\"], selectors [\"process:<your id>\"]). Setting a key again replaces it.",
		"items": map[string]any{"type": "object"},
	}
	return mcpTool{
		Name: "activity_report",
		Description: "Say what your terminal is doing and show short status badges in BeagleTerm's chrome. " +
			"state: needs-input (you are blocked on the user), working or idle; status: a one-line status; " +
			"badges: key=value chips (proxy=:3000, errors=2) on your dock card and desktop row, clickable " +
			"with an action. Badges never ask for attention — use state needs-input for that. They go when " +
			"your terminal exits. Report needs-input before you end a turn that needs the user to type something at your own " +
			"prompt: it stands until they have, and keeps a backlog item's terminal open.",
		InputSchema: schema(map[string]map[string]any{
			"state":            {"type": "string", "enum": []string{"needs-input", "working", "idle"}},
			"evidence":         str("With state: the line that justifies it (the question you are asking)."),
			"status":           str("A one-line status; empty string clears it."),
			"badges":           badgesProp,
			"clear_badges":     {"type": "array", "items": map[string]any{"type": "string"}, "description": "Badge keys to remove."},
			"clear_all_badges": flag("Remove all your badges (applied before badges, so the two together replace the set)."),
		}),
		handler: func(s *mcpServer, a map[string]any) (string, error) {
			process := os.Getenv("BEAGLE_PROCESS_ID")
			if process == "" {
				return "", errors.New("activity_report reports about the terminal it runs in: run inside a BeagleTerm terminal (BEAGLE_PROCESS_ID)")
			}
			params, err := activityReportParams(process, a)
			if err != nil {
				return "", err
			}
			return s.withClient(a, func(c *Client) (string, error) {
				r, err := c.Call("process.reportActivity", params)
				if err != nil {
					return "", errors.New(msgRefusalText(err))
				}
				return string(r), nil
			})
		},
	}
}

// activityReportParams builds process.reportActivity's params from activity_report's arguments. The
// daemon owns every rule about the values; this only refuses a call that says nothing.
func activityReportParams(process string, a map[string]any) (map[string]any, error) {
	params := map[string]any{"processId": process}
	if v := strArg(a, "state"); v != "" {
		params["state"] = v
		if ev := strArg(a, "evidence"); ev != "" {
			params["evidence"] = ev
		}
	}
	if v, ok := a["status"].(string); ok {
		params["status"] = v
	}
	badges, has, err := objArg(a, "badges")
	if err != nil {
		return nil, err
	}
	if has {
		list, ok := badges.([]any)
		if !ok {
			return nil, errors.New("badges must be an array of {key, value, action?}")
		}
		params["badges"] = list
	}
	if boolArg(a, "clear_all_badges") {
		params["clearBadges"] = true
	} else if keys := strListArg(a, "clear_badges"); len(keys) > 0 {
		params["clearBadges"] = keys
	}
	if len(params) == 1 {
		return nil, errors.New("say something: state, status, badges, clear_badges or clear_all_badges")
	}
	return params, nil
}
