package main

import (
	"bytes"
	"encoding/json"
	"errors"
	"os"
	"os/exec"
	"path/filepath"
	"regexp"
	"runtime"
	"strings"
	"testing"
	"time"
)

// ---- the embedded plugin is well formed and agrees with the CLI ----------------------------------

func embedded(t *testing.T, rel string) []byte {
	t.Helper()
	b, err := agentPluginFS.ReadFile(agentPluginRoot + "/" + rel)
	if err != nil {
		t.Fatalf("embedded %s: %v", rel, err)
	}
	return b
}

type marketplaceDoc struct {
	Name  string `json:"name"`
	Owner struct {
		Name string `json:"name"`
	} `json:"owner"`
	Description string `json:"description"`
	Plugins     []struct {
		Name        string `json:"name"`
		Source      string `json:"source"`
		Description string `json:"description"`
	} `json:"plugins"`
}

var kebab = regexp.MustCompile(`^[a-z0-9]+(-[a-z0-9]+)*$`)

func parseMarketplace(t *testing.T, raw []byte, what string) marketplaceDoc {
	t.Helper()
	var m marketplaceDoc
	if err := json.Unmarshal(raw, &m); err != nil {
		t.Fatalf("%s: %v", what, err)
	}
	if m.Name != marketplaceName || m.Owner.Name == "" || len(m.Plugins) != 1 {
		t.Fatalf("%s: want name %q, an owner and one plugin, got %+v", what, marketplaceName, m)
	}
	p := m.Plugins[0]
	if p.Name != pluginName || !strings.HasPrefix(p.Source, "./") || strings.Contains(p.Source, "..") || p.Description == "" {
		t.Fatalf("%s: bad plugin entry %+v", what, p)
	}
	return m
}

func TestEmbeddedMarketplaceAndPluginManifests(t *testing.T) {
	m := parseMarketplace(t, embedded(t, ".claude-plugin/marketplace.json"), "embedded marketplace.json")
	src := strings.TrimPrefix(m.Plugins[0].Source, "./")
	var p struct {
		Name        string `json:"name"`
		Version     string `json:"version"`
		Description string `json:"description"`
		Author      struct {
			Name string `json:"name"`
		} `json:"author"`
	}
	if err := json.Unmarshal(embedded(t, src+"/.claude-plugin/plugin.json"), &p); err != nil {
		t.Fatalf("plugin.json: %v", err)
	}
	if p.Name != pluginName || !kebab.MatchString(p.Name) || p.Description == "" || p.Author.Name == "" ||
		!regexp.MustCompile(`^\d+\.\d+\.\d+$`).MatchString(p.Version) {
		t.Fatalf("plugin.json needs a kebab-case name, semver version, description and author: %+v", p)
	}

	var mcp struct {
		MCPServers map[string]struct {
			Command string   `json:"command"`
			Args    []string `json:"args"`
		} `json:"mcpServers"`
	}
	if err := json.Unmarshal(embedded(t, src+"/.mcp.json"), &mcp); err != nil {
		t.Fatalf(".mcp.json: %v", err)
	}
	s, ok := mcp.MCPServers[mcpServerName]
	if !ok || s.Command != "bctl" || strings.Join(s.Args, " ") != "mcp" || len(mcp.MCPServers) != 1 {
		t.Fatalf(".mcp.json must start exactly `bctl mcp` as %q: %+v", mcpServerName, mcp)
	}
}

// The repository's own marketplace (for `claude plugin marketplace add <checkout>`) must point at the
// embedded plugin, not at a second copy.
func TestRepositoryMarketplacePointsAtTheEmbeddedPlugin(t *testing.T) {
	raw, err := os.ReadFile(filepath.Join("..", "..", ".claude-plugin", "marketplace.json"))
	if err != nil {
		t.Fatalf("repository marketplace: %v", err)
	}
	root := parseMarketplace(t, raw, "repository marketplace.json")
	if root.Plugins[0].Source != "./tools/bctl/agent-plugin/beagleterm" {
		t.Fatalf("repository marketplace must use the embedded plugin, got source %q", root.Plugins[0].Source)
	}
	emb := parseMarketplace(t, embedded(t, ".claude-plugin/marketplace.json"), "embedded")
	if root.Plugins[0].Description != emb.Plugins[0].Description {
		t.Fatal("the two marketplaces describe the plugin differently; keep the entries in step")
	}
}

func frontMatter(t *testing.T, name string, doc []byte) map[string]string {
	t.Helper()
	text := string(doc)
	if !strings.HasPrefix(text, "---\n") {
		t.Fatalf("%s: no front matter", name)
	}
	end := strings.Index(text[4:], "\n---\n")
	if end < 0 {
		t.Fatalf("%s: unterminated front matter", name)
	}
	fm := map[string]string{}
	for _, l := range strings.Split(text[4:4+end], "\n") {
		if k, v, ok := strings.Cut(l, ":"); ok {
			fm[strings.TrimSpace(k)] = strings.TrimSpace(v)
		}
	}
	return fm
}

func TestEverySkillHasAValidFrontMatterNamedForItsDirectory(t *testing.T) {
	skills, err := pluginSkills()
	if err != nil {
		t.Fatal(err)
	}
	want := []string{"bctl", "beagleterm-actions", "beagleterm-agent-teams", "beagleterm-backlog", "beagleterm-browser", "beagleterm-catch-up", "beagleterm-desktops", "beagleterm-fleet", "beagleterm-interview", "beagleterm-messaging",
		"beagleterm-notices", "beagleterm-operations", "beagleterm-secrets", "beagleterm-surfaces", "beagleterm-terminals", "beagleterm-widgets", "beagleterm-window"}
	var got []string
	for _, s := range skills {
		got = append(got, s.rel)
		fm := frontMatter(t, s.rel, s.data)
		// The Agent Skills spec: name matches the directory, lowercase-hyphen, <= 64; description <= 1024.
		if fm["name"] != s.rel || !kebab.MatchString(s.rel) || len(s.rel) > 64 {
			t.Errorf("%s: front matter name %q must equal the directory name", s.rel, fm["name"])
		}
		if d := fm["description"]; len(d) < 80 || len(d) > 1024 || !strings.Contains(d, "Use when") {
			t.Errorf("%s: description must say what and \"Use when\", 80-1024 chars (has %d)", s.rel, len(d))
		}
		if bytes.Contains(s.data, []byte("\r\n")) {
			t.Errorf("%s: CRLF line endings", s.rel)
		}
	}
	if strings.Join(got, ",") != strings.Join(want, ",") {
		t.Fatalf("skills = %v, want %v", got, want)
	}
}

// skillText (skill print|install) is the plugin's overview skill, not a second copy of it.
func TestSkillTextIsThePluginsOverviewSkill(t *testing.T) {
	if string(embedded(t, pluginName+"/skills/bctl/SKILL.md")) != skillText {
		t.Fatal("skillText differs from the plugin's skills/bctl/SKILL.md")
	}
}

// Verbs a skill teaches that the CLI does not have yet, each with the work that adds it. Shrink-only:
// an entry whose verb exists fails the test below, so it is removed when the work lands.
var pendingVerbs = map[string]string{}
var pendingMCPTools = map[string]string{}

// Every `bctl <verb>` a skill teaches is a command bctl dispatches (the commands table), and every MCP tool it
// names is one `bctl mcp` lists: the skills are instructions an agent follows literally.
func TestSkillsTeachOnlyCommandsAndToolsThatExist(t *testing.T) {
	verbs := map[string]bool{}
	for _, c := range commands {
		verbs[c.name] = true
		for _, a := range c.aliases {
			verbs[a] = true
		}
	}
	tools := map[string]bool{}
	for _, tool := range mcpTools() {
		tools[tool.Name] = true
	}
	for verb := range pendingVerbs {
		if verbs[verb] {
			t.Errorf("bctl %s exists now: remove it from pendingVerbs", verb)
		}
	}
	for tool := range pendingMCPTools {
		if tools[tool] {
			t.Errorf("MCP tool %s exists now: remove it from pendingMCPTools", tool)
		}
	}

	// Commands are taught in code: indented code lines and `inline code`, never prose.
	codeSpan := regexp.MustCompile("`([^`]+)`")
	verbRe := regexp.MustCompile(`(?:^|\s)bctl ([a-z][a-z-]*)`)
	toolRe := regexp.MustCompile("`((?:beagleterm|terminal|operation|browser|powershell|widget|gui|run|process|message|surface|note|secret|desktop|interview|editor|viewer|panel|chat|overlay|dock|events|fleet|http|check|checks|templates|notice|activity|backlog|status|serve|action)_[a-z_]+)`")
	skills, err := pluginSkills()
	if err != nil {
		t.Fatal(err)
	}
	for _, s := range skills {
		body := string(s.data)
		var code []string
		for _, l := range strings.Split(body, "\n") {
			if strings.HasPrefix(l, "    ") {
				code = append(code, strings.TrimSpace(l))
			}
		}
		for _, m := range codeSpan.FindAllStringSubmatch(body, -1) {
			code = append(code, m[1])
		}
		for _, snippet := range code {
			for _, m := range verbRe.FindAllStringSubmatch(snippet, -1) {
				if v := m[1]; !verbs[v] && pendingVerbs[v] == "" {
					t.Errorf("%s teaches `bctl %s`, which bctl does not dispatch", s.rel, v)
				}
			}
		}
		for _, m := range toolRe.FindAllStringSubmatch(body, -1) {
			if tool := m[1]; !tools[tool] && pendingMCPTools[tool] == "" {
				t.Errorf("%s names MCP tool %s, which bctl mcp does not list", s.rel, tool)
			}
		}
	}
}

// ---- export and setup, on temp dirs ---------------------------------------------------------------

type fakeRun struct{ calls []string }

func newTestSetup(t *testing.T, env map[string]string, claudeOnPath bool) (*agentSetup, *fakeRun, *bytes.Buffer) {
	t.Helper()
	root := t.TempDir()
	home, cwd := filepath.Join(root, "home"), filepath.Join(root, "project")
	for _, d := range []string{home, cwd} {
		if err := os.MkdirAll(d, 0o755); err != nil {
			t.Fatal(err)
		}
	}
	fr := &fakeRun{}
	out := &bytes.Buffer{}
	return &agentSetup{
		home: home, cwd: cwd, now: time.Date(2026, 11, 22, 9, 0, 0, 0, time.UTC), out: out,
		getenv: func(k string) string { return env[k] },
		lookPath: func(name string) (string, error) {
			if name == "claude" && claudeOnPath {
				return "/bin/claude", nil
			}
			return "", errors.New("not found")
		},
		run: func(name string, args ...string) (string, error) {
			fr.calls = append(fr.calls, name+" "+strings.Join(args, " "))
			return "ok\n", nil
		},
	}, fr, out
}

func countFiles(t *testing.T, dir string) int {
	t.Helper()
	n := 0
	_ = filepath.WalkDir(dir, func(_ string, d os.DirEntry, err error) error {
		if err == nil && !d.IsDir() {
			n++
		}
		return nil
	})
	return n
}

func TestExportWritesTheWholeMarketplaceOnceAndPrunesWhatItNoLongerCarries(t *testing.T) {
	a, _, _ := newTestSetup(t, nil, false)
	dir := filepath.Join(a.home, "mkt")
	files, _ := agentPluginFiles()

	n, err := a.exportMarketplace(dir)
	if err != nil || n != len(files) || countFiles(t, dir) != len(files) {
		t.Fatalf("first export: n=%d err=%v files=%d want %d", n, err, countFiles(t, dir), len(files))
	}
	got, _ := os.ReadFile(filepath.Join(dir, "beagleterm", "skills", "bctl", "SKILL.md"))
	if string(got) != skillText {
		t.Fatal("exported overview skill differs from skillText")
	}
	if n, _ := a.exportMarketplace(dir); n != 0 {
		t.Fatalf("second export changed %d files", n)
	}
	stale := filepath.Join(dir, "beagleterm", "skills", "retired", "SKILL.md")
	_ = os.MkdirAll(filepath.Dir(stale), 0o755)
	_ = os.WriteFile(stale, []byte("old"), 0o644)
	if n, _ := a.exportMarketplace(dir); n != 1 {
		t.Fatalf("stale file not pruned (n=%d)", n)
	}
	if _, err := os.Stat(stale); !os.IsNotExist(err) {
		t.Fatal("stale skill survived the export")
	}
}

func TestExportRefusesAForeignDirectoryAndDryRunWritesNothing(t *testing.T) {
	a, _, _ := newTestSetup(t, nil, false)
	foreign := filepath.Join(a.home, "docs")
	_ = os.MkdirAll(foreign, 0o755)
	_ = os.WriteFile(filepath.Join(foreign, "notes.txt"), []byte("mine"), 0o644)
	if _, err := a.exportMarketplace(foreign); err == nil || !strings.Contains(err.Error(), "refusing") {
		t.Fatalf("export into a foreign directory: %v", err)
	}
	if b, _ := os.ReadFile(filepath.Join(foreign, "notes.txt")); string(b) != "mine" {
		t.Fatal("foreign file was touched")
	}

	a.dry = true
	dir := filepath.Join(a.home, "mkt")
	if n, err := a.exportMarketplace(dir); err != nil || n == 0 {
		t.Fatalf("dry export: n=%d err=%v", n, err)
	}
	if _, err := os.Stat(dir); !os.IsNotExist(err) {
		t.Fatal("dry run created the directory")
	}
}

func TestDefaultMarketplaceDirHonoursTheOverrideAndXDG(t *testing.T) {
	a, _, _ := newTestSetup(t, map[string]string{"BEAGLE_AGENT_PLUGIN_DIR": "/x/mkt"}, false)
	if a.defaultMarketplaceDir() != "/x/mkt" {
		t.Fatal("BEAGLE_AGENT_PLUGIN_DIR ignored")
	}
	a.getenv = func(k string) string {
		return map[string]string{"XDG_DATA_HOME": "/data", "LOCALAPPDATA": `C:\L`}[k]
	}
	d := a.defaultMarketplaceDir()
	if !strings.HasSuffix(d, filepath.Join("beagleterm", "agent-marketplace")) &&
		!strings.HasSuffix(d, filepath.Join("BeagleTerm", "agent-marketplace")) {
		t.Fatalf("unexpected default %q", d)
	}
	if strings.Contains(d, ".beagle-term") {
		t.Fatal("must never write into the daemon's install directory, which a redeploy clears")
	}
}

func TestPluginInstallUsesTheClaudeCLIWhenPresent(t *testing.T) {
	a, fr, _ := newTestSetup(t, nil, true)
	dir := filepath.Join(a.home, "mkt")
	if err := a.setupClaude("user", dir); err != nil {
		t.Fatal(err)
	}
	want := []string{
		"/bin/claude plugin marketplace add " + dir + " --scope user",
		"/bin/claude plugin install beagleterm@beagleterm --scope user",
	}
	if strings.Join(fr.calls, "\n") != strings.Join(want, "\n") {
		t.Fatalf("calls:\n%s\nwant:\n%s", strings.Join(fr.calls, "\n"), strings.Join(want, "\n"))
	}
	if _, err := os.Stat(a.claudeSettingsPath("user")); !os.IsNotExist(err) {
		t.Fatal("with the CLI available, settings.json is the CLI's to write")
	}
	if err := a.setupClaude("global", dir); err == nil {
		t.Fatal("an unknown scope was accepted")
	}

	fr.calls = nil
	a.dry = true
	if err := a.setupClaude("project", dir); err != nil || len(fr.calls) != 0 {
		t.Fatalf("dry run ran commands: %v %v", fr.calls, err)
	}
}

func TestPluginInstallWithoutClaudeDeclaresThePluginInSettingsIdempotently(t *testing.T) {
	cfg := t.TempDir()
	a, _, out := newTestSetup(t, map[string]string{"CLAUDE_CONFIG_DIR": cfg}, false)
	settings := filepath.Join(cfg, "settings.json")
	_ = os.WriteFile(settings, []byte(`{"theme":"dark","enabledPlugins":{"other@x":true}}`), 0o644)
	dir := filepath.Join(a.home, "mkt")
	if err := a.setupClaude("user", dir); err != nil {
		t.Fatal(err)
	}
	var doc map[string]any
	raw, _ := os.ReadFile(settings)
	if err := json.Unmarshal(raw, &doc); err != nil {
		t.Fatal(err)
	}
	src := doc["extraKnownMarketplaces"].(map[string]any)["beagleterm"].(map[string]any)["source"].(map[string]any)
	enabled := doc["enabledPlugins"].(map[string]any)
	if src["source"] != "directory" || src["path"] != dir || enabled[pluginID] != true || enabled["other@x"] != true || doc["theme"] != "dark" {
		t.Fatalf("settings not merged as expected: %s", raw)
	}
	if b, err := os.ReadFile(settings + ".beagle-bak-20261122-090000"); err != nil || !strings.Contains(string(b), "theme") {
		t.Fatal("previous settings were not backed up")
	}

	out.Reset()
	a.now = a.now.Add(time.Hour)
	if err := a.setupClaude("user", dir); err != nil {
		t.Fatal(err)
	}
	if after, _ := os.ReadFile(settings); !bytes.Equal(after, raw) {
		t.Fatal("a second install rewrote settings")
	}
	if _, err := os.Stat(settings + ".beagle-bak-20261122-100000"); !os.IsNotExist(err) {
		t.Fatal("a no-op install made a backup")
	}
}

func TestMergeLeavesAUsersDifferentValueAndRefusesCommentedJSON(t *testing.T) {
	a, _, out := newTestSetup(t, nil, false)
	file := filepath.Join(a.home, ".gemini", "settings.json")
	_ = os.MkdirAll(filepath.Dir(file), 0o755)
	_ = os.WriteFile(file, []byte(`{"mcpServers":{"beagleterm":{"command":"/opt/bctl","args":["mcp"]}}}`), 0o644)
	if err := a.setupGemini("user"); err != nil {
		t.Fatal(err)
	}
	if b, _ := os.ReadFile(file); !strings.Contains(string(b), "/opt/bctl") || !strings.Contains(out.String(), "differently") {
		t.Fatalf("a user's own entry was replaced: %s / %s", b, out)
	}

	jsonc := filepath.Join(a.cwd, "opencode.jsonc")
	_ = os.WriteFile(jsonc, []byte("{\n  // mine\n  \"theme\": \"x\"\n}\n"), 0o644)
	if err := a.setupOpencode("project"); err == nil || !strings.Contains(err.Error(), "not plain JSON") {
		t.Fatalf("commented JSONC must be refused, not rewritten: %v", err)
	}
	if b, _ := os.ReadFile(jsonc); !strings.Contains(string(b), "// mine") {
		t.Fatal("JSONC was rewritten")
	}
}

func TestCodexAppendsItsTableOnceAndKeepsTheRestOfTheFile(t *testing.T) {
	codexHome := t.TempDir()
	a, _, _ := newTestSetup(t, map[string]string{"CODEX_HOME": codexHome}, false)
	file := filepath.Join(codexHome, "config.toml")
	orig := "model = \"o5\"\n[projects.'c:\\x']\ntrust_level = \"trusted\""
	_ = os.WriteFile(file, []byte(orig), 0o644)
	if err := a.setupCodex("user"); err != nil {
		t.Fatal(err)
	}
	got, _ := os.ReadFile(file)
	want := orig + "\n\n[mcp_servers.beagleterm]\ncommand = \"bctl\"\nargs = [\"mcp\"]\n" + codexVars() + "\n"
	if string(got) != want {
		t.Fatalf("config.toml =\n%s\nwant\n%s", got, want)
	}
	if err := a.setupCodex("user"); err != nil {
		t.Fatal(err)
	}
	if again, _ := os.ReadFile(file); !bytes.Equal(again, got) {
		t.Fatal("second run changed config.toml")
	}
	if err := a.setupCodex("project"); err != nil {
		t.Fatal(err)
	}
	if _, err := os.Stat(filepath.Join(a.cwd, ".codex", "config.toml")); err != nil {
		t.Fatal("project scope did not write .codex/config.toml")
	}
}

func TestOpencodeFollowsTheShapeTheFileAlreadyUses(t *testing.T) {
	xdg := t.TempDir()
	a, _, _ := newTestSetup(t, map[string]string{"XDG_CONFIG_HOME": xdg}, false)
	if err := a.setupOpencode("user"); err != nil {
		t.Fatal(err)
	}
	var doc map[string]any
	raw, _ := os.ReadFile(filepath.Join(xdg, "opencode", "opencode.json"))
	_ = json.Unmarshal(raw, &doc)
	entry, _ := doc["mcp"].(map[string]any)["beagleterm"].(map[string]any)
	if doc["$schema"] == nil || entry["type"] != "local" || entry["enabled"] != true {
		t.Fatalf("new opencode.json: %s", raw)
	}

	proj := filepath.Join(a.cwd, "opencode.json")
	_ = os.WriteFile(proj, []byte(`{"mcp":{"servers":{"other":{"type":"local","command":["x"]}}}}`), 0o644)
	if err := a.setupOpencode("project"); err != nil {
		t.Fatal(err)
	}
	raw, _ = os.ReadFile(proj)
	doc = nil
	_ = json.Unmarshal(raw, &doc)
	servers := doc["mcp"].(map[string]any)["servers"].(map[string]any)
	if servers["beagleterm"] == nil || doc["mcp"].(map[string]any)["beagleterm"] != nil || doc["$schema"] != nil {
		t.Fatalf("an mcp.servers file must get the entry under servers: %s", raw)
	}
}

func TestCopilotUsesItsHomeAndAvoidsDotMcpJsonForProjects(t *testing.T) {
	cp := t.TempDir()
	a, _, _ := newTestSetup(t, map[string]string{"COPILOT_HOME": cp}, false)
	if err := a.setupCopilot("user"); err != nil {
		t.Fatal(err)
	}
	if b, _ := os.ReadFile(filepath.Join(cp, "mcp-config.json")); !strings.Contains(string(b), `"type": "local"`) {
		t.Fatalf("copilot user config: %s", b)
	}
	if err := a.setupCopilot("project"); err != nil {
		t.Fatal(err)
	}
	if _, err := os.Stat(filepath.Join(a.cwd, ".github", "mcp.json")); err != nil {
		t.Fatal("project scope must write .github/mcp.json")
	}
	if _, err := os.Stat(filepath.Join(a.cwd, ".mcp.json")); !os.IsNotExist(err) {
		t.Fatal(".mcp.json is Claude Code's too; copilot must not write it")
	}
}

func TestSetupAllInstallsSkillsOnceAndBacksUpAnEditedOne(t *testing.T) {
	a, _, _ := newTestSetup(t, map[string]string{
		"CODEX_HOME": "", "XDG_CONFIG_HOME": "", "COPILOT_HOME": "", "CLAUDE_CONFIG_DIR": "",
	}, true)
	skills, _ := pluginSkills()
	edited := filepath.Join(a.home, ".agents", "skills", "beagleterm-terminals", "SKILL.md")
	_ = os.MkdirAll(filepath.Dir(edited), 0o755)
	_ = os.WriteFile(edited, []byte("my notes"), 0o644)

	if err := a.setupAgents(parseAgents("all"), "user", filepath.Join(a.home, "mkt")); err != nil {
		t.Fatal(err)
	}
	for _, s := range skills {
		if b, _ := os.ReadFile(filepath.Join(a.home, ".agents", "skills", s.rel, "SKILL.md")); !bytes.Equal(b, s.data) {
			t.Errorf("skill %s not installed", s.rel)
		}
	}
	if b, _ := os.ReadFile(edited + ".beagle-bak-20261122-090000"); string(b) != "my notes" {
		t.Fatal("an edited skill was replaced without a backup")
	}
	for _, f := range []string{
		filepath.Join(a.home, ".codex", "config.toml"),
		filepath.Join(a.home, ".config", "opencode", "opencode.json"),
		filepath.Join(a.home, ".gemini", "settings.json"),
		filepath.Join(a.home, ".copilot", "mcp-config.json"),
	} {
		if _, err := os.Stat(f); err != nil {
			t.Errorf("not written: %s", f)
		}
	}
	if err := a.setupAgents([]string{"codex"}, "local", ""); err == nil {
		t.Fatal("--scope local accepted for codex")
	}
	if err := a.setupAgents([]string{"vim"}, "user", ""); err == nil {
		t.Fatal("unknown agent accepted")
	}
}

func TestSetupAllDryRunWritesNothing(t *testing.T) {
	a, fr, out := newTestSetup(t, nil, true)
	a.dry = true
	if err := a.setupAgents(parseAgents("all"), "user", filepath.Join(a.home, "mkt")); err != nil {
		t.Fatal(err)
	}
	if n := countFiles(t, a.home) + countFiles(t, a.cwd); n != 0 || len(fr.calls) != 0 {
		t.Fatalf("dry run wrote %d files and ran %v", n, fr.calls)
	}
	if !strings.Contains(out.String(), "dry run") {
		t.Fatal("dry run did not say what it would do")
	}
}

func TestParseAgents(t *testing.T) {
	if got := strings.Join(parseAgents("Codex, gemini,codex"), ","); got != "codex,gemini" {
		t.Fatalf("parseAgents = %s", got)
	}
	if len(parseAgents("all")) != len(knownAgents) {
		t.Fatal("all must mean every known agent")
	}
}

// When Claude Code is installed, its own validator checks the embedded marketplace and the
// repository's. Run against a throwaway config directory, so the user's ~/.claude is never touched.
func TestClaudePluginValidateAcceptsBothMarketplaces(t *testing.T) {
	claude, err := exec.LookPath("claude")
	if err != nil {
		t.Skip("claude is not on PATH")
	}
	sandbox := t.TempDir()
	for _, target := range []string{"agent-plugin", filepath.Join("..", "..")} {
		cmd := exec.Command(claude, "plugin", "validate", target, "--strict")
		cmd.Env = append(os.Environ(), "HOME="+sandbox, "USERPROFILE="+sandbox,
			"CLAUDE_CONFIG_DIR="+filepath.Join(sandbox, "cfg"), "NO_COLOR=1")
		out, err := cmd.CombinedOutput()
		if err != nil {
			t.Errorf("claude plugin validate %s: %v\n%s", target, err, out)
		}
	}
}

// Appending the table to these would make a file Codex refuses to start with.
func TestCodexSettingsThatNameTheServerOtherwiseAreLeftAlone(t *testing.T) {
	for _, text := range []string{
		"[mcp_servers]\nbeagleterm = { command = \"x\" }\n", "mcp_servers = { other = { command = \"x\" } }\n",
		"mcp_servers.beagleterm.command = \"x\"\n", "[mcp_servers.\"beagleterm\"]\ncommand = \"x\"\n",
	} {
		if !codexNamesItOtherwise.MatchString(text) {
			t.Errorf("not seen: %s", text)
		}
	}
	for _, text := range []string{"", "[mcp_servers]\n[mcp_servers.other]\ncommand = \"beagleterm = 1\"\n", "# beagleterm = 1\nmodel = \"x\"\n"} {
		if codexNamesItOtherwise.MatchString(text) {
			t.Errorf("wrongly refused: %s", text)
		}
	}
}

// What Settings > Add-ons and the card go by: no offer that can't be kept, and the reason where a failure's last line is shown.
func TestCodexSettingsInAnotherFormAreReportedAsSuch(t *testing.T) {
	a, _, _ := newTestSetup(t, nil, false)
	file := a.codexUserFile()
	if err := os.MkdirAll(filepath.Dir(file), 0o755); err != nil {
		t.Fatal(err)
	}
	if err := os.WriteFile(file, []byte("[mcp_servers]\nbeagleterm = { command = \"x\" }\n"), 0o600); err != nil {
		t.Fatal(err)
	}
	if s := statusOf(t, a, "codex"); s.Problem != codexFormProblem || s.SetUp {
		t.Errorf("status: %+v", s)
	}
	err := a.setupCodex("user")
	if err == nil {
		t.Fatal("the file was changed")
	}
	lines := strings.Split(err.Error(), "\n")
	if last := lines[len(lines)-1]; !strings.HasSuffix(last, codexFormProblem) {
		t.Errorf("last line: %s", last)
	}
}

func TestAShimIsNotTheAgent(t *testing.T) {
	root := t.TempDir()
	name := "goose"
	file := name
	if runtime.GOOS == "windows" {
		file += ".exe"
	}
	for _, dir := range []string{filepath.Join(root, "agent-shim", name), filepath.Join(root, "bin")} {
		if err := os.MkdirAll(dir, 0o755); err != nil {
			t.Fatal(err)
		}
	}
	if err := os.WriteFile(filepath.Join(root, "agent-shim", name, file), nil, 0o755); err != nil {
		t.Fatal(err)
	}
	t.Setenv("PATH", filepath.Join(root, "agent-shim", name)+string(os.PathListSeparator)+filepath.Join(root, "bin"))
	if got, err := lookPastShims(name); err == nil {
		t.Errorf("not installed, but found %s", got)
	}
	real := filepath.Join(root, "bin", file)
	if err := os.WriteFile(real, nil, 0o755); err != nil {
		t.Fatal(err)
	}
	if got, err := lookPastShims(name); err != nil || got != real {
		t.Errorf("%s, %v", got, err)
	}
}
