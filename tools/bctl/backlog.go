package main

import (
	"encoding/json"
	"errors"
	"fmt"
	"io"
	"os"
	"regexp"
	"slices"
	"sort"
	"strconv"
	"strings"
	"text/tabwriter"
	"time"
	"unicode/utf8"
)

// bctl backlog …: the project's queue of agent sessions that have not started yet. The host's
// session server owns it: it resolves the project, orders the queue, decides when there is room to
// start the next one, and starts it on that host. This passes facts (a prompt, a cwd, a priority) and
// prints what the daemon answers.

const backlogUsage = `bctl backlog — queue agent sessions for a project; they start when they are ready and there is room

  bctl backlog add [--project P] [--agent claude|agy] [--model M] [--effort E]
                        [--title T] [--cwd DIR] [--branch B] [--proof KIND=WHEN,…]
                        [--priority urgent|high|normal|low] [--desktop D] [--cores N] [--mem MB]
                        [--source KIND:REF] [--url URL] [--settles-branches] [--json]
                        (-- PROMPT… | --prompt-file F | stdin)
                                    Queue an agent session; prints its id. The prompt is everything
                                    after --, the file --prompt-file names (- is stdin), or stdin when
                                    neither is given (up to 16000 characters). Without --project the
                                    project is the one your working directory is in. Without --agent
                                    this host picks one when it starts: claude, or agy while claude is
                                    missing or its account is short. A model or an effort is one
                                    agent's own, so give them with --agent. Without --model
                                    and --effort the agent runs as its CLI is set; source list prints
                                    the models and efforts this host takes. --branch: its work
                                    starts from that branch of the repository and is merged there;
                                    without it that is the project's (plans --project P --branch B),
                                    else the repository's default. --settles-branches: this
                                    item merges or drops every branch left over in the project, so it
                                    is not held by them; one per project, and it needs no prompt.
  bctl backlog list [--project P] [--all] [--json]
                                    The queue, grouped by project: state, priority, title, what each
                                    queued item waits for, and the terminal a started one runs in.
                                    Finished items are hidden unless --all.
  bctl backlog remove ID       Take an item out of the queue (a running agent keeps running)
  bctl backlog plan [--project P] [--move ID (--before ID | --top | --bottom) [--priority P]] [--json]
                                    When each item is likely to start and end, as measured on earlier
                                    runs here. With --move: what that move would make earlier and
                                    later. Nothing is changed.
  bctl backlog move ID (--before ID | --top | --bottom) [--priority P] [--order T]
                                    Reorder: just above another item (taking its priority), or to the
                                    top or bottom of its priority, or of the one given; prints the
                                    move that undoes it, refused once somebody else has moved the
                                    item. --order: only if the queue is still the one a plan showed
  bctl backlog assign ID [--agent claude|agy|any] [--model M] [--effort E] [--here]
                                    Change who does an item that has not started: any leaves the agent
                                    to this host, and default leaves the model or the effort to the
                                    agent's CLI. --here: this host takes an item that has no host yet;
                                    without it, a connected host with room does
  bctl backlog pause [--project P]     Stop starting queued items (every project, or one);
  bctl backlog resume [--project P]    agents already running carry on
  bctl backlog limit N         At most N agents at once (1 to 64), from now on and after a restart; when
                                    there are fewer than now, none is ended and no new one starts until
                                    enough have finished. With no limit set, the machine's room and
                                    the AI accounts decide
  bctl backlog retry ID        Queue a failed or finished item again
  bctl backlog clear [--project P]     Forget finished and failed items (their terminals and
                                    worktrees are left alone)
  bctl backlog source add KIND [--project P] [--agent claude|agy] [--model M] [--effort E]
                        [--rule TAG=AGENT[:MODEL[:EFFORT]] …] [NAME=VALUE…]
                                    Import another tracker's ready work into a project's queue, e.g.
                                    source add worktrack workspace=alpha tag=agent. Each item's lease
                                    in that tracker is taken just before it starts, renewed while it
                                    runs, and completed or given back when it ends.
                                    --rule: a task with that tag starts on that agent and model
                                    instead; the first that fits counts, in the order given, e.g.
                                    --rule neon=agy:gemini-4-neon-high
  bctl backlog source set ID [--agent claude|agy] [--model M] [--effort E]
                        [--rule TAG=AGENT[:MODEL[:EFFORT]] … | --no-rules] [--ask-permissions]
                                    Change what it starts, for the items it imports from now on.
                                    --model default and --effort default leave it to the agent's CLI;
                                    --rule replaces all its rules. --ask-permissions has agy ask for
                                    permission also in a worktree of its own; only the user can end
                                    that, in the window, or remove such a source
  bctl backlog source list     The sources, with what each last pull found, the kinds
                                    this host has with the settings each takes, and the models and
                                    efforts of each agent
  bctl backlog source remove ID
                                    Stop importing (its queued items leave the backlog; refused while
                                    one of them runs)
` + backlogReadyUsage + `

Every command takes --host and --json.`

const (
	backlogMaxPrompt = 16000
	backlogMaxTitle  = 120
	// backlogMostRunning is the daemon's own bound (BacklogSettings.MostRunning).
	backlogMostRunning = 64
	// backlogMaxPromptBytes bounds what is read from a file or stdin before the character count:
	// 16000 characters are at most four bytes each in UTF-8.
	backlogMaxPromptBytes = backlogMaxPrompt * 4
)

var (
	backlogAgents     = []string{"claude", "agy"}
	backlogPriorities = []string{"urgent", "high", "normal", "medium", "low"}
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
	Project, Cwd, Agent, Model, Effort, Prompt, Title, Priority, Desktop string
	Cores, MemMb                                                         int
	Source                                                               backlogSource
	// Branch is where its work starts and ends; empty: the project's, else the repository's default.
	Branch string
	// Proof is what it is to bring when it is finished ("video=never"); empty: what its project wants.
	Proof string
	// SettlesBranches: it settles all that is left over in the project; the daemon has the prompt when none is given.
	SettlesBranches bool
}

// params validates the add and builds backlog.add's params. callerCwd is sent as cwd when neither a
// project nor a cwd is named: the daemon resolves the project from it.
func (a backlogAdd) params(callerCwd string) (map[string]any, error) {
	if strings.TrimSpace(a.Prompt) == "" && !a.SettlesBranches {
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
	a.Priority = backlogPriority(a.Priority)
	params := map[string]any{"prompt": a.Prompt, "source": a.Source}
	for k, v := range map[string]string{"project": a.Project, "agent": a.Agent, "model": a.Model, "effort": a.Effort, "title": a.Title,
		"priority": a.Priority, "desktop": a.Desktop, "cwd": a.Cwd, "baseBranch": a.Branch, "proof": a.Proof} {
		if v != "" {
			params[k] = v
		}
	}
	if a.SettlesBranches {
		params["settlesBranches"] = true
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
	msg := rpc.Message
	switch rpc.Reason() {
	case "unknown-project":
		msg += " (name one with --project: a key, a name or a path inside a checkout)"
	case "ambiguous-project":
		msg += " (name one with --project)"
	case "not-found":
		msg += " (bctl backlog list --all shows the ids)"
	case "starting":
		msg += " (it is starting; try again in a moment)"
	case "not-queued":
		msg += " (it has started)"
	}
	if text := candidatesText(rpc); text != "" {
		msg += ": " + text
	}
	return msg
}

// backlogStart is what an agent is started on; no model or effort is what its CLI is set to.
type backlogStart struct {
	Agent  string  `json:"agent"`
	Model  *string `json:"model"`
	Effort *string `json:"effort"`
}

// String is "agy gemini-4-neon-high", "claude opus, high effort".
func (s backlogStart) String() string {
	text := s.Agent
	if text == "" {
		return "any agent"
	}
	if m := deref(s.Model); m != "" {
		text += " " + m
	}
	if e := deref(s.Effort); e != "" {
		text += ", " + e + " effort"
	}
	return text
}

// takeAssignment takes --agent, --model and --effort of an item: "any" and "default" are null, which leaves it open.
func takeAssignment(args []string) (map[string]any, []string, error) {
	params := map[string]any{}
	for _, f := range []struct{ name, open string }{{"agent", "any"}, {"model", "default"}, {"effort", "default"}} {
		var v string
		if v, args = takeStringFlag(args, "--"+f.name); v == f.open {
			params[f.name] = nil
		} else if v != "" {
			params[f.name] = v
		}
	}
	if a, ok := params["agent"].(string); ok && !oneOf(a, backlogAgents) {
		return nil, args, fmt.Errorf("--agent %q: want one of %s, any", a, strings.Join(backlogAgents, ", "))
	}
	return params, args, nil
}

// checkAssigned refuses an answer whose item does not start on what was asked: a session server from before "assign" changes nothing and says so to nobody.
func checkAssigned(raw json.RawMessage, asked map[string]any) error {
	var r struct {
		Item map[string]any `json:"item"`
	}
	if err := json.Unmarshal(raw, &r); err != nil {
		return fmt.Errorf("the session server's answer can't be read: %v", err)
	}
	for _, name := range []string{"agent", "model", "effort"} {
		if want, ok := asked[name]; ok && r.Item[name] != want {
			return fmt.Errorf("its %s was not changed: this host's session server is too old for that", name)
		}
	}
	return nil
}

// checkAddKept refuses an answer to an add whose item leaves out the branch or the proof asked for: an older session server ignores them,
// and the work would start from the repository's default, or be asked for other proof. The item is taken out again.
func checkAddKept(raw json.RawMessage, params map[string]any, remove func(id string) error) error {
	for _, k := range []struct{ name, old, without string }{
		{"baseBranch", "this host's session server is too old to start work from a branch", "it"},
		{"proof", "this host's session server is too old to be told what proof a task brings", "that"},
	} {
		want, _ := params[k.name].(string)
		if want == "" {
			continue
		}
		var r struct {
			Item map[string]any `json:"item"`
		}
		if err := json.Unmarshal(raw, &r); err != nil {
			return fmt.Errorf("the session server's answer can't be read: %v", err)
		}
		// The proof comes back in the daemon's own order.
		if got, _ := r.Item[k.name].(string); got == want || k.name == "proof" && got != "" {
			continue
		}
		id, _ := r.Item["id"].(string)
		if err := remove(id); err != nil {
			return fmt.Errorf("%s, and %s is in the backlog without %s: remove it (%v)", k.old, id, k.without, err)
		}
		return errors.New(k.old + "; nothing was queued")
	}
	return nil
}

// backlogTagRule sends a source's items with Tag to an agent, model and effort of their own.
type backlogTagRule struct {
	Tag string `json:"tag"`
	backlogStart
}

// parseBacklogRule reads TAG=AGENT[:MODEL[:EFFORT]], split at the last "=", so a tag may hold one.
func parseBacklogRule(s string) (map[string]any, error) {
	at := strings.LastIndex(s, "=")
	parts := strings.Split(s[at+1:], ":")
	if at < 1 || len(parts) > 3 || !oneOf(parts[0], backlogAgents) {
		return nil, fmt.Errorf("--rule %q: want TAG=AGENT[:MODEL[:EFFORT]], AGENT being one of %s", s, strings.Join(backlogAgents, ", "))
	}
	rule := map[string]any{"tag": s[:at], "agent": parts[0]}
	for i, name := range []string{"model", "effort"} {
		if len(parts) > i+1 && parts[i+1] != "" {
			rule[name] = parts[i+1]
		}
	}
	return rule, nil
}

// takeSourceStart takes --agent, --model, --effort and --rule: what a source's items start, with only what was given.
func takeSourceStart(args []string) (map[string]any, []string, error) {
	params := map[string]any{}
	for _, name := range []string{"agent", "model", "effort"} {
		var v string
		if v, args = takeStringFlag(args, "--"+name); v == "default" && name != "agent" {
			params[name] = nil
		} else if v != "" {
			params[name] = v
		}
	}
	if a, ok := params["agent"].(string); ok && !oneOf(a, backlogAgents) {
		return nil, nil, fmt.Errorf("agent %q: one of %s", a, strings.Join(backlogAgents, ", "))
	}
	given, args := takeStringFlags(args, "--rule")
	var rules []any
	for _, g := range given {
		rule, err := parseBacklogRule(g)
		if err != nil {
			return nil, nil, err
		}
		rules = append(rules, rule)
	}
	if rules != nil {
		params["rules"] = rules
	}
	return params, args, nil
}

// backlogItem is the part of an item the list prints.
type backlogItem struct {
	ID          string `json:"id"`
	Project     string `json:"project"`
	ProjectName string `json:"projectName"`
	backlogStart
	// Permissions is set when agy was to ask only before risky commands: whether it does, in the daemon's words.
	Permissions *struct {
		Text string `json:"text"`
	} `json:"permissions"`
	Title       string  `json:"title"`
	BaseBranch  *string `json:"baseBranch"`
	Priority    string  `json:"priority"`
	State       string  `json:"state"`
	Reason      *string `json:"reason"`
	WaitingFor  *string `json:"waitingFor"`
	WaitingText *string `json:"waitingText"`
	ProcessID   *string `json:"processId"`
	Activity    *string `json:"activity"`
	// Slot is set while a running item's agent is not working: whether it still counts towards the running cap.
	Slot *backlogSlot `json:"slot"`
	// NotBegun is set while a running item's agent has done nothing yet: what its screen waits for, in the daemon's words.
	NotBegun *struct {
		Text string `json:"text"`
	} `json:"notBegun"`
	// Close is what becomes of the session of a finished item, in the daemon's words: what keeps it open, or that it closed itself.
	Close *struct {
		Step string `json:"step"`
		Text string `json:"text"`
		// At is since when it is so: when a closed one closed.
		At *time.Time `json:"at"`
	} `json:"close"`
	LastMessage *string `json:"lastMessage"`
	// Planning is absent on a host that starts items without a plan.
	Planning *backlogPlanning `json:"planning"`
	ExitCode *int             `json:"exitCode"`
	Unsolved bool             `json:"unsolved"`
	// Unclosed is set when its agent ended and never said how: the daemon's words, with the way to settle it.
	Unclosed *string `json:"unclosed"`
	Source   *struct {
		Kind string  `json:"kind"`
		Ref  *string `json:"ref"`
	} `json:"source"`
	Lease *struct {
		State string  `json:"state"`
		Note  *string `json:"note"`
	} `json:"lease"`
}

// importedFrom names the tracker an item was imported from ("worktrack 019b…"), or "" for one typed here.
func (it backlogItem) importedFrom() string {
	if it.Source == nil {
		return ""
	}
	switch it.Source.Kind {
	case "", "window", "client", cliName, legacyCLIName, "mcp":
		return ""
	}
	if ref := deref(it.Source.Ref); ref != "" {
		return it.Source.Kind + " " + ref
	}
	return it.Source.Kind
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
	LimitSet   *bool         `json:"limitSet"` // nil: a daemon that does not say
	Running    int           `json:"running"`
	// SettingsProblem says why the host's settings file does not count.
	SettingsProblem string `json:"settingsProblem"`
	// FinishedWaiting counts the running items whose agent is done: their terminals wait for the user.
	FinishedWaiting int `json:"finishedWaiting"`
	Capacity        *struct {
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

type backlogSlot struct {
	Held      bool       `json:"held"`
	IdleSince *time.Time `json:"idleSince"`
	Text      *string    `json:"text"`
}

// note is the server's words about an idle agent's slot, led by since when it is idle so a cut line keeps it.
func (s backlogSlot) note() string {
	text := deref(s.Text)
	if text == "" || s.IdleSince == nil {
		return text
	}
	return userFormats().clock(*s.IdleSince, time.Now()) + ": " + text
}

// printBacklog writes the header (pause, running/maxRunning, capacity) and one table per project, in
// the order the daemon listed them. Finished items are left out unless all.
func printBacklog(out io.Writer, r backlogListReply, all bool) {
	head := fmt.Sprintf("running %d/%d", r.Running, r.MaxRunning)
	if r.LimitSet != nil && !*r.LimitSet {
		head = fmt.Sprintf("running %d, no limit set (as the machine has room and the AI accounts last, up to %d)", r.Running, r.MaxRunning)
	}
	if r.FinishedWaiting > 0 {
		head += fmt.Sprintf(", %d finished and waiting for you", r.FinishedWaiting)
	}
	if r.Paused.Global {
		head = "PAUSED  " + head
	}
	if r.Capacity != nil && r.Capacity.Text != "" {
		head += "  capacity: " + r.Capacity.Text
	}
	fmt.Fprintln(out, head)
	if r.SettingsProblem != "" {
		fmt.Fprintln(out, r.SettingsProblem)
	}

	pausedProject := map[string]bool{}
	for _, p := range r.Paused.Projects {
		pausedProject[p] = true
	}
	var order []string
	groups := map[string][]backlogItem{}
	names := map[string]string{}
	for _, it := range r.Items {
		if it.State == "finished" && !all && it.Unclosed == nil {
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
		fmt.Fprintln(w, "  STATE\tPRIORITY\tTITLE\tAGENT\tWAITING / REASON\tPROCESS\tID")
		for _, it := range groups[key] {
			state := it.State
			if a := deref(it.Activity); a != "" && it.State == "running" {
				state += "/" + a
			}
			if it.NotBegun != nil {
				state = "not begun"
			}
			note := deref(it.WaitingText)
			if note == "" {
				note = deref(it.WaitingFor)
			}
			if it.State == "entered" {
				note = it.Planning.note()
			}
			if it.NotBegun != nil {
				note = it.NotBegun.Text
			} else if it.Slot != nil && it.State == "running" {
				if it.Close != nil {
					it.Slot.Text = &it.Close.Text
				}
				note = it.Slot.note()
			} else if it.Close != nil {
				note = it.Close.Text
				if it.Close.Step == "closed" && it.Close.At != nil {
					note += " (" + clockText(*it.Close.At, time.Now()) + ")"
				}
			}
			if u := deref(it.Unclosed); u != "" {
				note = "bctl backlog done " + it.ID + " [--given-up]: " + u
			}
			if r := deref(it.Reason); r != "" {
				if note != "" {
					note += "; "
				}
				note += r
			}
			if it.Unsolved {
				if note != "" {
					note += "; "
				}
				note += "not solved"
			}
			if it.ExitCode != nil && it.State != "queued" {
				if note != "" {
					note += "; "
				}
				note += fmt.Sprintf("exit %d", *it.ExitCode)
			}
			if from := it.importedFrom(); from != "" {
				if note != "" {
					note += "; "
				}
				note += "from " + from
				if it.Lease != nil {
					note += " (lease " + it.Lease.State + ")"
				}
			}
			width := 60
			if it.Slot != nil || it.Unclosed != nil {
				width = 120 // why an idle agent keeps its slot is what a held-back queue is read for
			}
			proc := deref(it.ProcessID)
			if note == "" {
				note = "-"
			}
			if proc == "" {
				proc = "-"
			}
			fmt.Fprintf(w, "  %s\t%s\t%s\t%s\t%s\t%s\t%s\n", state, it.Priority, backlogShort(it.Title, 60), it.backlogStart, backlogShort(note, width), proc, it.ID)
		}
		_ = w.Flush()
	}
}

// filterFinished drops finished items from a backlog.list reply, but not those that somebody still has to settle, keeping every other field as the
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
			State    string  `json:"state"`
			Unclosed *string `json:"unclosed"`
		}
		if json.Unmarshal(it, &s) == nil && s.State == "finished" && s.Unclosed == nil {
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

func init() {
	// --project left out: pause, resume and clear mean every project.
	declareTargets("backlog", map[string]int{"remove": 1, "rm": 1, "move": 1, "retry": 1, "source": 2,
		"show": 1, "plan_now": 1, "set_plan": 1, "start": 1, "hold": 1, "release": 1, "done": 1, "stay_open": 1, "reopen": 1}, "--project")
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
		host:     host,
		stdin:    func() (string, error) { return readBoundedStdin(backlogMaxPromptBytes) },
		stdinTTY: stdinIsTerminal,
		readFile: os.ReadFile,
		getwd:    os.Getwd,
	}
	os.Exit(runBacklog(c, args[0], rest, env, os.Stdout, os.Stderr))
}

// backlogEnv is what runBacklog reads from outside the connection; the tests replace it.
type backlogEnv struct {
	// host is the --host it was started with, for the commands it prints.
	host     string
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
		return failSaid(errOut, "bctl: ", format, a...)
	}
	flags, words, hasDashes := splitAtDashes(args)
	asJSON := hasFlag(flags, "--json")
	flags = dropFlag(flags, "--json")
	call := func(method string, params map[string]any) (json.RawMessage, int) {
		raw, err := c.Call(method, params)
		if err != nil {
			var rpc *RPCError
			if errors.As(err, &rpc) && rpc.Reason() == "not-found" {
				fmt.Fprintf(errOut, "bctl: %s\n", backlogRefusalText(err))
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
		w := deref(r.Item.WaitingText)
		if r.Item.State == "entered" {
			w = r.Item.Planning.note()
		}
		if w != "" {
			line += " - " + w
		}
		if p := r.Item.ProjectName; p != "" {
			line += " (" + p + ")"
		}
		fmt.Fprintln(errOut, line)
		return 0
	}
	if sub == "source" || sub == "sources" {
		if hasDashes {
			return fail("backlog source takes no -- (bctl backlog --help)")
		}
		return runBacklogSource(flags, asJSON, env, call, out, errOut, fail)
	}
	if hasDashes && sub != "add" {
		return fail("backlog %s takes no -- (bctl backlog --help)", sub)
	}
	oneID := func(usage string) (string, int) {
		if len(flags) != 1 || strings.HasPrefix(flags[0], "--") {
			return "", fail("usage: bctl backlog %s", usage)
		}
		return flags[0], 0
	}

	switch sub {
	case "add":
		var a backlogAdd
		var promptFile, source, url, cores, mem string
		a.Project, flags = takeStringFlag(flags, "--project")
		a.Agent, flags = takeStringFlag(flags, "--agent")
		a.Model, flags = takeStringFlag(flags, "--model")
		a.Effort, flags = takeStringFlag(flags, "--effort")
		a.Title, flags = takeStringFlag(flags, "--title")
		a.Cwd, flags = takeStringFlag(flags, "--cwd")
		a.Branch, flags = takeStringFlag(flags, "--branch")
		a.Proof, flags = takeStringFlag(flags, "--proof")
		a.Priority, flags = takeStringFlag(flags, "--priority")
		a.Desktop, flags = takeStringFlag(flags, "--desktop")
		cores, flags = takeStringFlag(flags, "--cores")
		mem, flags = takeStringFlag(flags, "--mem")
		source, flags = takeStringFlag(flags, "--source")
		url, flags = takeStringFlag(flags, "--url")
		promptFile, flags = takeStringFlag(flags, "--prompt-file")
		a.SettlesBranches, flags = takeFlag(flags, "--settles-branches")
		if len(flags) != 0 {
			return fail("backlog add: unexpected %q (the prompt goes after --; bctl backlog --help)", strings.Join(flags, " "))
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
		a.Source = backlogSource{Kind: cliName}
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
		case a.SettlesBranches && promptFile == "" && env.stdinTTY != nil && env.stdinTTY():
			// Nobody pipes a prompt: the daemon has one for this.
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
		if err := checkAddKept(raw, params, func(id string) error {
			if _, code := call("backlog.remove", map[string]any{"id": id}); code != 0 {
				return errors.New("it could not be removed")
			}
			return nil
		}); err != nil {
			return fail("backlog add: %v", err)
		}
		return item(raw, "queued")

	case "assign":
		a, rest, err := takeAssignment(flags)
		if err != nil {
			return fail("backlog assign: %v", err)
		}
		here, rest := takeFlag(rest, "--here")
		if len(rest) != 1 || strings.HasPrefix(rest[0], "--") || (len(a) == 0 && !here) {
			return fail("usage: bctl backlog assign ID [--agent claude|agy|any] [--model M] [--effort E] [--here]")
		}
		var raw json.RawMessage
		code := 0
		if len(a) > 0 {
			a["id"] = rest[0]
			if raw, code = call("backlog.update", a); code != 0 {
				return code
			}
			if err := checkAssigned(raw, a); err != nil {
				return fail("backlog assign: %v", err)
			}
		}
		if here {
			if raw, code = call("backlog.takeHere", map[string]any{"id": rest[0]}); code != 0 {
				if len(a) > 0 {
					fmt.Fprintln(errOut, "bctl: its agent was changed; it still has no host")
				}
				return code
			}
		}
		return item(raw, "assigned")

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
		order, rest := takeStringFlag(flags, "--order")
		params, rest, err := takeMove(rest)
		if err != nil || params == nil || len(rest) != 1 || strings.HasPrefix(rest[0], "--") {
			return fail("usage: bctl backlog move ID (--before ID | --top | --bottom) [--priority P] [--order T]")
		}
		params["id"] = rest[0]
		if order != "" {
			params["order"] = order
		}
		raw, code := call("backlog.reorder", params)
		if code != 0 {
			return code
		}
		if !asJSON {
			defer func() { fmt.Fprint(errOut, priorityIgnored(raw, params["priority"])+undoLine(raw, env.host)) }()
		}
		return item(raw, "moved")

	case "plan":
		project, rest := takeStringFlag(flags, "--project")
		id, rest := takeStringFlag(rest, "--move")
		move, rest, err := takeMove(rest)
		if err != nil || len(rest) != 0 || (move == nil) != (id == "") {
			return fail("usage: bctl backlog plan [--project P] [--move ID (--before ID | --top | --bottom) [--priority P]]")
		}
		params := map[string]any{}
		if project != "" {
			params["project"] = project
		}
		if move != nil {
			move["id"] = id
			params["move"] = move
		}
		raw, code := call("backlog.plan", params)
		if code != 0 {
			return code
		}
		if asJSON {
			fmt.Fprintln(out, string(raw))
			return 0
		}
		return renderBacklogPlan(raw, time.Now(), out)

	case "pause", "resume":
		project, rest := takeStringFlag(flags, "--project")
		if len(rest) != 0 {
			return fail("usage: bctl backlog %s [--project P]", sub)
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

	case "limit":
		most := 0
		if len(flags) == 1 {
			most, _ = strconv.Atoi(flags[0])
		}
		if most < 1 || most > backlogMostRunning {
			return fail("usage: bctl backlog limit N   (1 to %d agents at once)", backlogMostRunning)
		}
		raw, code := call("backlog.limit", map[string]any{"most": most})
		if code != 0 {
			return code
		}
		if asJSON {
			fmt.Fprintln(out, string(raw))
			return 0
		}
		var r struct {
			MaxRunning int `json:"maxRunning"`
		}
		_ = json.Unmarshal(raw, &r)
		fmt.Fprintf(out, "at most %d at once\n", r.MaxRunning)
		return 0

	case "clear":
		project, rest := takeStringFlag(flags, "--project")
		if len(rest) != 0 {
			return fail("usage: bctl backlog clear [--project P]")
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
	if code, ok := runBacklogReady(sub, flags, backlogReadyCall{call, item, fail, asJSON, env, out}); ok {
		return code
	}
	return fail("unknown backlog command %q (bctl backlog --help)", sub)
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

func (s backlogSourceRow) startsAgy() bool {
	return s.Agent == "agy" || slices.ContainsFunc(s.Rules, func(r backlogTagRule) bool { return r.Agent == "agy" })
}

// backlogSourceSetting is one NAME=VALUE of `source add`.
var backlogSourceSetting = regexp.MustCompile(`^([A-Za-z][A-Za-z0-9_-]{0,31})=(.*)$`)

type backlogSourceRow struct {
	ID          string            `json:"id"`
	Kind        string            `json:"kind"`
	Project     string            `json:"project"`
	ProjectName string            `json:"projectName"`
	Settings    map[string]string `json:"settings"`
	backlogStart
	Rules           []backlogTagRule `json:"rules"`
	SkipPermissions bool             `json:"skipPermissions"`
	Status          struct {
		LastPullAt *string `json:"lastPullAt"`
		LastError  *string `json:"lastError"`
		Ready      int     `json:"ready"`
		Imported   int     `json:"imported"`
		Skipped    int     `json:"skipped"`
		LastSkip   *string `json:"lastSkip"`
		Queued     int     `json:"queued"`
		Running    int     `json:"running"`
	} `json:"status"`
}

type backlogSourcesReply struct {
	Sources []backlogSourceRow `json:"sources"`
	Kinds   []struct {
		Kind     string `json:"kind"`
		Settings []struct {
			Name     string `json:"name"`
			Required bool   `json:"required"`
			Help     string `json:"help"`
		} `json:"settings"`
	} `json:"kinds"`
	Agents []struct {
		Agent   string   `json:"agent"`
		Models  []string `json:"models"`
		Efforts []string `json:"efforts"`
	} `json:"agents"`
}

// settingsText is a source's settings as NAME=VALUE, sorted.
func settingsText(m map[string]string) string {
	var kv []string
	for k, v := range m {
		kv = append(kv, k+"="+v)
	}
	sort.Strings(kv)
	return strings.Join(kv, " ")
}

func printBacklogSources(out io.Writer, r backlogSourcesReply) {
	if len(r.Sources) == 0 {
		fmt.Fprintln(out, "(no sources)")
	} else {
		w := tabwriter.NewWriter(out, 0, 0, 2, ' ', 0)
		fmt.Fprintln(w, "ID\tKIND\tPROJECT\tSETTINGS\tAGENT\tSTATUS")
		for _, s := range r.Sources {
			status := deref(s.Status.LastError)
			if status == "" {
				if s.Status.LastPullAt == nil {
					status = "not pulled yet"
				} else {
					status = fmt.Sprintf("%d ready, %d queued, %d running, %d imported, %d skipped",
						s.Status.Ready, s.Status.Queued, s.Status.Running, s.Status.Imported, s.Status.Skipped)
				}
			}
			name := s.ProjectName
			if name == "" {
				name = s.Project
			}
			fmt.Fprintf(w, "%s\t%s\t%s\t%s\t%s\t%s\n", s.ID, s.Kind, name, backlogShort(settingsText(s.Settings), 50), s.backlogStart, backlogShort(status, 70))
		}
		_ = w.Flush()
		for _, s := range r.Sources {
			for _, rule := range s.Rules {
				fmt.Fprintf(out, "%s  tagged %s: %s\n", s.ID, rule.Tag, rule.backlogStart)
			}
			if s.startsAgy() {
				how := "asks for permission each time"
				if s.SkipPermissions {
					how = "asks only before risky commands, in a worktree of its own"
				}
				fmt.Fprintf(out, "%s  agy %s\n", s.ID, how)
			}
		}
	}
	for _, k := range r.Kinds {
		var names []string
		for _, st := range k.Settings {
			n := st.Name
			if !st.Required {
				n = "[" + n + "]"
			}
			names = append(names, n)
		}
		fmt.Fprintf(out, "\nkind %s: %s\n", k.Kind, strings.Join(names, " "))
		for _, st := range k.Settings {
			fmt.Fprintf(out, "  %s  %s\n", st.Name, st.Help)
		}
	}
	for _, a := range r.Agents {
		fmt.Fprintf(out, "\nagent %s\n  --model   %s\n  --effort  %s\n", a.Agent, strings.Join(a.Models, " "), strings.Join(a.Efforts, " "))
	}
}

func runBacklogSource(args []string, asJSON bool, env backlogEnv, call func(string, map[string]any) (json.RawMessage, int),
	out, errOut io.Writer, fail func(string, ...any) int) int {
	if len(args) == 0 {
		return fail("usage: bctl backlog source add|set|list|remove (bctl backlog --help)")
	}
	verb, flags := args[0], args[1:]
	switch verb {
	case "add":
		project, rest := takeStringFlag(flags, "--project")
		start, rest, err := takeSourceStart(rest)
		if err != nil {
			return fail("%v", err)
		}
		if len(rest) == 0 || strings.HasPrefix(rest[0], "-") || strings.Contains(rest[0], "=") {
			return fail("usage: bctl backlog source add KIND [--project P] [--agent claude|agy] [--model M] [--effort E] [--rule TAG=AGENT[:MODEL[:EFFORT]] …] [NAME=VALUE…]")
		}
		kind := rest[0]
		if !backlogSourceKind.MatchString(kind) {
			return fail("source kind %q: 1-32 of A-Z a-z 0-9 _ . -", kind)
		}
		settings := map[string]string{}
		for _, a := range rest[1:] {
			m := backlogSourceSetting.FindStringSubmatch(a)
			if m == nil {
				return fail("backlog source add: %q is not NAME=VALUE", a)
			}
			if _, dup := settings[m[1]]; dup {
				return fail("backlog source add: %s is given twice", m[1])
			}
			if utf8.RuneCountInString(m[2]) > 512 {
				return fail("backlog source add: %s is longer than 512 characters", m[1])
			}
			settings[m[1]] = m[2]
		}
		if len(settings) > 16 {
			return fail("backlog source add: at most 16 settings")
		}
		if project == "" {
			wd, err := env.getwd()
			if err != nil {
				return fail("backlog source add: no current directory (name a project with --project): %v", err)
			}
			project = wd
		}
		params := map[string]any{"project": project, "kind": kind, "settings": settings}
		for k, v := range start {
			params[k] = v
		}
		raw, code := call("backlog.addSource", params)
		if code != 0 {
			return code
		}
		if asJSON {
			fmt.Fprintln(out, string(raw))
			return 0
		}
		var r struct {
			Source backlogSourceRow `json:"source"`
		}
		_ = json.Unmarshal(raw, &r)
		fmt.Fprintln(out, r.Source.ID)
		fmt.Fprintf(errOut, "importing from %s %s into %s; its ready items are queued at the next pull\n",
			r.Source.Kind, settingsText(r.Source.Settings), r.Source.ProjectName)
		return 0

	case "set":
		params, rest, err := takeSourceStart(flags)
		if err != nil {
			return fail("%v", err)
		}
		noRules, ask := hasFlag(rest, "--no-rules"), hasFlag(rest, "--ask-permissions")
		rest = dropFlag(dropFlag(rest, "--no-rules"), "--ask-permissions")
		if noRules && params["rules"] != nil {
			return fail("backlog source set: --rule or --no-rules, not both")
		}
		if noRules {
			params["rules"] = []any{}
		}
		if ask {
			params["skipPermissions"] = false
		}
		if len(rest) != 1 || strings.HasPrefix(rest[0], "-") || len(params) == 0 {
			return fail("usage: bctl backlog source set ID [--agent claude|agy] [--model M] [--effort E] [--rule TAG=AGENT[:MODEL[:EFFORT]] … | --no-rules] [--ask-permissions]")
		}
		params["id"] = rest[0]
		raw, code := call("backlog.updateSource", params)
		if code != 0 {
			return code
		}
		if asJSON {
			fmt.Fprintln(out, string(raw))
			return 0
		}
		var r struct {
			Source backlogSourceRow `json:"source"`
		}
		_ = json.Unmarshal(raw, &r)
		printBacklogSources(out, backlogSourcesReply{Sources: []backlogSourceRow{r.Source}})
		return 0

	case "list", "ls":
		if len(flags) != 0 {
			return fail("backlog source list: unexpected %q", strings.Join(flags, " "))
		}
		raw, code := call("backlog.sources", map[string]any{})
		if code != 0 {
			return code
		}
		if asJSON {
			fmt.Fprintln(out, string(raw))
			return 0
		}
		var r backlogSourcesReply
		if err := json.Unmarshal(raw, &r); err != nil {
			return fail("backlog source list: unreadable reply: %v", err)
		}
		printBacklogSources(out, r)
		return 0

	case "remove", "rm":
		if len(flags) != 1 || strings.HasPrefix(flags[0], "-") {
			return fail("usage: bctl backlog source remove ID")
		}
		raw, code := call("backlog.removeSource", map[string]any{"id": flags[0]})
		if code != 0 {
			return code
		}
		if asJSON {
			fmt.Fprintln(out, string(raw))
			return 0
		}
		var r struct {
			Dropped int `json:"dropped"`
		}
		_ = json.Unmarshal(raw, &r)
		fmt.Fprintf(out, "removed %s (%d queued item(s) dropped)\n", flags[0], r.Dropped)
		return 0
	}
	return fail("unknown backlog source command %q (add, set, list, remove)", verb)
}
