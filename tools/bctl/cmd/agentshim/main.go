// The agent shim: gives a coding agent that takes BeagleTerm's tools only on its command line those tools for one start, then
// is that agent. It is installed as agent-shim/<name>/<name> for each name in shimmed, and the session server puts
// those directories first on a terminal's PATH (AgentPluginEnvironment). Nothing is written to the agent's own settings.
//
// It adds arguments and nothing else: the real program gets the user's arguments as they are, the same streams, and its
// exit code is the shim's. Where anything is missing (no terminal token, no bctl, switched off) it adds nothing.
package main

import (
	"fmt"
	"os"
	"path/filepath"
	"runtime"
	"strings"

	"github.com/standardbeagle/beagle-term/tools/bctl/internal/passthrough"
)

const (
	// shimDirName is the folder that holds a folder per shimmed agent; the packages and AgentPluginEnvironment use the same.
	shimDirName = "agent-shim"
	serverName  = "beagleterm"
)

func main() {
	self, err := os.Executable()
	if err != nil {
		fmt.Fprintf(os.Stderr, "BeagleTerm's agent shim: %v\n", err)
		os.Exit(127)
	}
	if resolved, err := filepath.EvalSymlinks(self); err == nil {
		self = resolved
	}
	name := programName(self)
	real := findReal(name, os.Getenv("PATH"), os.Getenv("PATHEXT"))
	if real == "" {
		fmt.Fprintf(os.Stderr, "%s: command not found\n", name)
		os.Exit(127)
	}
	with := os.Args[1:]
	if tools, ok := toolsFor(self, os.Getenv); ok {
		if add, known := shimmed[name]; known {
			with = add(tools, real, with)
		}
	}
	program, args := startOf(real, os.Args[1:], with)
	if cmdReads(program, args) {
		fmt.Fprintf(os.Stderr, "%s: not started: %s is run by cmd.exe, which would read the quotes, %% or & in these arguments as its own. Start %s without them and type the text there.\n", name, program, name)
		os.Exit(126)
	}
	if err := os.Setenv("PATH", pathWithout(name, os.Getenv("PATH"))); err != nil {
		fmt.Fprintf(os.Stderr, "%s: %v\n", name, err)
		os.Exit(126)
	}
	os.Exit(passthrough.Run(name, program, args))
}

func programName(path string) string {
	return strings.TrimSuffix(strings.ToLower(filepath.Base(path)), ".exe")
}

// tools is what the session server ships beside the shims.
type tools struct {
	bctl   string // bctl itself
	plugin string // the agent plugin's folder
}

// toolsFor says what to hand over, and false where nothing should be: outside a BeagleTerm terminal, switched off, or not there.
func toolsFor(self string, getenv func(string) string) (tools, bool) {
	if getenv("BEAGLE_PROCESS_TOKEN") == "" || strings.EqualFold(strings.TrimSpace(getenv("BEAGLE_AGENT_PLUGIN")), "off") {
		return tools{}, false
	}
	root := filepath.Dir(filepath.Dir(filepath.Dir(self))) // <root>/agent-shim/<name>/<name>
	t := tools{bctl: filepath.Join(root, "bctl"), plugin: filepath.Join(root, "agent-plugin", serverName)}
	if runtime.GOOS == "windows" {
		t.bctl += ".exe"
	}
	return t, isFile(t.bctl) && isFile(filepath.Join(t.plugin, ".mcp.json"))
}

// shimmed is how each agent is given the tools: the arguments it is started with, from the user's own.
var shimmed = map[string]func(t tools, real string, args []string) []string{
	"codex":   withCodex,
	"copilot": withCopilot,
	"goose":   withGoose,
	"pi":      withPi,
}

// codexEnv is what Codex must pass on to the server: it starts one with a handful of variables of its own choice. Named, never
// valued: a command line is readable by every user of the computer.
var codexEnv = []string{
	"BEAGLE_PROCESS_ID", "BEAGLE_PROCESS_TOKEN", "BEAGLE_DAEMON_SOCKET", "BEAGLETERM_INSTANCE", "BEAGLE_HOST", "TMUX_PANE",
	"XDG_RUNTIME_DIR", "BEAGLE_LOCALE", "BEAGLE_TIME_ZONE", "BEAGLE_HOUR_CYCLE",
}

// withCodex sets the server's keys one by one, so what the user's own [mcp_servers.beagleterm] says beside them (enabled = false)
// still holds. Before the user's arguments: a later -c of theirs wins.
func withCodex(t tools, _ string, args []string) []string {
	key := "mcp_servers." + serverName + "."
	quoted := make([]string, len(codexEnv))
	for i, n := range codexEnv {
		quoted[i] = tomlString(n)
	}
	return append([]string{
		"-c", key + "command=" + tomlString(t.bctl),
		"-c", key + "args=" + "[" + tomlString("mcp") + "]",
		"-c", key + "env_vars=[" + strings.Join(quoted, ",") + "]",
	}, args...)
}

// tomlString writes a literal string where it can: no escapes in a Windows path, and no double quotes on a Windows command line.
func tomlString(s string) string {
	if !strings.ContainsAny(s, "'\n\r") {
		return "'" + s + "'"
	}
	return `"` + strings.NewReplacer(`\`, `\\`, `"`, `\"`, "\n", `\n`, "\r", `\r`).Replace(s) + `"`
}

func withCopilot(t tools, _ string, args []string) []string {
	return append([]string{"--additional-mcp-config", "@" + filepath.Join(t.plugin, ".mcp.json")}, args...)
}

// withGoose adds its flag to the two subcommands that take it; goose itself refuses it anywhere else. The value is a command
// line that goose splits at spaces, so bctl is named, not its path: it is on a terminal's PATH.
func withGoose(_ tools, _ string, args []string) []string {
	if len(args) == 0 {
		return args
	}
	switch args[0] {
	case "session", "s", "run":
	default:
		return args
	}
	if args[0] != "run" && len(args) > 1 && !strings.HasPrefix(args[1], "-") { // goose session list, remove, export
		return args
	}
	return append([]string{args[0], "--with-extension", serverName + ":bctl mcp"}, args[1:]...)
}

// withPi adds the skills: Pi has no MCP. Other programs are called pi too, so only the agent's own package is given them, and
// not its package commands, which must come first on its command line.
func withPi(t tools, real string, args []string) []string {
	if resolved, err := filepath.EvalSymlinks(real); err == nil {
		real = resolved
	}
	if script := nodeScript(real); script != "" {
		real = script
	}
	if !strings.Contains(filepath.ToSlash(real), "/pi-coding-agent/") {
		return args
	}
	if len(args) > 0 {
		switch args[0] {
		case "install", "remove", "uninstall", "update", "list", "config":
			return args
		}
	}
	return append([]string{"--skill", filepath.Join(t.plugin, "skills")}, args...)
}
