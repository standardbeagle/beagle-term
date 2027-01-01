package main

// agentCLI is one agent CLI bctl can give BeagleTerm's tools to through its own settings: where it keeps them, and how the
// registration is put in and taken out. Everything `bctl agents` knows of an agent is its entry in agentCLIs.
type agentCLI struct {
	name  string // its command on PATH, and what --agent takes
	title string
	// userFile is its user settings file.
	userFile func(a *agentSetup) string
	// keys are the key paths in that file that would name BeagleTerm; nil where the file is not JSON (Codex's TOML).
	keys [][]string
	// setup registers BeagleTerm. dir is where the plugin is written, for the one agent that loads it whole.
	setup  func(a *agentSetup, scope, dir string) error
	remove func(a *agentSetup, c agentCLI) error
}

// agentCLIs is every agent CLI bctl knows, in the order it lists them.
var agentCLIs = []agentCLI{
	{
		name: "claude", title: "Claude Code",
		userFile: func(a *agentSetup) string { return a.claudeSettingsPath("user") },
		keys:     [][]string{{"enabledPlugins", pluginID}},
		setup:    (*agentSetup).setupClaude,
		remove:   (*agentSetup).removeClaude,
	},
	{
		name: "codex", title: "Codex",
		userFile: (*agentSetup).codexUserFile,
		setup:    func(a *agentSetup, scope, _ string) error { return a.setupCodex(scope) },
		remove:   (*agentSetup).removeCodex,
	},
	{
		name: "opencode", title: "opencode",
		userFile: func(a *agentSetup) string { return opencodeFile(a.opencodeUserDir()) },
		keys:     [][]string{{"mcp", mcpServerName}, {"mcp", "servers", mcpServerName}},
		setup:    func(a *agentSetup, scope, _ string) error { return a.setupOpencode(scope) },
		remove:   (*agentSetup).removeJSONKeys,
	},
	{
		name: "gemini", title: "Gemini CLI",
		userFile: func(a *agentSetup) string { return geminiFile(a.home) },
		keys:     [][]string{{"mcpServers", mcpServerName}},
		setup:    func(a *agentSetup, scope, _ string) error { return a.setupGemini(scope) },
		remove:   (*agentSetup).removeJSONKeys,
	},
	{
		name: "copilot", title: "Copilot CLI",
		userFile: (*agentSetup).copilotUserFile,
		keys:     [][]string{{"mcpServers", mcpServerName}},
		setup:    func(a *agentSetup, scope, _ string) error { return a.setupCopilot(scope) },
		remove:   (*agentSetup).removeJSONKeys,
	},
}

var knownAgents = agentNames(agentCLIs)

func agentNames(clis []agentCLI) []string {
	names := make([]string, 0, len(clis))
	for _, c := range clis {
		names = append(names, c.name)
	}
	return names
}

func agentCLIOf(name string) (agentCLI, bool) {
	for _, c := range agentCLIs {
		if c.name == name {
			return c, true
		}
	}
	return agentCLI{}, false
}

// registration is where an agent's own user settings name BeagleTerm: a file, and the key paths that would.
func (a *agentSetup) registration(agent string) (file string, keys [][]string) {
	if c, known := agentCLIOf(agent); known {
		return c.userFile(a), c.keys
	}
	return "", nil
}
