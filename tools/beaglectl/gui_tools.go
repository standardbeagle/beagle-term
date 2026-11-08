package main

import "encoding/json"

// MCP tools that read from the running window's PowerShell session over the GUI control socket. They
// are what makes the objects behind a widget available to an agent: powershell_exec returns the typed
// objects a command produced as JSON (the same data the window draws as a table or a panel), not a
// screen of characters to scrape.

func guiCall(method string, params map[string]any) (string, error) {
	c, err := ConnectAndAuth()
	if err != nil {
		return "", err
	}
	defer c.Close()
	r, err := c.Call(method, params)
	return string(json.RawMessage(r)), err
}

func guiMCPTools() []mcpTool {
	session := str("Session id to run in. Omit for the window's active session.")
	withSession := func(a map[string]any, p map[string]any) map[string]any {
		if id := strArg(a, "session"); id != "" {
			p["sessionId"] = id
		}
		return p
	}
	return []mcpTool{
		{
			Name: "powershell_exec",
			Description: "Run a PowerShell command in the BeagleTerm window's session and return what it produced: " +
				"text lines, errors, and the typed objects as JSON (properties, not formatted columns). " +
				"Use this instead of reading the screen when you want data, e.g. Get-Process or git status.",
			InputSchema: map[string]any{"type": "object", "properties": map[string]any{
				"command": str("PowerShell command line."), "session": session}, "required": []string{"command"}},
			handler: func(s *mcpServer, a map[string]any) (string, error) {
				cmd, err := requireStr(a, "command")
				if err != nil {
					return "", err
				}
				return guiCall("exec", withSession(a, map[string]any{"command": cmd}))
			},
		},
		{
			Name:        "powershell_var",
			Description: "Read a PowerShell variable from the window's session, as JSON.",
			InputSchema: map[string]any{"type": "object", "properties": map[string]any{
				"name": str("Variable name, without the $."), "session": session}, "required": []string{"name"}},
			Annotations: readOnly,
			handler: func(s *mcpServer, a map[string]any) (string, error) {
				n, err := requireStr(a, "name")
				if err != nil {
					return "", err
				}
				return guiCall("var.get", withSession(a, map[string]any{"name": n}))
			},
		},
		{
			Name:        "widget_get",
			Description: "Read the data behind a widget shown in the window (by the id the window assigned) as JSON.",
			InputSchema: map[string]any{"type": "object", "properties": map[string]any{
				"id": str("Widget id."), "session": session}, "required": []string{"id"}},
			Annotations: readOnly,
			handler: func(s *mcpServer, a map[string]any) (string, error) {
				id, err := requireStr(a, "id")
				if err != nil {
					return "", err
				}
				return guiCall("widget.get", withSession(a, map[string]any{"id": id}))
			},
		},
		{
			Name:        "gui_status",
			Description: "The window's terminal status: working directory, git branch and state, and whether a command is running.",
			InputSchema: map[string]any{"type": "object", "properties": map[string]any{"session": session}},
			Annotations: readOnly,
			handler: func(s *mcpServer, a map[string]any) (string, error) {
				return guiCall("status", withSession(a, map[string]any{}))
			},
		},
	}
}
