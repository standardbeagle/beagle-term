package main

import (
	"encoding/json"
	"path/filepath"
)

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
	// perStart: a BeagleTerm terminal gives it the tools at each start (AgentPluginEnvironment, cmd/agentshim), so nobody is
	// asked about its settings. goose and Pi have only that: no userFile, nothing to set up.
	perStart bool
	// adds is what setup writes into userFile, as the user is shown it before they say yes ("" where nobody is asked).
	adds string
}

func shownEntry(key string, entry map[string]any) string {
	text, _ := json.MarshalIndent(map[string]any{key: map[string]any{mcpServerName: entry}}, "", "  ")
	return string(text)
}

// perStartOnly is the setup of an agent whose settings bctl does not write.
func perStartOnly(name, what string) func(*agentSetup, string, string) error {
	return func(a *agentSetup, _, _ string) error {
		a.say("%s: nothing to write. Started in a BeagleTerm terminal, it is given %s.", name, what)
		return nil
	}
}

func nothingToRemove(a *agentSetup, c agentCLI) error {
	a.say("%s: nothing to remove.", c.name)
	return nil
}

// mcpJSON is an agent that reads {"mcpServers": {name: entry}} or the like from a JSON file: file is that file under the
// user's home or a project, and older are entries an earlier release wrote, which are brought up to date.
func mcpJSON(name, title, key string, file func(a *agentSetup, scope string) string, entry map[string]any, older ...any) agentCLI {
	keys := []string{key, mcpServerName}
	return agentCLI{
		name: name, title: title,
		userFile: func(a *agentSetup) string { return file(a, "user") },
		keys:     [][]string{keys},
		setup: func(a *agentSetup, scope, _ string) error {
			return a.mergeJSONFile(name, file(a, scope), []jsonEntry{{keys: keys, value: entry, older: older}})
		},
		remove: (*agentSetup).removeJSONKeys,
		adds:   shownEntry(key, entry),
	}
}

// dotFile is <base>/<dir>/<name>, where base is the user's home or the project.
func dotFile(dir, name string) func(a *agentSetup, scope string) string {
	return func(a *agentSetup, scope string) string {
		if scope == "user" {
			return filepath.Join(a.home, dir, name)
		}
		return filepath.Join(a.cwd, dir, name)
	}
}

func crushFile(a *agentSetup, scope string) string {
	if scope != "user" {
		return filepath.Join(a.cwd, ".crush.json")
	}
	if cfg := a.getenv("XDG_CONFIG_HOME"); cfg != "" {
		return filepath.Join(cfg, "crush", "crush.json")
	}
	return filepath.Join(a.home, ".config", "crush", "crush.json")
}

// terminalVars are what `bctl mcp` must be given to act as the terminal the agent runs in. Gemini CLI and Cursor start a server
// without them, so their entries name each one in the agent's own spelling; never its value.
var terminalVars = []string{"BEAGLE_PROCESS_ID", "BEAGLE_PROCESS_TOKEN", "BEAGLE_DAEMON_SOCKET", "BEAGLETERM_INSTANCE"}

func namedVars(before, after string) map[string]any {
	env := map[string]any{}
	for _, n := range terminalVars {
		env[n] = before + n + after
	}
	return env
}

// agentCLIs is every agent CLI bctl knows, in the order it lists them.
var agentCLIs = []agentCLI{
	{
		name: "claude", title: "Claude Code",
		userFile: func(a *agentSetup) string { return a.claudeSettingsPath("user") },
		keys:     [][]string{{"enabledPlugins", pluginID}},
		setup:    (*agentSetup).setupClaude,
		remove:   (*agentSetup).removeClaude,
		perStart: true,
	},
	{
		name: "codex", title: "Codex",
		userFile: (*agentSetup).codexUserFile,
		setup:    func(a *agentSetup, scope, _ string) error { return a.setupCodex(scope) },
		remove:   (*agentSetup).removeCodex,
		perStart: true, adds: codexBlock(),
	},
	{
		name: "opencode", title: "opencode",
		userFile: func(a *agentSetup) string { return opencodeFile(a.opencodeUserDir()) },
		keys:     [][]string{{"mcp", mcpServerName}, {"mcp", "servers", mcpServerName}},
		setup:    func(a *agentSetup, scope, _ string) error { return a.setupOpencode(scope) },
		remove:   (*agentSetup).removeJSONKeys,
		perStart: true,
	},
	mcpJSON("gemini", "Gemini CLI", "mcpServers", dotFile(".gemini", "settings.json"),
		map[string]any{"command": cliName, "args": []any{"mcp"}, "env": namedVars("${", ":-}")},
		map[string]any{"command": cliName, "args": []any{"mcp"}},
		map[string]any{"command": legacyCLIName, "args": []any{"mcp"}}),
	{
		name: "copilot", title: "Copilot CLI",
		userFile: (*agentSetup).copilotUserFile,
		keys:     [][]string{{"mcpServers", mcpServerName}},
		setup:    func(a *agentSetup, scope, _ string) error { return a.setupCopilot(scope) },
		remove:   (*agentSetup).removeJSONKeys,
		perStart: true, adds: shownEntry("mcpServers", copilotEntry()),
	},
	perStartToo(mcpJSON("qwen", "Qwen Code", "mcpServers", dotFile(".qwen", "settings.json"),
		map[string]any{"command": cliName, "args": []any{"mcp"}})),
	mcpJSON("crush", "Crush", "mcp", crushFile, map[string]any{"type": "stdio", "command": cliName, "args": []any{"mcp"}}),
	mcpJSON("droid", "Factory Droid", "mcpServers", dotFile(".factory", "mcp.json"),
		map[string]any{"type": "stdio", "command": cliName, "args": []any{"mcp"}, "disabled": false}),
	mcpJSON("cursor-agent", "Cursor Agent", "mcpServers", dotFile(".cursor", "mcp.json"),
		map[string]any{"command": cliName, "args": []any{"mcp"}, "env": namedVars("${env:", "}")}),
	{name: "goose", title: "Goose", perStart: true, setup: perStartOnly("goose", "BeagleTerm's tools"), remove: nothingToRemove},
	{name: "pi", title: "Pi", perStart: true, setup: perStartOnly("pi", "BeagleTerm's skills (it has no MCP)"), remove: nothingToRemove},
}

func perStartToo(c agentCLI) agentCLI {
	c.perStart = true
	return c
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
	if c, known := agentCLIOf(agent); known && c.userFile != nil {
		return c.userFile(a), c.keys
	}
	return "", nil
}
