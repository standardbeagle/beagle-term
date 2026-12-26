package main

import (
	"encoding/json"
	"errors"
	"fmt"
	"os"
	"path/filepath"
	"runtime"
	"strings"
)

// `bctl agent-here start`: the bundled UI action Start an agent (docs/features/ui-actions.md). It runs on the computer
// it was chosen for, so what it lists is installed there; the session server says what that is (start.found, the same
// answer the start page shows), and this only offers it.

const agentStartFormID = "start-agent"

// What the forms say. {…} is filled in where the text is used.
const (
	textStartTitle = "Start an agent"
	textHeadAgent  = "Agent"
	textHeadSees   = "Shown without setup"
	textHeadMore   = "Enable direct status reports"
	textSeesClaude = "Claude Code 2.1.280+ reports working, ready, and questions directly"
	textSeesScreen = "Working, ready, and approval prompts (read from the screen)"
	textSeesOutput = "Working or ready only"
	textMoreNone   = "No command"
	textTools      = "Run `{command}` to let agents other than Claude Code read terminals, open panes, and ask questions in BeagleTerm."
	textFolderNote = "The agent works directly on the files in the chosen folder; \"New agent here\" makes a separate git worktree instead."
	textNoneFound  = "No coding agents found. BeagleTerm works with claude, codex, gemini, and others once you install them. It does not install any itself."
	textLookFailed = "BeagleTerm could not check which agents are installed on this computer. Try again."
	textBadFolder  = "`{folder}` is not a folder on this computer."
	textBadPrompt  = "BeagleTerm cannot pass a first prompt to {agent}. Leave the prompt empty and type it after the agent starts."
	textStarted    = "Started {agent} in {folder}."
	textNoneHere   = "None of the agents supported by \"New agent here\" are installed. You can only open a shell."
)

// installedAgent is one agent program the session server found on this computer.
type installedAgent struct {
	Command string `json:"command"`
	Name    string `json:"name"`
}

var errAgentLook = errors.New(textLookFailed)

// installedAgents asks the session server which agents are here. An error means that is not known, never that there are none.
func (h *agentHere) installedAgents() ([]installedAgent, error) {
	params := map[string]any{}
	// Each answer after the first waits for the next change, and a source is given up after 5 s: far fewer than this are needed.
	for range 20 {
		raw, err := h.c.Call("start.found", params)
		if err != nil {
			return nil, err
		}
		var look struct {
			RunID    string `json:"runId"`
			Revision int64  `json:"revision"`
			Sources  []struct {
				ID    string `json:"id"`
				State string `json:"state"`
			} `json:"sources"`
			Entries []struct {
				Source string `json:"source"`
				installedAgent
			} `json:"entries"`
		}
		if err := json.Unmarshal(raw, &look); err != nil {
			return nil, err
		}
		state := ""
		for _, s := range look.Sources {
			if s.ID == "agents" {
				state = s.State
			}
		}
		switch state {
		case "pending":
			params = map[string]any{"runId": look.RunID, "after": look.Revision}
		case "found", "nothing":
			var agents []installedAgent
			for _, e := range look.Entries {
				if e.Source == "agents" && e.Command != "" {
					agents = append(agents, e.installedAgent)
				}
			}
			return agents, nil
		default:
			return nil, errAgentLook
		}
	}
	return nil, errAgentLook
}

// offeredHere is what New agent here offers: the installed agents it can hand a prompt to, then a shell. When it is not
// known what is installed, all of them.
func (h *agentHere) offeredHere() (names []string, note string) {
	installed, err := h.installedAgents()
	if err != nil {
		fmt.Fprintf(h.errOut, "bctl: %s\n", err)
		return append(append(names, agentHereAgents...), "shell"), ""
	}
	for _, a := range agentHereAgents {
		if hasAgent(installed, a) {
			names = append(names, a)
		}
	}
	if len(names) == 0 {
		note = textNoneHere
	}
	return append(names, "shell"), note
}

func hasAgent(agents []installedAgent, command string) bool {
	for _, a := range agents {
		if a.Command == command {
			return true
		}
	}
	return false
}

// seen is what BeagleTerm shows of an agent with nothing set up, and the command that makes the agent report more itself
// ("" for none, or when it is in place). The agents whose prompts are read off the screen: ActivityClassifier.
func (h *agentHere) seen(command string) (what, more string) {
	switch command {
	case "claude": // the agent plugin, which every BeagleTerm terminal gives it
		return textSeesClaude, ""
	case "codex", "gemini":
		// The hooks write to /dev/tty through sh: not on native Windows.
		if h.goos != "windows" && !hooksInPlace(command, h.home) {
			more = "bctl hooks install " + command
		}
		return textSeesScreen, more
	}
	return textSeesOutput, ""
}

// hooksInPlace: the CLI's settings already report to BeagleTerm. Settings that cannot be read or merged are not.
func hooksInPlace(cli, home string) bool {
	path, err := hookSettingsPath(cli, home, false)
	if err != nil {
		return false
	}
	existing, err := os.ReadFile(path)
	if err != nil {
		return false
	}
	snippet, _ := hookConfig(cli)
	var added []string
	if cli == "codex" {
		_, added, err = mergeCodexHooks(string(existing), snippet)
	} else {
		_, added, err = mergeJSONHooks(existing, snippet)
	}
	return err == nil && len(added) == 0
}

// startText is the form's text: a row for each installed agent, and what lets them use BeagleTerm.
func (h *agentHere) startText(agents []installedAgent, problem string) string {
	var md strings.Builder
	if problem != "" {
		fmt.Fprintf(&md, "**%s**\n\n", problem)
	}
	fmt.Fprintf(&md, "| %s | %s | %s |\n| --- | --- | --- |\n", textHeadAgent, textHeadSees, textHeadMore)
	var tools []string
	for _, a := range agents {
		what, more := h.seen(a.Command)
		if more == "" {
			more = textMoreNone
		} else {
			more = "`" + more + "`"
		}
		fmt.Fprintf(&md, "| %s (`%s`) | %s | %s |\n", a.Name, a.Command, what, more)
		if a.Command != "claude" && contains(knownAgents, a.Command) {
			tools = append(tools, a.Command)
		}
	}
	if len(tools) > 0 {
		fmt.Fprintf(&md, "\n%s\n", strings.ReplaceAll(textTools, "{command}", "bctl agents setup --agent "+strings.Join(tools, ",")))
	}
	fmt.Fprintf(&md, "\n%s\n", textFolderNote)
	return md.String()
}

// startFolder is the folder a person typed, made absolute; "" when it is not a folder on this computer.
func (h *agentHere) startFolder(typed string) string {
	if typed == "~" || strings.HasPrefix(typed, "~/") || strings.HasPrefix(typed, `~\`) {
		typed = filepath.Join(h.home, typed[1:])
	}
	if !filepath.IsAbs(typed) {
		return ""
	}
	if st, err := os.Stat(typed); err != nil || !st.IsDir() {
		return ""
	}
	return filepath.Clean(typed)
}

func (h *agentHere) startAgent(pathArg string) int {
	agents, err := h.installedAgents()
	if err != nil {
		if err != errAgentLook {
			fmt.Fprintf(h.errOut, "bctl: %s\n", err)
		}
		return h.toast(textLookFailed, "bad")
	}
	if len(agents) == 0 {
		return h.toast(textNoneFound, "info")
	}
	names := make([]string, len(agents))
	for i, a := range agents {
		names[i] = a.Command
	}
	// A computer's menu names no folder; the action's own working directory means nothing to the user.
	folder := h.home
	if pathArg != "" || h.getenv("BEAGLE_ACTION_PATH") != "" {
		folder = h.folder(pathArg)
	}
	f := agentForm{Agent: names[0], Folder: folder, Open: agentHereTileLabel}
	problem := ""
	for range agentHereMaxRounds {
		got, answered, err := h.askForm(formAsk{ID: agentStartFormID, Title: textStartTitle, Markdown: h.startText(agents, problem),
			Agents: names, Folder: true}, f)
		if err != nil {
			fmt.Fprintf(h.errOut, "bctl: %s\n", err)
			return 1
		}
		if !answered {
			fmt.Fprintln(h.out, "Start an agent: nothing started")
			return 0
		}
		f = got
		if !contains(names, f.Agent) {
			problem = fmt.Sprintf("Choose an agent: %s.", strings.Join(names, ", "))
			continue
		}
		name := f.Agent
		for _, a := range agents {
			if a.Command == f.Agent {
				name = a.Name
			}
		}
		if f.Prompt != "" && !contains(agentHereAgents, f.Agent) {
			problem = strings.ReplaceAll(textBadPrompt, "{agent}", name)
			continue
		}
		where := h.startFolder(f.Folder)
		if where == "" {
			problem = strings.ReplaceAll(textBadFolder, "{folder}", f.Folder)
			continue
		}
		said := strings.NewReplacer("{agent}", name, "{folder}", where).Replace(textStarted)
		return h.open(f, where, filepath.Base(where), said, said)
	}
	return h.toast("Start an agent: gave up after too many attempts", "warn")
}

// thisComputer is where the hooks' settings and ~ are, and which system it runs.
func thisComputer() (home, goos string) {
	home, _ = os.UserHomeDir()
	return home, runtime.GOOS
}
