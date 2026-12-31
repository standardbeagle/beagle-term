package main

import (
	"encoding/json"
	"errors"
	"fmt"
	"io"
	"os"
	"path/filepath"
	"regexp"
	"strings"
	"unicode"
	"unicode/utf8"
)

// UI actions (docs/features/ui-actions.md): a script or an agent adds its own commands to the window's palette and
// menus; choosing one makes this host's session server run the command there. The daemon owns the actions, decides
// who may register, remove and run them (the terminal its BEAGLE_PROCESS_TOKEN proves), and checks every bound below
// again. This file only checks them first so a mistake reads well.

const actionUsage = `Usage:
  bctl action register <id> --title T [--description D] --target palette|folder|project|worktree|host ...
                       [--when any|repo|worktree] [--install] -- <argv...>
        Add (or replace in place) a command to the window's menus: each --target names a place it appears.
        --when repo|worktree offers it only on a folder in a git repository / on a linked worktree's root.
        Without --install it is this terminal's and goes when the terminal ends; --install keeps it across
        restarts until it is removed, and asks the user first (as does replacing or removing an installed one). The command is an argv, never a shell line (spell out sh -c '...').
  bctl action list [--target T] [--path P] [--json]
        The host's actions; --target only those offered there, --path says whether each applies to that folder.
  bctl action run <id> [--path P] [--wait] [--json]
        Run an action as the user would, from that folder. Prints the run id; --wait follows it to its end,
        prints its result, and exits non-zero if it failed.
  bctl action get <runId> [--wait] [--json]   A run: running, ended, its result (kept 10 minutes after it ends).
  bctl action remove <id>                     Remove one (a bundled action is hidden, not deleted).
  bctl action result [--toast TEXT] [--tone ok|info|warn|bad]
                     [--open-terminal --cwd DIR [--title T] [--placement tile|desktop] [-- <argv...>]]
        For a command an action started: show a toast and/or open one terminal beside the user (no argv: the
        host's shell). To tell the terminal that ran the action, mail it: bctl msg send "$BEAGLE_ACTION_CALLER" ...
  <id> is 1-64 of a-z 0-9 . _ - starting with a letter or digit. list, run, get and remove take
  --host wsl://[Distro] | ssh://[user@]host[:port] (or BEAGLE_HOST).`

// The daemon's bounds (UiActionRules in src/BeagleTerm.Capabilities/UiActionContracts.cs).
const (
	actionMaxIDChars          = 64
	actionMaxTitleChars       = 80
	actionMaxDescriptionChars = 300
	actionMaxArgs             = 32
	actionMaxArgChars         = 1024
	actionMaxCommandChars     = 8 * 1024
	actionMaxToastChars       = 200
	actionMaxWaitMs           = 600_000
)

var (
	actionIDRe      = regexp.MustCompile(`^[a-z0-9][a-z0-9._-]*$`)
	actionTargets   = []string{"palette", "folder", "project", "worktree", "host"}
	actionWhens     = []string{"any", "repo", "worktree"}
	actionTones     = []string{"ok", "info", "warn", "bad"}
	actionPlacement = []string{"tile", "desktop"}
)

func init() {
	// register (the owner), run (the caller), result (the run) and remove are decided by the token; list and get
	// carry it too, harmlessly, so a refusal never depends on which verb forgot it.
	callerTokenMethods = append(callerTokenMethods, "action.")
	declareTargets("action", map[string]int{"register": 1, "run": 1, "remove": 1, "get": 1})
}

func cmdAction(args []string) {
	if len(args) == 0 || args[0] == "help" || args[0] == "--help" || args[0] == "-h" {
		fmt.Println(actionUsage)
		if len(args) == 0 {
			os.Exit(1)
		}
		return
	}
	sub := args[0]
	host, rest := takeHostFlag(args[1:])
	if sub == "result" && host != "" {
		fatal("action result goes to the session server that started this command; it takes no --host")
	}
	req, err := parseActionArgs(sub, rest, host == "")
	if err != nil {
		fatal(err.Error() + "\n" + actionUsage)
	}
	client, err := connectForOp(host)
	if err != nil {
		fatal(err.Error())
	}
	defer client.Close()
	os.Exit(runAction(client, req, os.Stdout, os.Stderr))
}

// actionRequest is one parsed `bctl action …`.
type actionRequest struct {
	method string
	params map[string]any
	json   bool
	wait   bool // run: follow the run with action.get until it ends
}

// parseActionArgs reads a subcommand's words and flags into the request it makes. local: the daemon is this
// machine's, so a relative --path / --cwd is made absolute here (on another host it means nothing; the daemon
// refuses it).
func parseActionArgs(sub string, args []string, local bool) (actionRequest, error) {
	req := actionRequest{params: map[string]any{}}
	var argv []string
	sawDashes := false
	for i, a := range args {
		if a == "--" {
			argv, args, sawDashes = append([]string{}, args[i+1:]...), args[:i], true
			break
		}
	}
	values := map[string][]string{}
	switches := map[string]bool{}
	var words []string
	valued := map[string]bool{"--title": true, "--description": true, "--target": true, "--when": true, "--path": true,
		"--toast": true, "--tone": true, "--cwd": true, "--placement": true}
	switchFlags := map[string]bool{"--install": true, "--json": true, "--pretty": true, "--wait": true, "--open-terminal": true}
	for i := 0; i < len(args); i++ {
		a := args[i]
		name, v, joined := strings.Cut(a, "=")
		switch {
		case valued[name] && joined:
			values[name] = append(values[name], v)
		case valued[a]:
			if i+1 >= len(args) {
				return req, fmt.Errorf("%s needs a value", a)
			}
			values[a] = append(values[a], args[i+1])
			i++
		case switchFlags[a]:
			switches[a] = true
		case strings.HasPrefix(a, "--"):
			return req, fmt.Errorf("unknown flag %s for action %s", a, sub)
		default:
			words = append(words, a)
		}
	}
	allowed := map[string][]string{
		"register": {"--title", "--description", "--target", "--when", "--install", "--json", "--pretty"},
		"list":     {"--target", "--path", "--json", "--pretty"},
		"run":      {"--path", "--wait", "--json", "--pretty"},
		"remove":   {"--json", "--pretty"},
		"get":      {"--wait", "--json", "--pretty"},
		"result":   {"--toast", "--tone", "--open-terminal", "--cwd", "--title", "--placement", "--json", "--pretty"},
	}
	flagsOK, known := allowed[sub]
	if !known {
		return req, fmt.Errorf("unknown action subcommand %q", sub)
	}
	for _, m := range []map[string]bool{switches, setOf(keys(values))} {
		for f := range m {
			if !contains(flagsOK, f) {
				if sub == "result" && (f == "--cwd" || f == "--title" || f == "--placement") {
					continue // named below, with what it belongs to
				}
				return req, fmt.Errorf("unknown flag %s for action %s", f, sub)
			}
		}
	}
	one := func(flag string) (string, error) {
		v := values[flag]
		if len(v) > 1 {
			return "", fmt.Errorf("%s is given twice", flag)
		}
		if len(v) == 0 {
			return "", nil
		}
		return v[0], nil
	}
	req.json = switches["--json"] || switches["--pretty"]
	if sawDashes && sub != "register" && sub != "result" {
		return req, fmt.Errorf("action %s takes no command after --", sub)
	}
	path := func() (string, bool, error) {
		p, err := one("--path")
		if err != nil || len(values["--path"]) == 0 {
			return "", false, err
		}
		if strings.TrimSpace(p) == "" {
			return "", false, errors.New("--path was given without a folder; give one, or leave --path out")
		}
		if local && !filepath.IsAbs(p) {
			if abs, err := filepath.Abs(p); err == nil {
				p = abs
			}
		}
		return p, true, nil
	}
	theID := func(what string) (string, error) {
		if len(words) != 1 {
			return "", fmt.Errorf("action %s needs one id", what)
		}
		return words[0], validateActionID(words[0])
	}

	switch sub {
	case "register":
		id, err := theID("register")
		if err != nil {
			return req, err
		}
		title, err := one("--title")
		if err != nil {
			return req, err
		}
		desc, err := one("--description")
		if err != nil {
			return req, err
		}
		when, err := one("--when")
		if err != nil {
			return req, err
		}
		a := actionSpec{ID: id, Title: title, Description: desc, Targets: values["--target"], When: when, Command: argv,
			Install: switches["--install"]}
		p, err := a.params()
		if err != nil {
			return req, err
		}
		req.method, req.params = "action.register", p
	case "list":
		if len(words) != 0 {
			return req, errors.New("action list takes no words")
		}
		target, err := one("--target")
		if err != nil {
			return req, err
		}
		if target != "" {
			if !contains(actionTargets, target) {
				return req, errTarget(target)
			}
			req.params["target"] = target
		}
		p, given, err := path()
		if err != nil {
			return req, err
		}
		if given {
			req.params["path"] = p
		}
		req.method = "action.list"
	case "run":
		id, err := theID("run")
		if err != nil {
			return req, err
		}
		ctx := map[string]any{}
		p, given, err := path()
		if err != nil {
			return req, err
		}
		if given {
			ctx["path"] = p
		}
		req.method, req.wait = "action.run", switches["--wait"]
		req.params["id"], req.params["context"] = id, ctx
	case "remove":
		id, err := theID("remove")
		if err != nil {
			return req, err
		}
		req.method = "action.remove"
		req.params["id"] = id
	case "get":
		if len(words) != 1 || strings.TrimSpace(words[0]) == "" {
			return req, errors.New("action get needs one run id")
		}
		req.method = "action.get"
		req.params["runId"] = words[0]
		if switches["--wait"] {
			req.params["waitMs"] = actionMaxWaitMs
		}
	case "result":
		if len(words) != 0 {
			return req, fmt.Errorf("action result: unexpected %q (quote the text, or put a command after --)", strings.Join(words, " "))
		}
		var r actionResultSpec
		for flag, dst := range map[string]*string{"--toast": &r.Toast, "--tone": &r.Tone,
			"--cwd": &r.Cwd, "--title": &r.Title, "--placement": &r.Placement} {
			v, err := one(flag)
			if err != nil {
				return req, err
			}
			*dst = v
		}
		r.Open = switches["--open-terminal"]
		if r.Open {
			r.Argv = argv
			if r.Cwd != "" && local && !filepath.IsAbs(r.Cwd) {
				if abs, err := filepath.Abs(r.Cwd); err == nil {
					r.Cwd = abs
				}
			}
		} else if sawDashes || r.Cwd != "" || r.Title != "" || r.Placement != "" {
			return req, errors.New("--cwd, --title, --placement and a command after -- belong to --open-terminal")
		}
		p, err := r.params()
		if err != nil {
			return req, err
		}
		req.method, req.params = "action.result", p
	}
	return req, nil
}

func keys(m map[string][]string) []string {
	var out []string
	for k := range m {
		out = append(out, k)
	}
	return out
}

func setOf(s []string) map[string]bool {
	m := map[string]bool{}
	for _, v := range s {
		m[v] = true
	}
	return m
}

func validateActionID(id string) error {
	if id == "" || len(id) > actionMaxIDChars || !actionIDRe.MatchString(id) {
		return fmt.Errorf("action id %q: 1-%d of a-z 0-9 . _ - starting with a letter or digit", id, actionMaxIDChars)
	}
	return nil
}

func errTarget(t string) error {
	return fmt.Errorf("target %q: one of palette, folder, project, worktree or host", t)
}

// stripControl removes control characters, as the daemon does before it measures a title.
func stripControl(s string) string {
	return strings.Map(func(r rune) rune {
		if unicode.IsControl(r) {
			return -1
		}
		return r
	}, s)
}

// actionSpec is a registration, from the CLI or the MCP tool.
type actionSpec struct {
	ID, Title, Description, When string
	Targets, Command             []string
	Install                      bool
}

// params checks the registration against the contract's rules and builds action.register's params.
func (a actionSpec) params() (map[string]any, error) {
	if err := validateActionID(a.ID); err != nil {
		return nil, err
	}
	title := strings.TrimSpace(stripControl(a.Title))
	if title == "" {
		return nil, errors.New("--title is required: one line, what the menu shows")
	}
	if n := utf8.RuneCountInString(title); n > actionMaxTitleChars {
		return nil, fmt.Errorf("title is %d characters; at most %d", n, actionMaxTitleChars)
	}
	if n := utf8.RuneCountInString(a.Description); n > actionMaxDescriptionChars {
		return nil, fmt.Errorf("description is %d characters; at most %d", n, actionMaxDescriptionChars)
	}
	if len(a.Targets) == 0 {
		return nil, errors.New("give at least one --target: palette, folder, project, worktree or host")
	}
	var targets []string
	for _, t := range a.Targets {
		if !contains(actionTargets, t) {
			return nil, errTarget(t)
		}
		if !contains(targets, t) {
			targets = append(targets, t)
		}
	}
	if a.When != "" && !contains(actionWhens, a.When) {
		return nil, fmt.Errorf("when %q: one of any, repo or worktree", a.When)
	}
	if err := validateActionArgv(a.Command, false); err != nil {
		return nil, err
	}
	p := map[string]any{"id": a.ID, "title": title, "targets": targets, "command": a.Command}
	if a.Description != "" {
		p["description"] = a.Description
	}
	if a.When != "" {
		p["when"] = a.When
	}
	if a.Install {
		p["install"] = true
	}
	return p, nil
}

// validateActionArgv holds a command to the contract: 1-32 words (0 allowed for a terminal to open: the host's
// shell), each up to 1024 characters, no NUL, 8 KB in all.
func validateActionArgv(argv []string, emptyOK bool) error {
	if len(argv) == 0 && !emptyOK {
		return errors.New("give the command after --, as words (an argv, not a shell line): -- ./lint.sh --fix")
	}
	if len(argv) > actionMaxArgs {
		return fmt.Errorf("the command has %d words; at most %d", len(argv), actionMaxArgs)
	}
	total := 0
	for i, w := range argv {
		if strings.ContainsRune(w, 0) {
			return fmt.Errorf("word %d of the command contains NUL", i+1)
		}
		n := utf8.RuneCountInString(w)
		if n > actionMaxArgChars {
			return fmt.Errorf("word %d of the command is %d characters; at most %d", i+1, n, actionMaxArgChars)
		}
		total += n
	}
	if total > actionMaxCommandChars {
		return fmt.Errorf("the command is %d characters; at most %d", total, actionMaxCommandChars)
	}
	return nil
}

// actionResultSpec is what a run's command reports (action.result).
type actionResultSpec struct {
	Toast, Tone           string
	Open                  bool
	Argv                  []string
	Cwd, Title, Placement string
}

func (r actionResultSpec) params() (map[string]any, error) {
	p := map[string]any{}
	if r.Toast != "" {
		if strings.ContainsAny(r.Toast, "\r\n") {
			return nil, errors.New("--toast is one line")
		}
		if n := utf8.RuneCountInString(r.Toast); n > actionMaxToastChars {
			return nil, fmt.Errorf("--toast is %d characters; at most %d", n, actionMaxToastChars)
		}
		p["toast"] = r.Toast
	}
	if r.Tone != "" {
		if !contains(actionTones, r.Tone) {
			return nil, fmt.Errorf("--tone %q: one of ok, info, warn or bad", r.Tone)
		}
		p["tone"] = r.Tone
	}
	if r.Open {
		if strings.TrimSpace(r.Cwd) == "" {
			return nil, errors.New("--open-terminal needs --cwd: the folder it opens in")
		}
		placement := r.Placement
		if placement == "" {
			placement = "tile"
		}
		if !contains(actionPlacement, placement) {
			return nil, fmt.Errorf("--placement %q: tile or desktop", placement)
		}
		if err := validateActionArgv(r.Argv, true); err != nil {
			return nil, err
		}
		argv := r.Argv
		if argv == nil {
			argv = []string{}
		}
		open := map[string]any{"argv": argv, "cwd": r.Cwd, "placement": placement}
		if r.Title != "" {
			if n := utf8.RuneCountInString(r.Title); n > actionMaxTitleChars {
				return nil, fmt.Errorf("--title is %d characters; at most %d", n, actionMaxTitleChars)
			}
			open["title"] = r.Title
		}
		p["open"] = open
	}
	if len(p) == 0 || (len(p) == 1 && p["tone"] != nil) {
		return nil, errors.New("nothing to report: give --toast or --open-terminal")
	}
	return p, nil
}

// actionWire is one action as the daemon lists it.
type actionWire struct {
	ID             string   `json:"id"`
	Title          string   `json:"title"`
	Description    string   `json:"description"`
	Targets        []string `json:"targets"`
	When           string   `json:"when"`
	Command        []string `json:"command"`
	Source         string   `json:"source"`
	OwnerProcessID string   `json:"ownerProcessId"`
	OwnerName      string   `json:"ownerName"`
	Hidden         bool     `json:"hidden"`
	Applicable     *bool    `json:"applicable"`
	Reason         string   `json:"reason"`
}

// actionRun is one run as action.get / action.resulted carry it.
type actionRun struct {
	RunID    string  `json:"runId"`
	ActionID string  `json:"actionId"`
	Title    string  `json:"title"`
	State    string  `json:"state"`
	ExitCode *int    `json:"exitCode"`
	EndedAt  *string `json:"endedAt"`
	Error    string  `json:"error"`
	Result   *struct {
		Toast  string `json:"toast"`
		Tone   string `json:"tone"`
		Opened *struct {
			ProcessID string `json:"processId"`
			Cwd       string `json:"cwd"`
			Title     string `json:"title"`
			Placement string `json:"placement"`
		} `json:"opened"`
	} `json:"result"`
}

// ended: the run's command is gone. The daemon stamps endedAt; a state of failed (it could not start) counts too.
func (r actionRun) ended() bool {
	return (r.EndedAt != nil && *r.EndedAt != "") || r.State == "failed"
}

// failed: it could not start, said so, or exited non-zero.
func (r actionRun) failed() bool {
	return r.State == "failed" || r.Error != "" || (r.ExitCode != nil && *r.ExitCode != 0)
}

// describe is one line for a person: the toast it showed, what it opened, and how it ended.
func (r actionRun) describe() string {
	var parts []string
	if r.Result != nil {
		if r.Result.Toast != "" {
			parts = append(parts, r.Result.Toast)
		}
		if o := r.Result.Opened; o != nil {
			what := "opened a terminal in " + o.Cwd
			if o.Title != "" {
				what = "opened " + o.Title + " in " + o.Cwd
			}
			parts = append(parts, what)
		}
	}
	if len(parts) == 0 {
		parts = append(parts, "ended without a result")
	}
	return strings.Join(parts, "; ")
}

func (r actionRun) failure() string {
	name := r.ActionID
	if r.Title != "" {
		name = r.Title
	}
	switch {
	case r.Error != "":
		return fmt.Sprintf("%s failed: %s", name, r.Error)
	case r.ExitCode != nil:
		return fmt.Sprintf("%s failed with exit code %d", name, *r.ExitCode)
	}
	return name + " failed"
}

// runAction sends the request and prints its answer; the exit code.
func runAction(c caller, req actionRequest, out, errOut io.Writer) int {
	result, err := c.Call(req.method, req.params)
	if err != nil {
		fmt.Fprintf(errOut, "bctl: %s\n", actionRefusalText(err))
		return 1
	}
	printJSON := func(raw json.RawMessage) {
		var v any
		_ = json.Unmarshal(raw, &v)
		data, _ := json.Marshal(v)
		fmt.Fprintln(out, string(data))
	}
	switch req.method {
	case "action.register":
		if req.json {
			printJSON(result)
			return 0
		}
		var r struct {
			ID     string `json:"id"`
			Source string `json:"source"`
		}
		_ = json.Unmarshal(result, &r)
		fmt.Fprintf(out, "registered %s (%s)\n", r.ID, r.Source)
	case "action.remove", "action.result":
		if req.json {
			printJSON(result)
		}
	case "action.list":
		if req.json {
			printJSON(result)
			return 0
		}
		var r struct {
			Actions []actionWire `json:"actions"`
		}
		_ = json.Unmarshal(result, &r)
		fmt.Fprint(out, formatActions(r.Actions))
	case "action.run":
		var r struct {
			RunID string `json:"runId"`
		}
		_ = json.Unmarshal(result, &r)
		if !req.wait {
			if req.json {
				printJSON(result)
			} else {
				fmt.Fprintln(out, r.RunID)
			}
			return 0
		}
		raw, run, err := waitActionRun(c, r.RunID, actionMaxWaitMs)
		if err != nil {
			fmt.Fprintf(errOut, "bctl: %s\n", actionRefusalText(err))
			return 1
		}
		return printRun(raw, run, req.json, out, errOut)
	case "action.get":
		run, err := readActionRun(result)
		if err != nil {
			fmt.Fprintf(errOut, "bctl: %v\n", err)
			return 1
		}
		if req.params["waitMs"] != nil && !run.ended() {
			raw, r2, err := waitActionRun(c, run.RunID, actionMaxWaitMs)
			if err != nil {
				fmt.Fprintf(errOut, "bctl: %s\n", actionRefusalText(err))
				return 1
			}
			result, run = raw, r2
		}
		if !run.ended() {
			if req.json {
				printJSON(result)
			} else {
				fmt.Fprintf(out, "%s: running\n", run.RunID)
			}
			return 0
		}
		return printRun(result, run, req.json, out, errOut)
	}
	return 0
}

func printRun(raw json.RawMessage, run actionRun, asJSON bool, out, errOut io.Writer) int {
	if asJSON {
		var v any
		_ = json.Unmarshal(raw, &v)
		data, _ := json.Marshal(v)
		fmt.Fprintln(out, string(data))
	} else if !run.failed() || run.Result != nil {
		fmt.Fprintln(out, run.describe())
	}
	if run.failed() {
		fmt.Fprintf(errOut, "bctl: %s\n", run.failure())
		return 1
	}
	return 0
}

// readActionRun takes the run out of action.get's reply, {"run": {...}}. A reply without one is an error: read as a
// run that has not ended, it would be waited for without end.
func readActionRun(raw json.RawMessage) (actionRun, error) {
	var reply struct {
		Run *actionRun `json:"run"`
	}
	if err := json.Unmarshal(raw, &reply); err != nil {
		return actionRun{}, fmt.Errorf("unreadable action.get reply: %v", err)
	}
	if reply.Run == nil {
		return actionRun{}, errors.New("unreadable action.get reply: it carries no run")
	}
	return *reply.Run, nil
}

// waitActionRun asks action.get with waitMs until the run has ended. Each wait is bounded by the daemon (600 s);
// the daemon's heartbeat keeps the connection's silence deadline from firing meanwhile.
func waitActionRun(c caller, runID string, waitMs int) (json.RawMessage, actionRun, error) {
	for {
		raw, err := c.Call("action.get", map[string]any{"runId": runID, "waitMs": waitMs})
		if err != nil {
			return nil, actionRun{}, err
		}
		run, err := readActionRun(raw)
		if err != nil {
			return nil, actionRun{}, err
		}
		if run.ended() {
			return raw, run, nil
		}
	}
}

// formatActions is `action list`'s table.
func formatActions(actions []actionWire) string {
	if len(actions) == 0 {
		return "No actions on this host.\n"
	}
	var b strings.Builder
	for _, a := range actions {
		owner := a.Source
		if a.Source == "terminal" {
			owner = "terminal " + shortID(a.OwnerProcessID)
			if a.OwnerName != "" {
				owner += " (" + a.OwnerName + ")"
			}
		}
		if a.Hidden {
			owner += ", hidden"
		}
		fmt.Fprintf(&b, "%-22s %s  [%s]  (%s)\n", a.ID, a.Title, strings.Join(a.Targets, ","), owner)
		line := "    " + strings.Join(a.Command, " ")
		if a.When != "" && a.When != "any" {
			line += "   when " + a.When
		}
		if a.Applicable != nil && !*a.Applicable {
			line += "   not here"
			if a.Reason != "" {
				line += ": " + a.Reason
			}
		}
		b.WriteString(line + "\n")
	}
	return b.String()
}

// actionRefusalText words a refusal of action.*: the reason, and what to do about it. Never the token.
func actionRefusalText(err error) string {
	var rpc *RPCError
	if !errors.As(err, &rpc) {
		return err.Error()
	}
	if rpc.Code == -32601 {
		return "this host's BeagleTerm session server does not have UI actions yet (update BeagleTerm)"
	}
	var d struct {
		Reason string `json:"reason"`
		Field  string `json:"field"`
	}
	_ = json.Unmarshal(rpc.Data, &d)
	msg := rpc.Message
	switch d.Reason {
	case "no-identity":
		msg += " (actions are registered, run and reported by a terminal BeagleTerm started: BEAGLE_PROCESS_TOKEN is not set or not this host's)"
	case "taken":
		msg += " (another terminal holds that id: choose another, or remove it there)"
	case "too-many":
		msg += " (too many actions: remove some with bctl action remove)"
	case "not-applicable":
		msg += " (the action does not apply to that folder)"
	case "already-opened":
		msg += " (a run opens at most one terminal)"
	case "bad-path":
		msg += " (the path must be an absolute folder that exists on that host)"
	}
	if d.Field != "" && !strings.Contains(msg, d.Field) {
		msg += " [" + d.Field + "]"
	}
	return msg
}
