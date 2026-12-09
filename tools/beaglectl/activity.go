package main

import (
	"bytes"
	"encoding/json"
	"fmt"
	"io"
	"os"
	"path/filepath"
	"strconv"
	"strings"
)

// cmdActivity implements `beaglectl activity list|report`.
//
//	list   [--needs-input] [--host URI]   every live process on the daemon with what it is doing
//	report [--state S] [--evidence T] [--status T] [--progress N] [--notify T [--notify-title T]] [--process ID]
//	       [--badge KEY=VALUE]... [--badge-action KEY=ACTION]... [--clear-badge KEY]... [--clear-badges]
//	                                      an agent's own hook saying what it is doing, and its status badges
//	hook <event>                          Claude Code's lifecycle hooks (session-start, user-prompt-submit,
//	                                      pre-tool-use, post-tool-use, notification, stop, subagent-stop):
//	                                      reads the hook's JSON on stdin and reports where the turn is — the
//	                                      daemon holds it until the next hook — plus, for stop, the background
//	                                      work still running behind the turn
//
// `report` is for hooks (Claude Code's Notification and Stop, say). The daemon puts the process's own
// id in BEAGLE_PROCESS_ID, so a hook needs no arguments beyond the state.
func cmdActivity(args []string) {
	if len(args) == 0 {
		fatal("activity requires a subcommand\nUsage: beaglectl activity list [--needs-input] [--host URI] | status <idle|working|done|blocked|error|clear> [--id ID] [--kind K] [--progress N] [--app A] [--title T] [--msg M] | report --state needs-input|working|idle [--evidence TEXT] [--badge KEY=VALUE [--badge-action KEY=ACTION]] [--clear-badge KEY | --clear-badges] [--process ID]")
	}
	sub, rest := args[0], args[1:]
	if sub == "status" {
		// In-band, to the terminal itself (OSC 7501): no daemon connection, so it works on any host.
		os.Exit(cmdProgramStatus(rest, os.Stdout, os.Stderr, openDevTTY))
	}
	if sub == "hook" {
		// A hook must never fail the agent's turn: whatever happens, it exits 0.
		os.Exit(activityHook(rest, os.Stdin, os.Stderr, func() (hookCaller, error) { return ConnectDaemon() }))
	}
	host, rest := takeHostFlag(rest)
	remaining, pretty, _ := parseFlagsAndArgs(rest)

	switch sub {
	case "list":
		call := func(c *Client) (json.RawMessage, error) {
			return c.Call("process.listActivity", map[string]any{"needsInput": hasFlag(rest, "--needs-input")})
		}
		runActivityCall(host, call, pretty)

	case "report":
		state := flagValue(remaining, "--state")
		process := flagValue(remaining, "--process")
		if process == "" {
			process = os.Getenv("BEAGLE_PROCESS_ID")
		}
		status := flagValue(remaining, "--status")
		progress := flagValue(remaining, "--progress")
		notifyTitle := flagValue(remaining, "--notify-title")
		notifyBody := flagValue(remaining, "--notify")
		badges, clearBadges, berr := badgeParams(remaining)
		if berr != nil {
			fatal(berr.Error())
		}
		if state == "" && status == "" && progress == "" && notifyTitle == "" && notifyBody == "" && badges == nil && clearBadges == nil {
			fatal("activity report needs something to say: --state needs-input|working|idle, --status TEXT, --progress 0-100|clear|indeterminate, --notify TEXT [--notify-title T], --badge KEY=VALUE, --clear-badge KEY or --clear-badges")
		}
		if process == "" {
			fatal("activity report needs a process: pass --process, or run it inside a terminal BeagleTerm started (BEAGLE_PROCESS_ID)")
		}
		params := map[string]any{"processId": process}
		if state != "" {
			params["state"] = state
		}
		if ev := flagValue(remaining, "--evidence"); ev != "" {
			params["evidence"] = ev
		}
		if status != "" {
			params["status"] = status
		}
		switch progress {
		case "":
		case "clear", "indeterminate":
			params["progressState"] = progress
		default:
			pct, err := strconv.Atoi(progress)
			if err != nil || pct < 0 || pct > 100 {
				fatal("--progress must be 0-100, clear or indeterminate")
			}
			params["progressState"] = "normal"
			params["progress"] = pct
		}
		if notifyTitle != "" || notifyBody != "" {
			params["notify"] = map[string]any{"title": notifyTitle, "body": notifyBody}
		}
		if badges != nil {
			params["badges"] = badges
		}
		if clearBadges != nil {
			params["clearBadges"] = clearBadges
		}
		parent := os.Getenv(reportToEnv)
		runActivityCall(host, func(c *Client) (json.RawMessage, error) {
			res, err := c.Call("process.reportActivity", params)
			if err == nil && parent != "" && parent != process {
				if line := linkLine(state, flagValue(remaining, "--evidence"), process); line != "" {
					if lerr := tellParent(c, parent, line); lerr != nil {
						// The hook's own report landed; a parent that is gone must not fail it.
						fmt.Fprintf(os.Stderr, "beaglectl: could not tell the parent terminal: %v\n", lerr)
					}
				}
			}
			return res, err
		}, pretty)

	default:
		fatal(fmt.Sprintf("unknown activity subcommand %q", sub))
	}
}

func runActivityCall(host string, call func(*Client) (json.RawMessage, error), pretty bool) {
	client, err := connectForOp(host)
	if err != nil {
		fatal(err.Error())
	}
	defer client.Close()
	result, err := call(client)
	if err != nil {
		fatal(err.Error())
	}
	outputJSON(result, pretty)
}

// flagValues reads every `--name value` / `--name=value`, in order; nil when absent.
func flagValues(args []string, name string) []string {
	var out []string
	for i := 0; i < len(args); i++ {
		a := args[i]
		if a == name && i+1 < len(args) {
			out = append(out, args[i+1])
			i++
		} else if strings.HasPrefix(a, name+"=") {
			out = append(out, strings.TrimPrefix(a, name+"="))
		}
	}
	return out
}

// splitBadge splits KEY=VALUE at the first '='. The key must be non-empty; the daemon owns the rest
// of the rules (ProcessBadges: identifier keys, bounded and sanitized values, four per terminal).
func splitBadge(flag, kv string) (string, string, error) {
	k, v, ok := strings.Cut(kv, "=")
	if !ok || k == "" {
		return "", "", fmt.Errorf("%s takes KEY=VALUE, got %q", flag, kv)
	}
	return k, v, nil
}

// badgeParams reads `--badge KEY=VALUE`, `--badge-action KEY=ACTION`, `--clear-badge KEY` and
// `--clear-badges` into process.reportActivity's `badges` ([{key, value, action?}], in order) and
// `clearBadges` ([key…], or true for all). Both nil when none was given. An action names a badge the
// same command sets: a badge's action is part of the badge, never a separate record.
func badgeParams(args []string) ([]map[string]any, any, error) {
	var badges []map[string]any
	index := map[string]int{}
	for _, kv := range flagValues(args, "--badge") {
		k, v, err := splitBadge("--badge", kv)
		if err != nil {
			return nil, nil, err
		}
		if v == "" {
			return nil, nil, fmt.Errorf("--badge %s= has no value: use --clear-badge %s to remove it", k, k)
		}
		if i, seen := index[k]; seen {
			badges[i]["value"] = v
			continue
		}
		index[k] = len(badges)
		badges = append(badges, map[string]any{"key": k, "value": v})
	}
	for _, kv := range flagValues(args, "--badge-action") {
		k, action, err := splitBadge("--badge-action", kv)
		if err != nil {
			return nil, nil, err
		}
		i, seen := index[k]
		if !seen {
			return nil, nil, fmt.Errorf("--badge-action %s: no --badge %s=VALUE in this command (an action belongs to a badge)", k, k)
		}
		if action != "" {
			badges[i]["action"] = action
		}
	}
	var clear any
	if hasFlag(args, "--clear-badges") {
		clear = true
	} else if keys := flagValues(args, "--clear-badge"); len(keys) > 0 {
		clear = keys
	}
	return badges, clear, nil
}

// flagValue reads `--name value` or `--name=value`; "" when absent.
func flagValue(args []string, name string) string {
	for i, a := range args {
		if a == name && i+1 < len(args) {
			return args[i+1]
		}
		if strings.HasPrefix(a, name+"=") {
			return strings.TrimPrefix(a, name+"=")
		}
	}
	return ""
}

// hookCaller is the part of *Client the activity hook uses, so a test can stand in for the daemon.
type hookCaller interface {
	Call(method string, params any) (json.RawMessage, error)
	Close() error
}

// backgroundTask is one entry of Claude Code's Stop / SubagentStop `background_tasks`.
type backgroundTask struct {
	ID          string `json:"id"`
	Type        string `json:"type"`
	Status      string `json:"status"`
	Description string `json:"description"`
	Name        string `json:"name"`
	AgentType   string `json:"agent_type"`
}

// maxHookTasks bounds what one report carries; the daemon bounds it again.
const maxHookTasks = 256

// backgroundReportParams reads a Stop / SubagentStop hook's stdin and returns the
// process.reportActivity params that say what still runs behind the turn. ok is false when the
// payload carries no `background_tasks` at all (a Claude Code too old to say): then nothing is
// reported, and the daemon keeps reading the agent's footer. An empty list IS a report — "nothing
// is running" — and is sent. The daemon decides what counts as running; the CLI only relays.
//
// For each shell and monitor it also relays who launched it — the fact the daemon needs to tell a main agent's own
// build (which holds its turn) from a shell a finished subagent left behind (which does not). Claude Code's entry
// names no owner, so it is found where Claude Code wrote the launch: the main transcript (`transcript_path`) or one
// of its subagents' (`<transcript>/subagents/agent-<id>.jsonl`). See taskLaunchers.
func backgroundReportParams(processID string, in io.Reader) (map[string]any, bool) {
	var h struct {
		BackgroundTasks *[]backgroundTask `json:"background_tasks"`
		TranscriptPath  string            `json:"transcript_path"`
		HookEventName   string            `json:"hook_event_name"`
		AgentID         string            `json:"agent_id"`
	}
	if err := json.NewDecoder(io.LimitReader(in, 4<<20)).Decode(&h); err != nil || h.BackgroundTasks == nil {
		return nil, false
	}
	var shellIDs []string
	for i, t := range *h.BackgroundTasks {
		if i == maxHookTasks {
			break
		}
		if isShellOrMonitor(t.Type) && t.ID != "" {
			shellIDs = append(shellIDs, t.ID)
		}
	}
	launches := taskLaunchers(h.TranscriptPath, shellIDs)
	tasks := make([]map[string]any, 0, len(*h.BackgroundTasks))
	for i, t := range *h.BackgroundTasks {
		if i == maxHookTasks {
			break
		}
		task := map[string]any{"type": clipCell(t.Type, 64), "status": clipCell(t.Status, 64)}
		if t.ID != "" {
			task["id"] = clipCell(t.ID, 128)
		}
		if d := firstNonEmpty(t.Description, t.Name); d != "" {
			task["description"] = clipCell(d, 200)
		}
		if t.AgentType != "" {
			task["agentType"] = clipCell(t.AgentType, 64)
		}
		if l, ok := launches[t.ID]; ok {
			task["launchedBy"] = l.by
			if l.output != "" {
				task["outputFile"] = l.output
			}
		}
		tasks = append(tasks, task)
	}
	background := map[string]any{"tasks": tasks}
	// A SubagentStop lists the stopping agent itself as running; its turn is over, and the daemon is told whose it is.
	if h.HookEventName == "SubagentStop" && h.AgentID != "" {
		background["stoppingAgent"] = clipCell(h.AgentID, 128)
	}
	return map[string]any{"processId": processID, "background": background}, true
}

func isShellOrMonitor(kind string) bool {
	switch strings.ToLower(strings.TrimSpace(kind)) {
	case "shell", "bash", "local_bash", "monitor":
		return true
	}
	return false
}

// launch is who started a background task and where its output goes, as its launch line in a transcript says.
type launch struct {
	by     string // "main", or the subagent's agent id
	output string // the task's output file, or ""
}

// The most bytes of one transcript read, and the most subagent transcripts looked in. A transcript past the cap is
// read up to it (launch lines of a long session are early, but a task still running was launched recently, so the
// tail is what matters): the cap keeps a Stop hook bounded, and an id not found is left unattributed, which the
// daemon counts as the main agent's — the safe side.
const (
	maxTranscriptBytes  = 96 << 20
	maxSubagentFiles    = 400
	launchOutputPreface = "Output is being written to: "
)

// taskLaunchers finds where each task id was launched. Claude Code answers a backgrounded command with
// "Command running in background with ID: <id>. Output is being written to: <file>" (or "...manually backgrounded by
// user with ID: <id>"), and a monitor with "Monitor started (task <id>": that line is in the transcript of the agent
// that launched it. The main transcript is searched first, so a fork that copied its parent's history never claims
// the parent's shell. Ids found nowhere are absent from the result.
func taskLaunchers(transcriptPath string, ids []string) map[string]launch {
	out := map[string]launch{}
	if transcriptPath == "" || len(ids) == 0 || !strings.HasSuffix(transcriptPath, ".jsonl") {
		return out
	}
	pending := map[string]bool{}
	for _, id := range ids {
		pending[id] = true
	}
	search := func(path, by string) {
		data := readTranscriptTail(path, maxTranscriptBytes)
		if len(data) == 0 {
			return
		}
		for id := range pending {
			if l, ok := findLaunch(data, id); ok {
				l.by = by
				out[id] = l
				delete(pending, id)
			}
		}
	}
	search(transcriptPath, "main")
	if len(pending) == 0 {
		return out
	}
	dir := filepath.Join(strings.TrimSuffix(transcriptPath, ".jsonl"), "subagents")
	files, _ := filepath.Glob(filepath.Join(dir, "agent-*.jsonl"))
	if len(files) > maxSubagentFiles {
		files = files[len(files)-maxSubagentFiles:]
	}
	for _, f := range files {
		if len(pending) == 0 {
			break
		}
		agent := strings.TrimSuffix(strings.TrimPrefix(filepath.Base(f), "agent-"), ".jsonl")
		if agent == "" {
			continue
		}
		search(f, agent)
	}
	return out
}

// findLaunch looks for a task's launch line in a transcript's bytes.
func findLaunch(data []byte, id string) (launch, bool) {
	for _, marker := range []string{"with ID: " + id, "Monitor started (task " + id} {
		i := bytes.Index(data, []byte(marker))
		for i >= 0 {
			end := i + len(marker)
			// The id must end there: "ID: b1" is not "ID: b12".
			if end >= len(data) || !isIDByte(data[end]) {
				l := launch{}
				rest := data[end:]
				if len(rest) > 600 {
					rest = rest[:600]
				}
				if j := bytes.Index(rest, []byte(launchOutputPreface)); j >= 0 {
					path := rest[j+len(launchOutputPreface):]
					if k := bytes.Index(path, []byte(".output")); k > 0 && k < 1024 {
						// The transcript is JSON: a Windows path's separators are escaped there.
						l.output = strings.ReplaceAll(string(path[:k+len(".output")]), `\\`, `\`)
					}
				}
				return l, true
			}
			next := bytes.Index(data[end:], []byte(marker))
			if next < 0 {
				break
			}
			i = end + next
		}
	}
	return launch{}, false
}

func isIDByte(b byte) bool {
	return b >= 'a' && b <= 'z' || b >= 'A' && b <= 'Z' || b >= '0' && b <= '9' || b == '_' || b == '-'
}

// readTranscriptTail reads a file's last max bytes (a task still running was launched recently); nil on any error.
func readTranscriptTail(path string, max int64) []byte {
	f, err := os.Open(path)
	if err != nil {
		return nil
	}
	defer f.Close()
	info, err := f.Stat()
	if err != nil || !info.Mode().IsRegular() {
		return nil
	}
	if info.Size() > max {
		if _, err := f.Seek(info.Size()-max, io.SeekStart); err != nil {
			return nil
		}
	}
	data, _ := io.ReadAll(io.LimitReader(f, max))
	return data
}

// hookEvents maps `beaglectl activity hook <event>` to the Claude Code hook it is installed under.
var hookEvents = map[string]string{
	"session-start":      "SessionStart",
	"user-prompt-submit": "UserPromptSubmit",
	"pre-tool-use":       "PreToolUse",
	"post-tool-use":      "PostToolUse",
	"notification":       "Notification",
	"stop":               "Stop",
	"subagent-stop":      "SubagentStop",
}

// hookPayload is the part of a Claude Code hook's stdin the lifecycle report reads.
type hookPayload struct {
	// AgentID is set on a hook that fired inside a subagent (Claude Code's common input field agent_id).
	AgentID          string `json:"agent_id"`
	Source           string `json:"source"`
	NotificationType string `json:"notification_type"`
	Message          string `json:"message"`
}

// lifecycleState is where an agent's turn is, by the hook that fired — the authority the daemon holds until the
// next hook (AgentLifecycle.cs). "" when the hook says nothing about it (SubagentStop; a Notification that is
// neither an input request nor the idle reminder). evidence is the line the dock shows, or "".
//
//	SessionStart (startup, resume, clear, compact) -> idle: at its prompt until the next prompt is submitted
//	UserPromptSubmit, PreToolUse, PostToolUse       -> working (not a tool call inside a subagent: agent_id)
//	Notification permission_prompt / elicitation    -> needs-input (with Claude's message)
//	Notification idle_prompt                        -> idle
//	Stop                                            -> idle
func lifecycleState(event string, h hookPayload) (state, evidence string) {
	switch event {
	case "session-start":
		if h.Source == "resume" {
			return "idle", "resumed"
		}
		return "idle", ""
	case "user-prompt-submit", "pre-tool-use", "post-tool-use":
		// A tool call inside a subagent is the subagent's, not the terminal's turn: a background agent running
		// tools after the main turn ended reported "working" for the terminal, which retired the Stop hook's
		// account of the background work (the daemon reads a new turn as the end of it) and left the terminal
		// to read as finished — or asking — once the subagent paused. Its permission prompts still report.
		if h.AgentID != "" {
			return "", ""
		}
		return "working", ""
	case "stop":
		return "idle", ""
	case "notification":
		switch h.NotificationType {
		case "permission_prompt", "elicitation_dialog":
			return "needs-input", clipCell(h.Message, 160)
		case "idle_prompt":
			return "idle", ""
		case "":
			// An older Claude Code names no type: its permission and input requests say so in the message.
			m := strings.ToLower(h.Message)
			if strings.Contains(m, "permission") || strings.Contains(m, "needs your") || strings.Contains(m, "waiting for your input") {
				return "needs-input", clipCell(h.Message, 160)
			}
		}
	}
	return "", ""
}

// activityHook runs `beaglectl activity hook <event>`; it returns the exit code, which is always 0.
// It reports the agent's lifecycle state (lifecycleState) and, for Stop / SubagentStop, the background work still
// running behind the turn. Outside a BeagleTerm terminal (no BEAGLE_PROCESS_ID / token) it does nothing.
func activityHook(args []string, in io.Reader, errOut io.Writer, connect func() (hookCaller, error)) int {
	hookName := ""
	if len(args) == 1 {
		hookName = hookEvents[args[0]]
	}
	if hookName == "" {
		fmt.Fprintln(errOut, "beaglectl: usage: beaglectl activity hook session-start|user-prompt-submit|pre-tool-use|post-tool-use|notification|stop|subagent-stop (reads the hook's JSON on stdin)")
		return 0
	}
	event := args[0]
	process := os.Getenv("BEAGLE_PROCESS_ID")
	if process == "" || os.Getenv(ProcessTokenEnv) == "" {
		return 0
	}
	raw, _ := io.ReadAll(io.LimitReader(in, 4<<20))
	params := map[string]any{"processId": process}
	if event == "stop" || event == "subagent-stop" {
		if bg, ok := backgroundReportParams(process, strings.NewReader(string(raw))); ok {
			params["background"] = bg["background"]
		}
	}
	var h hookPayload
	_ = json.Unmarshal(raw, &h)
	if state, evidence := lifecycleState(event, h); state != "" {
		params["state"] = state
		params["lifecycle"] = "hook:" + hookName
		if evidence != "" {
			params["evidence"] = evidence
		}
	}
	if len(params) == 1 {
		return 0
	}
	c, err := connect()
	if err != nil {
		fmt.Fprintf(errOut, "beaglectl: activity hook: %v\n", err)
		return 0
	}
	defer c.Close()
	if _, err := c.Call("process.reportActivity", params); err != nil {
		fmt.Fprintf(errOut, "beaglectl: activity hook: %v\n", err)
	}
	return 0
}
