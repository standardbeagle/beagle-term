package main

import (
	"bytes"
	"encoding/json"
	"errors"
	"fmt"
	"io"
	"os"
	"path/filepath"
	"regexp"
	"strings"
	"text/tabwriter"
)

// `bctl agents status` and `bctl agents remove`: whether each agent CLI on this host has BeagleTerm's MCP server in its
// own user settings, and taking it out again. `agents setup` (agent_plugin.go) puts it there; the file paths are shared.
// Settings > Add-ons shows and switches these through the daemon, which runs these commands.

func (a *agentSetup) codexUserFile() string {
	if home := a.getenv("CODEX_HOME"); home != "" {
		return filepath.Join(home, "config.toml")
	}
	return filepath.Join(a.home, ".codex", "config.toml")
}

func (a *agentSetup) opencodeUserDir() string {
	if cfg := a.getenv("XDG_CONFIG_HOME"); cfg != "" {
		return filepath.Join(cfg, "opencode")
	}
	return filepath.Join(a.home, ".config", "opencode")
}

func opencodeFile(dir string) string {
	file := filepath.Join(dir, "opencode.json")
	if _, err := os.Stat(file); os.IsNotExist(err) {
		if _, err := os.Stat(filepath.Join(dir, "opencode.jsonc")); err == nil {
			return filepath.Join(dir, "opencode.jsonc")
		}
	}
	return file
}

func (a *agentSetup) copilotUserFile() string {
	if home := a.getenv("COPILOT_HOME"); home != "" {
		return filepath.Join(home, "mcp-config.json")
	}
	return filepath.Join(a.home, ".copilot", "mcp-config.json")
}

func geminiFile(base string) string { return filepath.Join(base, ".gemini", "settings.json") }

var agentTitles = map[string]string{
	"claude": "Claude Code", "codex": "Codex", "opencode": "opencode", "gemini": "Gemini CLI", "copilot": "Copilot CLI",
}

// agentState is one agent CLI as `agents status --json` says it.
type agentState struct {
	Agent     string `json:"agent"`
	Title     string `json:"title"`
	Installed bool   `json:"installed"`
	SetUp     bool   `json:"setUp"`
	File      string `json:"file,omitempty"`
	Problem   string `json:"problem,omitempty"`
}

// registration is where an agent's own user settings name BeagleTerm: a file, and the key paths that would.
func (a *agentSetup) registration(agent string) (file string, keys [][]string) {
	switch agent {
	case "claude":
		return a.claudeSettingsPath("user"), [][]string{{"enabledPlugins", pluginID}}
	case "codex":
		return a.codexUserFile(), nil
	case "opencode":
		return opencodeFile(a.opencodeUserDir()), [][]string{{"mcp", mcpServerName}, {"mcp", "servers", mcpServerName}}
	case "gemini":
		return geminiFile(a.home), [][]string{{"mcpServers", mcpServerName}}
	case "copilot":
		return a.copilotUserFile(), [][]string{{"mcpServers", mcpServerName}}
	}
	return "", nil
}

func (a *agentSetup) status() []agentState {
	var out []agentState
	for _, agent := range knownAgents {
		s := agentState{Agent: agent, Title: agentTitles[agent]}
		_, err := a.lookPath(agent)
		s.Installed = err == nil
		file, keys := a.registration(agent)
		raw, err := readSettings(file)
		switch {
		case os.IsNotExist(err):
		case err != nil:
			s.File, s.Problem = file, "its settings could not be read"
		case agent == "codex":
			s.File, s.SetUp = file, hasCodexTable(string(raw))
		default:
			s.File = file
			doc := map[string]any{}
			if len(bytes.TrimSpace(raw)) > 0 && decodeSettings(raw, &doc) != nil {
				s.Problem = "its settings are not plain JSON, so BeagleTerm does not change them"
				break
			}
			for _, k := range keys {
				if v, ok := lookupKey(doc, k); ok && v != false {
					s.SetUp = true
				}
			}
		}
		out = append(out, s)
	}
	return out
}

// decodeSettings reads an agent's settings keeping every number as it was written: the file is written back whole, and a
// large one read as a float would come back changed.
func decodeSettings(data []byte, doc *map[string]any) error {
	d := json.NewDecoder(bytes.NewReader(data))
	d.UseNumber()
	if err := d.Decode(doc); err != nil {
		return err
	}
	if _, err := d.Token(); err != io.EOF {
		return errors.New("something follows the settings object")
	}
	return nil
}

// parseAgentsRemove reads `agents remove`'s flags strictly: it changes the user's own settings, so a scope it does not
// have, a typo or an unknown agent is refused before anything is touched.
func parseAgentsRemove(args []string) (agents []string, dry bool, err error) {
	for i := 0; i < len(args); i++ {
		switch args[i] {
		case "--dry-run":
			dry = true
		case "--agent":
			if i+1 >= len(args) || agents != nil {
				return nil, false, errors.New("agents remove takes one --agent <name>[,...]")
			}
			i++
			agents = parseAgents(args[i])
		default:
			return nil, false, fmt.Errorf("agents remove does not take %q (it edits your own user settings only)", args[i])
		}
	}
	if len(agents) == 0 {
		return nil, false, errors.New("agents remove needs --agent")
	}
	for _, a := range agents {
		if agentTitles[a] == "" {
			return nil, false, fmt.Errorf("%s: not an agent bctl knows (%s)", a, strings.Join(knownAgents, ", "))
		}
	}
	return agents, dry, nil
}

func lookupKey(doc map[string]any, keys []string) (any, bool) {
	var cur any = doc
	for _, k := range keys {
		m, ok := cur.(map[string]any)
		if !ok {
			return nil, false
		}
		if cur, ok = m[k]; !ok {
			return nil, false
		}
	}
	return cur, true
}

func printAgentStatus(list []agentState, asJSON bool, out io.Writer) {
	if asJSON {
		b, _ := json.Marshal(list)
		fmt.Fprintln(out, string(b))
		return
	}
	w := tabwriter.NewWriter(out, 0, 0, 2, ' ', 0)
	fmt.Fprintln(w, "AGENT\tINSTALLED\tBEAGLETERM\tSETTINGS")
	for _, s := range list {
		has := map[bool]string{true: "set up", false: "-"}[s.SetUp]
		if s.Problem != "" {
			has = s.Problem
		}
		fmt.Fprintf(w, "%s\t%s\t%s\t%s\n", s.Agent, map[bool]string{true: "yes", false: "no"}[s.Installed], has, dash(s.File))
	}
	_ = w.Flush()
}

// removeAgents takes BeagleTerm's MCP server out of each agent's own user settings: exactly what `agents setup` added,
// the rest of the file as it was, with a backup beside it. The shared skills stay (other agents read them).
func (a *agentSetup) removeAgents(agents []string) error {
	var errs []error
	for _, agent := range agents {
		var err error
		switch agent {
		case "claude":
			err = a.removeClaude()
		case "codex":
			err = a.removeCodex()
		case "opencode", "gemini", "copilot":
			err = a.removeJSONKeys(agent)
		default:
			err = fmt.Errorf("%s: not an agent bctl knows (%s)", agent, strings.Join(knownAgents, ", "))
		}
		if err != nil {
			errs = append(errs, err)
		}
	}
	return errors.Join(errs...)
}

func (a *agentSetup) removeClaude() error {
	claude, err := a.lookPath("claude")
	if err != nil {
		return a.removeJSONKeys("claude")
	}
	args := []string{"plugin", "uninstall", pluginID, "--scope", "user"}
	if a.dry {
		a.say("# dry run: would run claude %s", strings.Join(args, " "))
		return nil
	}
	if out, err := a.run(claude, args...); err != nil {
		return fmt.Errorf("claude %s failed: %v\n%s", strings.Join(args, " "), err, strings.TrimSpace(out))
	}
	a.say("claude: uninstalled %s", pluginID)
	return nil
}

func (a *agentSetup) removeJSONKeys(agent string) error {
	file, keys := a.registration(agent)
	existing, err := readSettings(file)
	if os.IsNotExist(err) {
		a.say("%s: nothing to remove.", agent)
		return nil
	}
	if err != nil {
		return err
	}
	doc := map[string]any{}
	if len(bytes.TrimSpace(existing)) > 0 {
		if err := decodeSettings(existing, &doc); err != nil {
			return fmt.Errorf("%s: %s is not plain JSON (%v); take the %s entry out by hand", agent, file, err, mcpServerName)
		}
	}
	removed := false
	for _, k := range keys {
		parent, ok := lookupKey(doc, k[:len(k)-1])
		if m, isMap := parent.(map[string]any); ok && isMap {
			if _, there := m[k[len(k)-1]]; there {
				delete(m, k[len(k)-1])
				removed = true
			}
		}
	}
	if !removed {
		a.say("%s: nothing to remove.", agent)
		return nil
	}
	if a.dry {
		a.say("# dry run: would take %s out of %s", mcpServerName, file)
		return nil
	}
	data, err := json.MarshalIndent(doc, "", "  ")
	if err != nil {
		return err
	}
	if err := a.writeWithBackup(file, existing, append(data, '\n')); err != nil {
		return err
	}
	a.say("%s: took %s out of %s", agent, mcpServerName, file)
	return nil
}

func (a *agentSetup) removeCodex() error {
	file := a.codexUserFile()
	existing, err := readSettings(file)
	if err != nil && !os.IsNotExist(err) {
		return err
	}
	without, removed, err := dropCodexTable(string(existing))
	if err != nil {
		return fmt.Errorf("codex: %w; take [mcp_servers.%s] out of %s by hand", err, mcpServerName, file)
	}
	if !removed {
		a.say("codex: nothing to remove.")
		return nil
	}
	if a.dry {
		a.say("# dry run: would take [mcp_servers.%s] out of %s", mcpServerName, file)
		return nil
	}
	if err := a.writeWithBackup(file, existing, []byte(without)); err != nil {
		return err
	}
	a.say("codex: took [mcp_servers.%s] out of %s", mcpServerName, file)
	return nil
}

// tomlHeader is a table header on a line of its own; tomlPlain what a table of ours may hold: blank lines, comments and
// one-line keys.
var (
	tomlHeader = regexp.MustCompile(`^\s*\[\[?\s*([^\[\]]+?)\s*\]\]?\s*(#.*)?$`)
	tomlPlain  = regexp.MustCompile(`^\s*(#.*|[A-Za-z0-9_."'-]+\s*=\s*[^\s].*)?$`)
)

func codexTable(line string) (name string, header bool) {
	m := tomlHeader.FindStringSubmatch(line)
	if m == nil {
		return "", false
	}
	return strings.NewReplacer(" ", "", `"`, "", "'", "").Replace(m[1]), true
}

func hasCodexTable(toml string) bool {
	for _, l := range strings.Split(toml, "\n") {
		if name, ok := codexTable(l); ok && name == "mcp_servers."+mcpServerName {
			return true
		}
	}
	return false
}

// dropCodexTable removes the [mcp_servers.beagleterm] table and its sub-tables (its env, say): every line from its header
// to the next table that is not under it. Nothing else changes, comments and order included. This reads lines, not TOML, so
// a file where a line may not be what it looks like - a multi-line string anywhere, a value over several lines in our
// table - is refused rather than guessed at.
func dropCodexTable(toml string) (string, bool, error) {
	if !hasCodexTable(toml) {
		return toml, false, nil
	}
	if strings.Contains(toml, `"""`) || strings.Contains(toml, "'''") {
		return "", false, errors.New("the file has multi-line strings")
	}
	table := "mcp_servers." + mcpServerName
	var out []string
	inside := false
	for _, l := range strings.Split(toml, "\n") {
		if name, ok := codexTable(l); ok {
			inside = name == table || strings.HasPrefix(name, table+".")
		} else if inside && (!tomlPlain.MatchString(l) || strings.Count(l, "[") != strings.Count(l, "]") || strings.Count(l, "{") != strings.Count(l, "}")) {
			return "", false, errors.New("its table holds a value over several lines")
		}
		if !inside {
			out = append(out, l)
		}
	}
	return strings.TrimRight(strings.Join(out, "\n"), "\n") + "\n", true, nil
}
