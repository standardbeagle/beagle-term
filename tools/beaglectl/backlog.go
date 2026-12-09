package main

import (
	"encoding/json"
	"errors"
	"fmt"
	"io"
	"os"
	"regexp"
	"strconv"
	"strings"
	"text/tabwriter"
	"unicode/utf8"
)

// beaglectl backlog …: the project's queue of agent sessions that have not started yet. The host's
// session server owns it: it resolves the project, orders the queue, decides when there is room to
// start the next one, and starts it on that host. This passes facts (a prompt, a cwd, a priority) and
// prints what the daemon answers.

const backlogUsage = `beaglectl backlog — queue agent sessions for a project; they start when there is room

  beaglectl backlog add [--project P] [--agent claude|agy] [--title T] [--cwd DIR]
                        [--priority urgent|high|normal|low] [--desktop D] [--cores N] [--mem MB]
                        [--source KIND:REF] [--url URL] [--json]
                        (-- PROMPT… | --prompt-file F | stdin)
                                    Queue an agent session; prints its id. The prompt is everything
                                    after --, the file --prompt-file names (- is stdin), or stdin when
                                    neither is given (up to 16000 characters). Without --project the
                                    project is the one your working directory is in.
  beaglectl backlog list [--project P] [--all] [--json]
                                    The queue, grouped by project: state, priority, title, what each
                                    queued item waits for, and the terminal a started one runs in.
                                    Finished items are hidden unless --all.
  beaglectl backlog remove ID       Take an item out of the queue (a running agent keeps running)
  beaglectl backlog move ID (--before ID | --top | --bottom)
                                    Reorder: just above another item (taking its priority), or to the
                                    top or bottom of its priority
  beaglectl backlog pause [--project P]     Stop starting queued items (every project, or one);
  beaglectl backlog resume [--project P]    agents already running carry on
  beaglectl backlog retry ID        Queue a failed or finished item again
  beaglectl backlog clear [--project P]     Forget finished and failed items (their terminals and
                                    worktrees are left alone)

Every command takes --host and --json.`

const (
	backlogMaxPrompt = 16000
	backlogMaxTitle  = 120
	// backlogMaxPromptBytes bounds what is read from a file or stdin before the character count:
	// 16000 characters are at most four bytes each in UTF-8.
	backlogMaxPromptBytes = backlogMaxPrompt * 4
)

var (
	backlogAgents     = []string{"claude", "agy"}
	backlogPriorities = []string{"urgent", "high", "normal", "low"}
	backlogSourceKind = regexp.MustCompile(`^[A-Za-z0-9_.-]{1,32}$`)
)

// callerToken: the daemon may record which terminal queued an item.
func init() { callerTokenMethods = append(callerTokenMethods, "backlog.") }

// backlogSource is where an item came from: the tool that queued it, and what it refers to there.
type backlogSource struct {
	Kind string  `json:"kind"`
	Ref  string  `json:"ref,omitempty"`
	URL  *string `json:"url,omitempty"`
}

// parseBacklogSource reads KIND:REF (split at the first ":", so a ref may hold colons) or a bare KIND.
func parseBacklogSource(s string) (backlogSource, error) {
	kind, ref, _ := strings.Cut(s, ":")
	if !backlogSourceKind.MatchString(kind) {
		return backlogSource{}, fmt.Errorf("--source %q: want KIND:REF, KIND being 1-32 of A-Z a-z 0-9 _ . -", s)
	}
	return backlogSource{Kind: kind, Ref: ref}, nil
}

// backlogAdd is everything an add carries before it becomes params; the CLI and the MCP tool fill it.
type backlogAdd struct {
	Project, Cwd, Agent, Prompt, Title, Priority, Desktop string
	Cores, MemMb                                          int
	Source                                                backlogSource
}

// params validates the add and builds backlog.add's params. callerCwd is sent as cwd when neither a
// project nor a cwd is named: the daemon resolves the project from it.
func (a backlogAdd) params(callerCwd string) (map[string]any, error) {
	if strings.TrimSpace(a.Prompt) == "" {
		return nil, errors.New("the prompt is empty (give it after --, with --prompt-file, or on stdin)")
	}
	if n := utf8.RuneCountInString(a.Prompt); n > backlogMaxPrompt {
		return nil, fmt.Errorf("the prompt is %d characters; at most %d", n, backlogMaxPrompt)
	}
	if n := utf8.RuneCountInString(a.Title); n > backlogMaxTitle {
		return nil, fmt.Errorf("title is %d characters; at most %d", n, backlogMaxTitle)
	}
	if a.Agent != "" && !oneOf(a.Agent, backlogAgents) {
		return nil, fmt.Errorf("agent %q: one of %s", a.Agent, strings.Join(backlogAgents, ", "))
	}
	if a.Priority != "" && !oneOf(a.Priority, backlogPriorities) {
		return nil, fmt.Errorf("priority %q: one of %s", a.Priority, strings.Join(backlogPriorities, ", "))
	}
	if a.Cores < 0 || a.MemMb < 0 {
		return nil, errors.New("cores and memory are positive numbers")
	}
	if a.Source.Kind == "" || !backlogSourceKind.MatchString(a.Source.Kind) {
		return nil, fmt.Errorf("source kind %q: 1-32 of A-Z a-z 0-9 _ . -", a.Source.Kind)
	}
	params := map[string]any{"prompt": a.Prompt, "source": a.Source}
	for k, v := range map[string]string{"project": a.Project, "agent": a.Agent, "title": a.Title,
		"priority": a.Priority, "desktop": a.Desktop, "cwd": a.Cwd} {
		if v != "" {
			params[k] = v
		}
	}
	if a.Project == "" && a.Cwd == "" && callerCwd != "" {
		params["cwd"] = callerCwd
	}
	if a.Cores > 0 || a.MemMb > 0 {
		est := map[string]any{}
		if a.Cores > 0 {
			est["cores"] = a.Cores
		}
		if a.MemMb > 0 {
			est["memMb"] = a.MemMb
		}
		params["estimate"] = est
	}
	return params, nil
}

// backlogRefusalText words a refusal of backlog.*: the daemon's message, a hint for its data.reason,
// and the candidates of an ambiguous project.
func backlogRefusalText(err error) string {
	var rpc *RPCError
	if !errors.As(err, &rpc) {
		return err.Error()
	}
	var d struct {
		Reason     string `json:"reason"`
		Candidates []struct {
			Key  string `json:"key"`
			Name string `json:"name"`
		} `json:"candidates"`
	}
	_ = json.Unmarshal(rpc.Data, &d)
	msg := rpc.Message
	switch d.Reason {
	case "unknown-project":
		msg += " (name one with --project: a key, a name or a path inside a checkout)"
	case "ambiguous-project":
		msg += " (name one with --project)"
	case "not-found":
		msg += " (beaglectl backlog list --all shows the ids)"
	case "starting":
		msg += " (it is starting; try again in a moment)"
	case "not-queued":
		msg += " (it has started)"
	}
	if len(d.Candidates) > 0 {
		var c []string
		for _, x := range d.Candidates {
			c = append(c, fmt.Sprintf("%s (%s)", x.Name, x.Key))
		}
		msg += ": " + strings.Join(c, ", ")
	}
	return msg
}

// backlogItem is the part of an item the list prints.
type backlogItem struct {
	ID          string  `json:"id"`
	Project     string  `json:"project"`
	ProjectName string  `json:"projectName"`
	Agent       string  `json:"agent"`
	Title       string  `json:"title"`
	Priority    string  `json:"priority"`
	State       string  `json:"state"`
	Reason      *string `json:"reason"`
	WaitingFor  *string `json:"waitingFor"`
	WaitingText *string `json:"waitingText"`
	ProcessID   *string `json:"processId"`
	Activity    *string `json:"activity"`
	ExitCode    *int    `json:"exitCode"`
}

// backlogPaused is the pause state: everything, or the listed projects.
type backlogPaused struct {
	Global   bool     `json:"global"`
	Projects []string `json:"projects"`
}

type backlogListReply struct {
	Items      []backlogItem `json:"items"`
	Paused     backlogPaused `json:"paused"`
	MaxRunning int           `json:"maxRunning"`
	Running    int           `json:"running"`
	Capacity   *struct {
		Provider string `json:"provider"`
		State    string `json:"state"`
		Text     string `json:"text"`
	} `json:"capacity"`
}

func deref(s *string) string {
	if s == nil {
		return ""
	}
	return *s
}

// backlogShort cuts text to one line of at most n characters.
func backlogShort(s string, n int) string {
	s = strings.Join(strings.Fields(s), " ")
	if utf8.RuneCountInString(s) > n {
		s = string([]rune(s)[:n-1]) + "…"
	}
	return s
}

// printBacklog writes the header (pause, running/maxRunning, capacity) and one table per project, in
// the order the daemon listed them. Finished items are left out unless all.
func printBacklog(out io.Writer, r backlogListReply, all bool) {
	head := fmt.Sprintf("running %d/%d", r.Running, r.MaxRunning)
	if r.Paused.Global {
		head = "PAUSED  " + head
	}
	if r.Capacity != nil && r.Capacity.Text != "" {
		head += "  capacity: " + r.Capacity.Text
	}
	fmt.Fprintln(out, head)

	pausedProject := map[string]bool{}
	for _, p := range r.Paused.Projects {
		pausedProject[p] = true
	}
	var order []string
	groups := map[string][]backlogItem{}
	names := map[string]string{}
	for _, it := range r.Items {
		if it.State == "finished" && !all {
			continue
		}
		if _, ok := groups[it.Project]; !ok {
			order = append(order, it.Project)
		}
		groups[it.Project] = append(groups[it.Project], it)
		if it.ProjectName != "" {
			names[it.Project] = it.ProjectName
		}
	}
	if len(order) == 0 {
		fmt.Fprintln(out, "(the backlog is empty)")
		return
	}
	for _, key := range order {
		name := names[key]
		if name == "" {
			name = key
		}
		line := fmt.Sprintf("\n%s  (%s)", name, key)
		if pausedProject[key] {
			line += "  PAUSED"
		}
		fmt.Fprintln(out, line)
		w := tabwriter.NewWriter(out, 0, 0, 2, ' ', 0)
		fmt.Fprintln(w, "  STATE\tPRIORITY\tTITLE\tWAITING / REASON\tPROCESS\tID")
		for _, it := range groups[key] {
			state := it.State
			if a := deref(it.Activity); a != "" && it.State == "running" {
				state += "/" + a
			}
			note := deref(it.WaitingText)
			if note == "" {
				note = deref(it.WaitingFor)
			}
			if r := deref(it.Reason); r != "" {
				if note != "" {
					note += "; "
				}
				note += r
			}
			if it.ExitCode != nil && it.State != "queued" {
				if note != "" {
					note += "; "
				}
				note += fmt.Sprintf("exit %d", *it.ExitCode)
			}
			proc := deref(it.ProcessID)
			if note == "" {
				note = "-"
			}
			if proc == "" {
				proc = "-"
			}
			fmt.Fprintf(w, "  %s\t%s\t%s\t%s\t%s\t%s\n", state, it.Priority, backlogShort(it.Title, 60), backlogShort(note, 60), proc, it.ID)
		}
		_ = w.Flush()
	}
}

// filterFinished drops finished items from a backlog.list reply, keeping every other field as the
// daemon sent it.
func filterFinished(raw json.RawMessage) json.RawMessage {
	var m map[string]json.RawMessage
	if json.Unmarshal(raw, &m) != nil {
		return raw
	}
	var items []json.RawMessage
	if json.Unmarshal(m["items"], &items) != nil {
		return raw
	}
	kept := make([]json.RawMessage, 0, len(items))
	for _, it := range items {
		var s struct {
			State string `json:"state"`
		}
		if json.Unmarshal(it, &s) == nil && s.State == "finished" {
			continue
		}
		kept = append(kept, it)
	}
	m["items"], _ = json.Marshal(kept)
	b, err := json.Marshal(m)
	if err != nil {
		return raw
	}
	return b
}

func cmdBacklog(args []string) {
	if len(args) == 0 || args[0] == "--help" || args[0] == "-h" || args[0] == "help" {
		fmt.Fprintln(os.Stderr, backlogUsage)
		if len(args) == 0 {
			os.Exit(1)
		}
		return
	}
	host, rest := takeHostFlag(args[1:])
	c, err := connectForOp(host)
	if err != nil {
		fatal(err.Error())
	}
	defer c.Close()
	env := backlogEnv{
		stdin:    func() (string, error) { return readBoundedStdin(backlogMaxPromptBytes) },
		stdinTTY: stdinIsTerminal,
		readFile: os.ReadFile,
		getwd:    os.Getwd,
	}
	os.Exit(runBacklog(c, args[0], rest, env, os.Stdout, os.Stderr))
}

// backlogEnv is what runBacklog reads from outside the connection; the tests replace it.
type backlogEnv struct {
	stdin    func() (string, error)
	stdinTTY func() bool
	readFile func(string) ([]byte, error)
	getwd    func() (string, error)
}

func stdinIsTerminal() bool {
	st, err := os.Stdin.Stat()
	return err == nil && st.Mode()&os.ModeCharDevice != 0
}

// readBoundedStdin reads stdin, refusing more than limit bytes.
func readBoundedStdin(limit int) (string, error) {
	b, err := io.ReadAll(io.LimitReader(os.Stdin, int64(limit)+1))
	if err != nil {
		return "", err
	}
	if len(b) > limit {
		return "", fmt.Errorf("stdin is more than %d bytes", limit)
	}
	return string(b), nil
}

// splitAtDashes splits args at the first "--": the flags before it, the words after it (nil when absent).
func splitAtDashes(args []string) ([]string, []string, bool) {
	for i, a := range args {
		if a == "--" {
			return args[:i], args[i+1:], true
		}
	}
	return args, nil, false
}

func runBacklog(c caller, sub string, args []string, env backlogEnv, out, errOut io.Writer) int {
	fail := func(format string, a ...any) int {
		fmt.Fprintf(errOut, "beaglectl: "+format+"\n", a...)
		return 1
	}
	flags, words, hasDashes := splitAtDashes(args)
	asJSON := hasFlag(flags, "--json")
	flags = dropFlag(flags, "--json")
	call := func(method string, params map[string]any) (json.RawMessage, int) {
		raw, err := c.Call(method, params)
		if err != nil {
			var rpc *RPCError
			if errors.As(err, &rpc) && rpc.Reason() == "not-found" {
				fmt.Fprintf(errOut, "beaglectl: %s\n", backlogRefusalText(err))
				return nil, exitNotFound
			}
			return nil, fail("%s", backlogRefusalText(err))
		}
		return raw, 0
	}
	// item prints an {item} reply: the whole reply with --json, else the id and a line about it.
	item := func(raw json.RawMessage, verb string) int {
		if asJSON {
			fmt.Fprintln(out, string(raw))
			return 0
		}
		var r struct {
			Item backlogItem `json:"item"`
		}
		_ = json.Unmarshal(raw, &r)
		fmt.Fprintln(out, r.Item.ID)
		line := fmt.Sprintf("%s: %s, %s", verb, r.Item.State, r.Item.Priority)
		if w := deref(r.Item.WaitingText); w != "" {
			line += " - " + w
		}
		if p := r.Item.ProjectName; p != "" {
			line += " (" + p + ")"
		}
		fmt.Fprintln(errOut, line)
		return 0
	}
	if hasDashes && sub != "add" {
		return fail("backlog %s takes no -- (beaglectl backlog --help)", sub)
	}
	oneID := func(usage string) (string, int) {
		if len(flags) != 1 || strings.HasPrefix(flags[0], "--") {
			return "", fail("usage: beaglectl backlog %s", usage)
		}
		return flags[0], 0
	}

	switch sub {
	case "add":
		var a backlogAdd
		var promptFile, source, url, cores, mem string
		a.Project, flags = takeStringFlag(flags, "--project")
		a.Agent, flags = takeStringFlag(flags, "--agent")
		a.Title, flags = takeStringFlag(flags, "--title")
		a.Cwd, flags = takeStringFlag(flags, "--cwd")
		a.Priority, flags = takeStringFlag(flags, "--priority")
		a.Desktop, flags = takeStringFlag(flags, "--desktop")
		cores, flags = takeStringFlag(flags, "--cores")
		mem, flags = takeStringFlag(flags, "--mem")
		source, flags = takeStringFlag(flags, "--source")
		url, flags = takeStringFlag(flags, "--url")
		promptFile, flags = takeStringFlag(flags, "--prompt-file")
		if len(flags) != 0 {
			return fail("backlog add: unexpected %q (the prompt goes after --; beaglectl backlog --help)", strings.Join(flags, " "))
		}
		for _, n := range []struct {
			flag, v string
			dst     *int
		}{{"--cores", cores, &a.Cores}, {"--mem", mem, &a.MemMb}} {
			if n.v == "" {
				continue
			}
			v, err := strconv.Atoi(n.v)
			if err != nil || v < 1 {
				return fail("%s %q: a whole number above 0", n.flag, n.v)
			}
			*n.dst = v
		}
		a.Source = backlogSource{Kind: "beaglectl"}
		if source != "" {
			s, err := parseBacklogSource(source)
			if err != nil {
				return fail("%v", err)
			}
			a.Source = s
		}
		if url != "" {
			a.Source.URL = &url
		}
		if a.Cwd != "" {
			a.Cwd = absPath(a.Cwd)
		}
		switch {
		case hasDashes && promptFile != "":
			return fail("backlog add: give the prompt after -- or with --prompt-file, not both")
		case hasDashes:
			a.Prompt = strings.Join(words, " ")
		case promptFile != "" && promptFile != "-":
			b, err := readBounded(env.readFile, promptFile, backlogMaxPromptBytes)
			if err != nil {
				return fail("%v", err)
			}
			a.Prompt = strings.TrimRight(string(b), "\r\n")
		default:
			if promptFile == "" && env.stdinTTY != nil && env.stdinTTY() {
				return fail("backlog add: no prompt (give it after --, with --prompt-file, or pipe it on stdin)")
			}
			s, err := env.stdin()
			if err != nil {
				return fail("reading stdin: %v", err)
			}
			a.Prompt = strings.TrimRight(s, "\r\n")
		}
		cwd := ""
		if a.Project == "" && a.Cwd == "" {
			wd, err := env.getwd()
			if err != nil {
				return fail("backlog add: no current directory (name a project with --project): %v", err)
			}
			cwd = wd
		}
		params, err := a.params(cwd)
		if err != nil {
			return fail("backlog add: %v", err)
		}
		raw, code := call("backlog.add", params)
		if code != 0 {
			return code
		}
		return item(raw, "queued")

	case "list", "ls":
		project, rest := takeStringFlag(flags, "--project")
		all := hasFlag(rest, "--all")
		rest = dropFlag(rest, "--all")
		if len(rest) != 0 {
			return fail("backlog list: unexpected %q", strings.Join(rest, " "))
		}
		params := map[string]any{}
		if project != "" {
			params["project"] = project
		}
		raw, code := call("backlog.list", params)
		if code != 0 {
			return code
		}
		if asJSON {
			if !all {
				raw = filterFinished(raw)
			}
			fmt.Fprintln(out, string(raw))
			return 0
		}
		var r backlogListReply
		if err := json.Unmarshal(raw, &r); err != nil {
			return fail("backlog list: unreadable reply: %v", err)
		}
		printBacklog(out, r, all)
		return 0

	case "remove", "rm":
		id, code := oneID("remove ID")
		if code != 0 {
			return code
		}
		raw, code := call("backlog.remove", map[string]any{"id": id})
		if code != 0 {
			return code
		}
		if asJSON {
			fmt.Fprintln(out, string(raw))
		} else {
			fmt.Fprintf(out, "removed %s\n", id)
		}
		return 0

	case "move":
		before, rest := takeStringFlag(flags, "--before")
		top, bottom := hasFlag(rest, "--top"), hasFlag(rest, "--bottom")
		rest = dropFlag(dropFlag(rest, "--top"), "--bottom")
		picked := 0
		for _, b := range []bool{before != "", top, bottom} {
			if b {
				picked++
			}
		}
		if len(rest) != 1 || strings.HasPrefix(rest[0], "--") || picked != 1 {
			return fail("usage: beaglectl backlog move ID (--before ID | --top | --bottom)")
		}
		params := map[string]any{"id": rest[0]}
		switch {
		case before != "":
			params["beforeId"] = before
		case top:
			params["position"] = "top"
		default:
			params["position"] = "bottom"
		}
		raw, code := call("backlog.reorder", params)
		if code != 0 {
			return code
		}
		return item(raw, "moved")

	case "pause", "resume":
		project, rest := takeStringFlag(flags, "--project")
		if len(rest) != 0 {
			return fail("usage: beaglectl backlog %s [--project P]", sub)
		}
		params := map[string]any{}
		if project != "" {
			params["project"] = project
		}
		raw, code := call("backlog."+sub, params)
		if code != 0 {
			return code
		}
		if asJSON {
			fmt.Fprintln(out, string(raw))
			return 0
		}
		var r struct {
			Paused backlogPaused `json:"paused"`
		}
		_ = json.Unmarshal(raw, &r)
		fmt.Fprintln(out, pausedText(r.Paused))
		return 0

	case "clear":
		project, rest := takeStringFlag(flags, "--project")
		if len(rest) != 0 {
			return fail("usage: beaglectl backlog clear [--project P]")
		}
		params := map[string]any{}
		if project != "" {
			params["project"] = project
		}
		raw, code := call("backlog.clear", params)
		if code != 0 {
			return code
		}
		if asJSON {
			fmt.Fprintln(out, string(raw))
			return 0
		}
		var r struct {
			Removed int `json:"removed"`
		}
		_ = json.Unmarshal(raw, &r)
		fmt.Fprintf(out, "cleared %d finished item(s)\n", r.Removed)
		return 0

	case "retry":
		id, code := oneID("retry ID")
		if code != 0 {
			return code
		}
		raw, code := call("backlog.retry", map[string]any{"id": id})
		if code != 0 {
			return code
		}
		return item(raw, "queued again")
	}
	return fail("unknown backlog command %q (beaglectl backlog --help)", sub)
}

// pausedText says what is paused after a pause or resume.
func pausedText(p backlogPaused) string {
	switch {
	case p.Global && len(p.Projects) > 0:
		return "paused: everything (and projects " + strings.Join(p.Projects, ", ") + ")"
	case p.Global:
		return "paused: everything (running agents carry on)"
	case len(p.Projects) > 0:
		return "paused projects: " + strings.Join(p.Projects, ", ")
	}
	return "not paused: queued items start when there is room"
}
