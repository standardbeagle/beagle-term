package main

import (
	"bytes"
	"embed"
	"encoding/json"
	"errors"
	"fmt"
	"io"
	"io/fs"
	"os"
	"os/exec"
	"path"
	"path/filepath"
	"regexp"
	"runtime"
	"slices"
	"sort"
	"strings"
	"syscall"
	"time"
)

// The agent plugin: the skills and MCP registration that let a coding agent discover what BeagleTerm
// can do. agent-plugin/ is a Claude Code marketplace (.claude-plugin/marketplace.json) holding one
// plugin (beagleterm/), and it is embedded whole, so every bctl carries the plugin that matches
// its own verbs and can write it out on any host - an SSH host with no access to the repository
// included. The repository's root .claude-plugin/marketplace.json points at the same directory, and
// the daemon ships it beside bctl and names it in CLAUDE_CODE_PLUGIN_DIRS
// (AgentPluginEnvironment.cs). One copy of every skill; skill.go's skillText is one of these files.
//
// `plugin install` registers it with Claude Code. `agents setup` does the equivalent for every agent
// CLI: Claude Code gets the plugin; the others (agentCLIs) get the MCP server in their own config and the
// skills in the cross-tool ~/.agents/skills directory.
// Nothing here runs unless the user types it or says yes to it in the window (Settings > Add-ons, the card of AgentSetupOffer).

//go:embed all:agent-plugin
var agentPluginFS embed.FS

const (
	agentPluginRoot = "agent-plugin"
	pluginName      = "beagleterm"
	marketplaceName = "beagleterm"
	pluginID        = pluginName + "@" + marketplaceName
	mcpServerName   = "beagleterm"
)

// agentSetup is everything the setup code reads from the machine, so tests can run it on temp dirs.
type agentSetup struct {
	home, cwd string
	getenv    func(string) string
	lookPath  func(string) (string, error)
	run       func(name string, args ...string) (string, error)
	now       time.Time
	dry       bool
	out       io.Writer
}

// lookPastShims is exec.LookPath, but an agent shim (cmd/agentshim), which stands first on a terminal's PATH whether the agent
// is installed or not, is not the agent.
func lookPastShims(name string) (string, error) {
	for _, dir := range filepath.SplitList(os.Getenv("PATH")) {
		// A relative folder joined with the name can lose its separator ("."), and LookPath then searches all of PATH.
		if !filepath.IsAbs(dir) || strings.EqualFold(filepath.Base(filepath.Dir(dir)), "agent-shim") {
			continue
		}
		if file, err := exec.LookPath(filepath.Join(dir, name)); err == nil {
			return file, nil
		}
	}
	return "", &exec.Error{Name: name, Err: exec.ErrNotFound}
}

// codexNamesItOtherwise finds BeagleTerm's server, or the whole list, in a form the plain table cannot stand beside: TOML refuses
// a file that says the same table twice, and Codex then does not start.
var codexNamesItOtherwise = regexp.MustCompile(`(?m)^\s*(?:mcp_servers\s*=|(?:mcp_servers\s*\.\s*)?["']?` + mcpServerName +
	`["']?\s*[.=]|\[\s*["']?mcp_servers["']?\s*\.\s*["']?` + mcpServerName + `["']?\s*\])`)

const codexFormProblem = "it lists its MCP servers in a form BeagleTerm does not change"

func newAgentSetup(dry bool) *agentSetup {
	home, err := os.UserHomeDir()
	if err != nil {
		fatal(err.Error())
	}
	cwd, err := os.Getwd()
	if err != nil {
		fatal(err.Error())
	}
	return &agentSetup{
		home: home, cwd: cwd, getenv: os.Getenv, lookPath: lookPastShims, now: time.Now(), dry: dry, out: os.Stdout,
		run: func(name string, args ...string) (string, error) {
			b, err := exec.Command(name, args...).CombinedOutput()
			return string(b), err
		},
	}
}

func (a *agentSetup) say(format string, args ...any) { fmt.Fprintf(a.out, format+"\n", args...) }

// pluginFile is one embedded file, by its slash path below agent-plugin/.
type pluginFile struct {
	rel  string
	data []byte
}

func agentPluginFiles() ([]pluginFile, error) {
	var files []pluginFile
	err := fs.WalkDir(agentPluginFS, agentPluginRoot, func(p string, d fs.DirEntry, err error) error {
		if err != nil {
			return err
		}
		if d.IsDir() {
			// The plugin's eval suite (claude plugin eval) is for developing the skills, not for agents to load.
			if p == agentPluginRoot+"/"+pluginName+"/evals" {
				return fs.SkipDir
			}
			return nil
		}
		data, err := agentPluginFS.ReadFile(p)
		if err != nil {
			return err
		}
		files = append(files, pluginFile{rel: strings.TrimPrefix(p, agentPluginRoot+"/"), data: data})
		return nil
	})
	return files, err
}

// pluginSkills returns each skill's directory name and SKILL.md.
func pluginSkills() ([]pluginFile, error) {
	files, err := agentPluginFiles()
	if err != nil {
		return nil, err
	}
	var skills []pluginFile
	prefix := pluginName + "/skills/"
	for _, f := range files {
		if strings.HasPrefix(f.rel, prefix) && path.Base(f.rel) == "SKILL.md" {
			skills = append(skills, pluginFile{rel: path.Dir(strings.TrimPrefix(f.rel, prefix)), data: f.data})
		}
	}
	return skills, nil
}

// defaultMarketplaceDir is where `plugin install` writes the marketplace: a directory of bctl's
// own, never the daemon's install directory (a redeploy clears ~/.beagle-term). BEAGLE_AGENT_PLUGIN_DIR
// overrides it.
func (a *agentSetup) defaultMarketplaceDir() string {
	if d := a.getenv("BEAGLE_AGENT_PLUGIN_DIR"); d != "" {
		return d
	}
	if runtime.GOOS == "windows" {
		if d := a.getenv("LOCALAPPDATA"); d != "" {
			return filepath.Join(d, "BeagleTerm", "agent-marketplace")
		}
	}
	data := a.getenv("XDG_DATA_HOME")
	if data == "" {
		data = filepath.Join(a.home, ".local", "share")
	}
	return filepath.Join(data, "beagleterm", "agent-marketplace")
}

// exportMarketplace writes the embedded marketplace to dir and removes files a previous bctl
// left there that this one does not carry. It refuses a non-empty directory that is not already a
// beagleterm marketplace, so a mistyped --dir cannot prune someone's files. Returns how many files
// it wrote or removed.
func (a *agentSetup) exportMarketplace(dir string) (int, error) {
	files, err := agentPluginFiles()
	if err != nil {
		return 0, err
	}
	if entries, err := os.ReadDir(dir); err == nil && len(entries) > 0 {
		var m struct {
			Name string `json:"name"`
		}
		raw, _ := os.ReadFile(filepath.Join(dir, ".claude-plugin", "marketplace.json"))
		if json.Unmarshal(raw, &m) != nil || m.Name != marketplaceName {
			return 0, fmt.Errorf("%s is not empty and is not a beagleterm marketplace; refusing to write into it", dir)
		}
	}
	want := map[string]bool{}
	changed := 0
	for _, f := range files {
		dst := filepath.Join(dir, filepath.FromSlash(f.rel))
		want[filepath.Clean(dst)] = true
		if cur, err := os.ReadFile(dst); err == nil && bytes.Equal(cur, f.data) {
			continue
		}
		changed++
		if a.dry {
			a.say("# dry run: would write %s", dst)
			continue
		}
		if err := os.MkdirAll(filepath.Dir(dst), 0o755); err != nil {
			return changed, err
		}
		if err := os.WriteFile(dst, f.data, 0o644); err != nil {
			return changed, err
		}
	}
	_ = filepath.WalkDir(dir, func(p string, d fs.DirEntry, err error) error {
		if err != nil || d.IsDir() || want[filepath.Clean(p)] {
			return nil
		}
		changed++
		if a.dry {
			a.say("# dry run: would remove %s (no longer part of the plugin)", p)
			return nil
		}
		return os.Remove(p)
	})
	return changed, nil
}

// ---- Claude Code -------------------------------------------------------------------------------

func (a *agentSetup) claudeConfigDir() string {
	if d := a.getenv("CLAUDE_CONFIG_DIR"); d != "" {
		return d
	}
	return filepath.Join(a.home, ".claude")
}

func (a *agentSetup) claudeSettingsPath(scope string) string {
	switch scope {
	case "project":
		return filepath.Join(a.cwd, ".claude", "settings.json")
	case "local":
		return filepath.Join(a.cwd, ".claude", "settings.local.json")
	}
	return filepath.Join(a.claudeConfigDir(), "settings.json")
}

// setupClaude writes the marketplace out and installs the plugin through Claude Code's own CLI
// (`claude plugin marketplace add` + `claude plugin install`), which is the path Claude Code itself
// verifies. A directory marketplace loads in place, so a later export updates the plugin with no
// reinstall. Without a `claude` on PATH it declares the marketplace and enables the plugin in
// settings.json instead, which Claude Code picks up at its next start.
func (a *agentSetup) setupClaude(scope, dir string) error {
	if scope != "user" && scope != "project" && scope != "local" {
		return fmt.Errorf("claude: --scope must be user, project or local")
	}
	n, err := a.exportMarketplace(dir)
	if err != nil {
		return err
	}
	if n == 0 {
		a.say("claude: the marketplace at %s is current.", dir)
	} else if !a.dry {
		a.say("claude: wrote the marketplace to %s (%d file(s) changed).", dir, n)
	}
	if scope == "project" {
		a.say("claude: note - a project-scope entry records this machine's path (%s); --scope local keeps it out of the repository.", dir)
	}
	if claude, err := a.lookPath("claude"); err == nil {
		steps := [][]string{
			{"plugin", "marketplace", "add", dir, "--scope", scope},
			{"plugin", "install", pluginID, "--scope", scope},
		}
		for _, args := range steps {
			if a.dry {
				a.say("# dry run: would run claude %s", strings.Join(args, " "))
				continue
			}
			out, err := a.run(claude, args...)
			if err != nil {
				return fmt.Errorf("claude %s failed: %v\n%s", strings.Join(args, " "), err, strings.TrimSpace(out))
			}
			a.say("claude: %s", lastLine(out))
		}
		return nil
	}
	a.say("claude: 'claude' is not on PATH; declaring the plugin in settings instead.")
	settings := a.claudeSettingsPath(scope)
	err = a.mergeJSONFile("claude", settings, []jsonEntry{
		{keys: []string{"extraKnownMarketplaces", marketplaceName}, value: map[string]any{
			"source": map[string]any{"source": "directory", "path": dir}}},
		{keys: []string{"enabledPlugins", pluginID}, value: true},
	})
	if err == nil && !a.dry {
		a.say("claude: if /plugin does not list %s at the next start, run: claude plugin install %s", pluginID, pluginID)
	}
	return err
}

func lastLine(s string) string {
	lines := strings.Split(strings.TrimSpace(s), "\n")
	return strings.TrimSpace(lines[len(lines)-1])
}

// ---- JSON config merging -------------------------------------------------------------------------

type jsonEntry struct {
	keys  []string
	value any
	// older are the same entry as earlier releases wrote it. A key holding exactly one of them is ours, not
	// the user's, and is rewritten to value.
	older []any
}

// mergeJSONFile sets each entry's nested key in a JSON file when it is absent. A key that is already
// there with the same value is a no-op; one with a different value is the user's and is left alone
// (and reported). The file is backed up before it is rewritten, and comments - which plain JSON
// cannot round-trip - are refused rather than lost.
func (a *agentSetup) mergeJSONFile(agent, file string, entries []jsonEntry) error {
	existing, err := readSettings(file)
	if err != nil && !os.IsNotExist(err) {
		return err
	}
	doc := map[string]any{}
	if len(bytes.TrimSpace(existing)) > 0 {
		if err := decodeSettings(existing, &doc); err != nil {
			return fmt.Errorf("%s: %s is not plain JSON (%v); add the entries by hand (bctl agents setup --dry-run shows them)", agent, file, err)
		}
	}
	var added []string
	for _, e := range entries {
		name := strings.Join(e.keys, ".")
		parent := doc
		ok := true
		for _, k := range e.keys[:len(e.keys)-1] {
			next, isMap := parent[k].(map[string]any)
			if parent[k] != nil && !isMap {
				return fmt.Errorf("%s: %s has a %q that is not an object; edit it by hand", agent, file, k)
			}
			if next == nil {
				next = map[string]any{}
				parent[k] = next
			}
			parent = next
		}
		last := e.keys[len(e.keys)-1]
		if cur, present := parent[last]; present {
			ok = false
			if slices.ContainsFunc(e.older, func(o any) bool { return jsonEqual(cur, o) }) {
				parent[last] = e.value
				how := " (brought up to date)"
				if was, _ := json.Marshal(cur); bytes.Contains(was, []byte(`"`+legacyCLIName+`"`)) {
					how = " (" + legacyCLIName + " -> " + cliName + ")"
				}
				added = append(added, name+how)
				continue
			}
			if jsonEqual(cur, e.value) {
				a.say("%s: %s already has %s.", agent, file, name)
			} else {
				a.say("%s: %s already sets %s differently; left as is.", agent, file, name)
			}
		}
		if ok {
			parent[last] = e.value
			added = append(added, name)
		}
	}
	if len(added) == 0 {
		return nil
	}
	merged, err := json.MarshalIndent(doc, "", "  ")
	if err != nil {
		return err
	}
	merged = append(merged, '\n')
	if a.dry {
		a.say("# dry run: would write %s (adding %s)\n%s", file, strings.Join(added, ", "), merged)
		return nil
	}
	if err := a.writeWithBackup(file, existing, merged); err != nil {
		return err
	}
	a.say("%s: added %s to %s", agent, strings.Join(added, ", "), file)
	return nil
}

func jsonEqual(x, y any) bool {
	bx, _ := json.Marshal(x)
	by, _ := json.Marshal(y)
	return bytes.Equal(bx, by)
}

// maxSettingsBytes bounds an agent's settings file: a real one is a few KB.
const maxSettingsBytes = 4 << 20

// readSettings reads an agent's settings file: a regular file (a pipe would never end) of at most maxSettingsBytes.
func readSettings(file string) ([]byte, error) {
	// Opened without waiting for a pipe's other end, and judged by what was opened, not by what the path named before.
	f, err := os.OpenFile(file, os.O_RDONLY|syscall.O_NONBLOCK, 0)
	if err != nil {
		return nil, err
	}
	defer f.Close()
	info, err := f.Stat()
	if err != nil {
		return nil, err
	}
	if !info.Mode().IsRegular() {
		return nil, fmt.Errorf("%s is not a regular file", file)
	}
	data, err := io.ReadAll(io.LimitReader(f, maxSettingsBytes+1))
	if err != nil {
		return nil, err
	}
	if len(data) > maxSettingsBytes {
		return nil, fmt.Errorf("%s is larger than %d MB", file, maxSettingsBytes>>20)
	}
	return data, nil
}

// writeWithBackup saves a non-empty previous file as <file>.beagle-bak-<time>, then writes.
func (a *agentSetup) writeWithBackup(file string, existing, data []byte) error {
	if err := os.MkdirAll(filepath.Dir(file), 0o755); err != nil {
		return err
	}
	// Somebody else's edit since it was read (the agent itself, a second bctl) is never written over.
	if now, err := readSettings(file); err != nil && !os.IsNotExist(err) {
		return err
	} else if !bytes.Equal(now, existing) {
		return fmt.Errorf("%s changed while it was being edited, so nothing was written; try again", file)
	}
	if len(existing) > 0 {
		backup := file + ".beagle-bak-" + a.now.Format("20060102-150405")
		if err := os.WriteFile(backup, existing, 0o600); err != nil {
			return fmt.Errorf("could not save a backup of %s, so nothing was changed: %w", file, err)
		}
		a.say("Saved the previous file as %s", backup)
	}
	return os.WriteFile(file, data, 0o644)
}

// ---- Codex, opencode, Gemini CLI, Copilot CLI --------------------------------------------------

// installSkills copies every plugin skill to <base>/.agents/skills/<name>/SKILL.md, the Agent Skills
// location Codex, opencode, Gemini CLI and Copilot CLI all read. A skill the user changed is backed
// up before it is replaced.
func (a *agentSetup) installSkills(base string) error {
	skills, err := pluginSkills()
	if err != nil {
		return err
	}
	var wrote, same int
	for _, s := range skills {
		file := filepath.Join(base, ".agents", "skills", s.rel, "SKILL.md")
		existing, err := os.ReadFile(file)
		if err != nil && !os.IsNotExist(err) {
			return err
		}
		if bytes.Equal(existing, s.data) {
			same++
			continue
		}
		wrote++
		if a.dry {
			a.say("# dry run: would write %s", file)
			continue
		}
		if err := a.writeWithBackup(file, existing, s.data); err != nil {
			return err
		}
	}
	dir := filepath.Join(base, ".agents", "skills")
	if err := retireLegacySkill(dir, a.dry, a.now, a.say); err != nil {
		return err
	}
	if wrote == 0 {
		a.say("skills: all %d are current in %s.", same, dir)
	} else if !a.dry {
		a.say("skills: wrote %d skill(s) to %s.", wrote, dir)
	}
	return nil
}

func (a *agentSetup) setupCodex(scope string) error {
	file := filepath.Join(a.cwd, ".codex", "config.toml")
	if scope == "user" {
		file = a.codexUserFile()
	} else {
		a.say("codex: note - Codex reads a project's .codex/config.toml only once the project is trusted.")
	}
	existing, err := readSettings(file)
	if err != nil && !os.IsNotExist(err) {
		return err
	}
	if strings.Contains(string(existing), "[mcp_servers."+mcpServerName+"]") {
		renamed, changed := updateCodexTable(string(existing))
		if !changed {
			a.say("codex: %s already has [mcp_servers.%s].", file, mcpServerName)
			return nil
		}
		if a.dry {
			a.say("# dry run: would bring [mcp_servers.%s] in %s up to date", mcpServerName, file)
			return nil
		}
		if err := a.writeWithBackup(file, existing, []byte(renamed)); err != nil {
			return err
		}
		a.say("codex: brought [mcp_servers.%s] in %s up to date; it now runs %s", mcpServerName, file, cliName)
		return nil
	}
	if codexNamesItOtherwise.Match(existing) {
		// The reason is the last line: that is the one Settings > Add-ons shows.
		return fmt.Errorf("to add it yourself:\n%s\n%s: %s", codexBlock(), file, codexFormProblem)
	}
	block := codexBlock()
	// A table may follow anything, so appending never changes what the file already says.
	merged := string(existing)
	if merged != "" {
		if !strings.HasSuffix(merged, "\n") {
			merged += "\n"
		}
		merged += "\n"
	}
	merged += block
	if a.dry {
		a.say("# dry run: would append to %s\n%s", file, block)
		return nil
	}
	if err := a.writeWithBackup(file, existing, []byte(merged)); err != nil {
		return err
	}
	a.say("codex: added [mcp_servers.%s] to %s", mcpServerName, file)
	return nil
}

// codexVars is the line that has Codex pass the terminal's variables on: it starts a server with few of its own choice.
func codexVars() string { return `env_vars = ["` + strings.Join(terminalVars, `", "`) + `"]` }

// codexBlock is the table setup appends.
func codexBlock() string {
	return "[mcp_servers." + mcpServerName + "]\ncommand = \"" + cliName + "\"\nargs = [\"mcp\"]\n" + codexVars() + "\n"
}

// updateCodexTable brings the [mcp_servers.beagleterm] table an older release appended up to date: the tool's old name, and a
// table that is only its two lines gets codexVars. Anything else in the file, and a table the user changed, is left as it is.
func updateCodexTable(toml string) (string, bool) {
	lines := strings.Split(toml, "\n")
	start := slices.IndexFunc(lines, func(l string) bool { return strings.TrimSpace(l) == "[mcp_servers."+mcpServerName+"]" })
	if start < 0 {
		return toml, false
	}
	end := len(lines)
	if next := slices.IndexFunc(lines[start+1:], func(l string) bool { return strings.HasPrefix(strings.TrimSpace(l), "[") }); next >= 0 {
		end = start + 1 + next
	}
	changed, args, other, last := false, false, false, start
	for i := start + 1; i < end; i++ {
		switch t := strings.ReplaceAll(strings.TrimSpace(lines[i]), " ", ""); t {
		case "":
			continue
		case `command="` + legacyCLIName + `"`:
			lines[i], changed = `command = "`+cliName+`"`, true
		case `command="` + cliName + `"`:
		case `args=["mcp"]`:
			args = true
		default:
			other = true
		}
		last = i
	}
	if args && !other {
		lines, changed = slices.Insert(lines, last+1, codexVars()), true
	}
	return strings.Join(lines, "\n"), changed
}

func (a *agentSetup) setupOpencode(scope string) error {
	dir := a.cwd
	if scope == "user" {
		dir = a.opencodeUserDir()
	}
	file := opencodeFile(dir)
	// opencode accepts mcp.<name> (older, still read) and mcp.servers.<name>; follow the file.
	keys := []string{"mcp", mcpServerName}
	entry := func(cli string) any {
		return map[string]any{"type": "local", "command": []any{cli, "mcp"}, "enabled": true}
	}
	var doc map[string]any
	if raw, err := readSettings(file); err == nil && json.Unmarshal(raw, &doc) == nil {
		if mcp, _ := doc["mcp"].(map[string]any); mcp != nil {
			if _, nested := mcp["servers"].(map[string]any); nested {
				keys = []string{"mcp", "servers", mcpServerName}
				entry = func(cli string) any { return map[string]any{"type": "local", "command": []any{cli, "mcp"}} }
			}
		}
	}
	entries := []jsonEntry{{keys: keys, value: entry(cliName), older: []any{entry(legacyCLIName)}}}
	if _, err := os.Stat(file); os.IsNotExist(err) {
		entries = append([]jsonEntry{{keys: []string{"$schema"}, value: "https://opencode.ai/config.json"}}, entries...)
	}
	return a.mergeJSONFile("opencode", file, entries)
}

func copilotEntry() map[string]any {
	return map[string]any{"type": "local", "command": cliName, "args": []any{"mcp"}, "tools": []any{"*"}}
}

func (a *agentSetup) setupCopilot(scope string) error {
	// Project scope uses .github/mcp.json, not .mcp.json: Claude Code reads .mcp.json too, and this
	// entry is in Copilot's dialect.
	file := filepath.Join(a.cwd, ".github", "mcp.json")
	if scope == "user" {
		file = a.copilotUserFile()
	}
	return a.mergeJSONFile("copilot", file, []jsonEntry{
		{keys: []string{"mcpServers", mcpServerName},
			value: copilotEntry(),
			older: []any{map[string]any{"type": "local", "command": legacyCLIName, "args": []any{"mcp"}, "tools": []any{"*"}}}},
	})
}

// setupAgents registers BeagleTerm with each named agent CLI. Scope is user or project (claude also
// takes local). Every agent but claude also gets the skills in .agents/skills, once.
func (a *agentSetup) setupAgents(agents []string, scope, dir string) error {
	if scope != "user" && scope != "project" && scope != "local" {
		return fmt.Errorf("--scope must be user or project (claude also takes local)")
	}
	var errs []error
	skillsDone := false
	for _, agent := range agents {
		if scope == "local" && agent != "claude" {
			errs = append(errs, fmt.Errorf("%s: --scope local is Claude Code only", agent))
			continue
		}
		c, known := agentCLIOf(agent)
		err := fmt.Errorf("unknown agent %q (known: %s, all)", agent, strings.Join(knownAgents, ", "))
		if known {
			err = c.setup(a, scope, dir)
		}
		if err == nil && agent != "claude" && c.userFile != nil && !skillsDone {
			base := a.cwd
			if scope == "user" {
				base = a.home
			}
			err = a.installSkills(base)
			skillsDone = err == nil
		}
		if err != nil {
			errs = append(errs, err)
		}
	}
	return errors.Join(errs...)
}

// parseAgents reads --agent a,b / --agent all.
func parseAgents(v string) []string {
	if v == "" || v == "all" {
		return append([]string(nil), knownAgents...)
	}
	var out []string
	seen := map[string]bool{}
	for _, s := range strings.Split(v, ",") {
		s = strings.ToLower(strings.TrimSpace(s))
		if s != "" && !seen[s] {
			seen[s] = true
			out = append(out, s)
		}
	}
	return out
}

// ---- commands ------------------------------------------------------------------------------------

func cmdPlugin(args []string) {
	const usage = "Usage: bctl plugin install [--scope user|project|local] [--dir <path>] [--dry-run]\n" +
		"       bctl plugin export [--dir <path>] [--dry-run]\n" +
		"       bctl plugin path | list"
	if len(args) == 0 {
		fatal(usage)
	}
	a := newAgentSetup(hasFlag(args[1:], "--dry-run"))
	dir := flagValue(args[1:], "--dir")
	if dir == "" {
		dir = a.defaultMarketplaceDir()
	}
	switch args[0] {
	case "path":
		fmt.Println(dir)
	case "list":
		files, err := agentPluginFiles()
		if err != nil {
			fatal(err.Error())
		}
		names := make([]string, 0, len(files))
		for _, f := range files {
			names = append(names, f.rel)
		}
		sort.Strings(names)
		fmt.Println(strings.Join(names, "\n"))
	case "export":
		n, err := a.exportMarketplace(dir)
		if err != nil {
			fatal(err.Error())
		}
		if !a.dry {
			a.say("Wrote the beagleterm marketplace to %s (%d file(s) changed). Add it with: claude plugin marketplace add %s", dir, n, dir)
		}
	case "install":
		scope := flagValue(args[1:], "--scope")
		if scope == "" {
			scope = "user"
		}
		if err := a.setupClaude(scope, dir); err != nil {
			fatal(err.Error())
		}
	default:
		fatal(usage)
	}
}

func cmdAgents(args []string) {
	usage := "Usage: bctl agents setup --agent <" + strings.Join(knownAgents, "|") + "|all>[,...] [--scope user|project] [--dry-run]\n" +
		"       bctl agents remove --agent <" + strings.Join(knownAgents, "|") + ">[,...] [--dry-run]\n" +
		"       bctl agents status [--json]"
	if len(args) == 0 {
		fatal(usage)
	}
	switch args[0] {
	case "status":
		printAgentStatus(newAgentSetup(true).status(), hasFlag(args[1:], "--json"), os.Stdout)
		return
	case "remove":
		names, dry, err := parseAgentsRemove(args[1:])
		if err != nil {
			fatal(err.Error() + "\n" + usage)
		}
		if err := newAgentSetup(dry).removeAgents(names); err != nil {
			fatal(err.Error())
		}
		return
	case "setup":
	default:
		fatal(usage)
	}
	rest := args[1:]
	agentFlag := flagValue(rest, "--agent")
	if agentFlag == "" {
		a := newAgentSetup(true)
		var found []string
		for _, n := range knownAgents {
			if _, err := a.lookPath(n); err == nil {
				found = append(found, n)
			}
		}
		fatal(usage + "\nAgent CLIs on this PATH: " + strings.Join(found, ", ") +
			"\nNothing is written without --agent; add --dry-run to see the changes first.")
	}
	scope := flagValue(rest, "--scope")
	if scope == "" {
		scope = "user"
	}
	a := newAgentSetup(hasFlag(rest, "--dry-run"))
	dir := flagValue(rest, "--dir")
	if dir == "" {
		dir = a.defaultMarketplaceDir()
	}
	if err := a.setupAgents(parseAgents(agentFlag), scope, dir); err != nil {
		fatal(err.Error())
	}
}
