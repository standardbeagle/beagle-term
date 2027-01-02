package main

import (
	"encoding/json"
	"errors"
	"fmt"
	"io"
	"slices"
	"strconv"
	"strings"
	"time"
)

// Entered and Ready to run (docs/design/backlog/READY.md): an item starts only with a plan that fits the code as it is
// and every other item that is ready or running. The daemon decides; this prints the plan, sends one, and asks for a start.

const backlogReadyUsage = `
  bctl backlog show ID         One item with its plan: what it changes, why it is not ready, what the
                                    plan used
  bctl backlog plan-now ID     Have its plan written next, whatever limits there are; a ready item
                                    is entered again until that is done
  bctl backlog set-plan ID [--revision N] (--file F | stdin)
                                    Give it a plan of your own, as JSON: {commit, summary, touches: [],
                                    reliesOn: [], testedBy, needs: {cores, memMb, kind}, dependsOn: [],
                                    questions: []}. A question is a text, or {question, options: [{label,
                                    detail}], recommended: "a label", why}: the user answers in words or with
                                    an option. Work that changes nothing in the repository
                                    says changesNothing: true in place of touches. commit is the full id of the commit you read;
                                    paths are relative to the repository. --revision: the one that
                                    show printed (0, the default, is an item without a plan)
  bctl backlog release-files ID PATH…
                                    A started item will not change these files of its plan (any more):
                                    items that wait for them are judged again at once. Its own agent says
                                    so, or the user in the window. Refused, with nothing released, while
                                    one has changes that are not on main. Changed again later, a file is
                                    held again. Paths are relative to the repository
  bctl backlog start ID        Start a ready item before the others, as soon as there is room.
                                    "Start now" in the window starts it over the limit of agents too
  bctl backlog hold ID         Put a ready item back to entered; release ID lets it go on
  bctl backlog done ID [--given-up]
                                    The work of an item is on main: other items may change its files
                                    again. Its agent has ended or has stopped working; if it goes on, it
                                    needs its files again. --given-up: it ends without solving its task.
                                    Say that at any time, also while it runs: its terminal goes on, its
                                    files are free once its turn is over, and its task is not marked done
  bctl backlog stay-open ID MINUTES
                                    A finished item's terminal closes by itself once its work is on
                                    main and nothing is open. Keep it open for so long (at most 1440
                                    minutes) or until its next turn; 0 takes that back
  bctl backlog reopen ID       A finished item goes on in the conversation it had, in the same
                                    folder; a worktree that was removed is made again from main.
                                    Refused while the backlog is paused or full, but for a window
  bctl backlog plans [--project P] [--on | --off] [--shared PATH=HOW-TO-MERGE …] [--branch B]
                                    Whether plans are written without being asked, what they used, and
                                    the files that nearly every change touches. With --project also the
                                    documents that change so often on main that they could be shared.
                                    --shared replaces the project's own list. --branch: the project's
                                    work starts from that branch and is merged there, for items that name
                                    none; --branch "" is the repository's default again`

const backlogMaxPlanBytes = 256 * 1024

// backlogPlanning is an item's plan and why it is not ready.
type backlogPlanning struct {
	Revision int     `json:"revision"`
	Now      bool    `json:"now"`
	Asked    bool    `json:"asked"`
	Problem  *string `json:"problem"`
	// WaitsBehind says which put-back item this one waits behind, and how many wait behind it when it is one; Why says it too.
	WaitsBehind *string `json:"waitsBehind"`
	StartAsked  bool    `json:"startAsked"`
	Why         *struct {
		Code   string  `json:"code"`
		ItemID *string `json:"itemId"`
		Text   string  `json:"text"`
		// The files both items change, for one that waits for another's.
		Files      []backlogCommonFile `json:"files"`
		FilesTotal int                 `json:"filesTotal"`
	} `json:"why"`
	Plan *struct {
		Summary  string   `json:"summary"`
		Touches  []string `json:"touches"`
		Nothing  bool     `json:"changesNothing"`
		ReliesOn []string `json:"reliesOn"`
		Commit   *string  `json:"commit"`
		TestedBy *string  `json:"testedBy"`
		First    *struct {
			What   string   `json:"what"`
			Serves []string `json:"serves"`
		} `json:"refactorFirst"`
		DependsOn []string `json:"dependsOn"`
		Questions []string `json:"questions"`
		Choices   []struct {
			Question string `json:"question"`
			Options  []struct {
				Label  string  `json:"label"`
				Detail *string `json:"detail"`
			} `json:"options"`
			Recommended *string `json:"recommended"`
			Why         *string `json:"why"`
		} `json:"choices"`
		WrittenBy  string  `json:"writtenBy"`
		BaseBranch *string `json:"baseBranch"`
	} `json:"plan"`
	// Released are the files of the plan that the item let go of after its start; At is in milliseconds.
	Released []struct {
		Path string `json:"path"`
		At   int64  `json:"at"`
	} `json:"released"`
	ReleasedTotal int             `json:"releasedTotal"`
	Used          *backlogPlanUse `json:"used"`
}

// backlogCommonFile is a file two items change, and what says so of each: "plan", "branch" or "both".
type backlogCommonFile struct {
	Path    string `json:"path"`
	By      string `json:"by"`
	OtherBy string `json:"otherBy"`
}

func (f backlogCommonFile) String() string {
	path := f.Path
	source := func(by string) string {
		if by == "both" {
			return "plan and branch"
		}
		return by
	}
	if path == "" {
		path = "any file"
	}
	return fmt.Sprintf("%s (here: %s; there: %s)", path, source(f.By), source(f.OtherBy))
}

type backlogPlanUse struct {
	Tries        int      `json:"tries"`
	Seconds      float64  `json:"seconds"`
	InputTokens  int64    `json:"inputTokens"`
	CachedTokens int64    `json:"cachedTokens"`
	OutputTokens int64    `json:"outputTokens"`
	ListCostUsd  *float64 `json:"listCostUsd"`
}

func (u backlogPlanUse) String() string {
	s := fmt.Sprintf("%d tries, %.0f s, %d tokens in, %d from the cache, %d out", u.Tries, u.Seconds, u.InputTokens, u.CachedTokens, u.OutputTokens)
	if u.Tries == 1 {
		s = strings.Replace(s, "tries", "try", 1)
	}
	if u.ListCostUsd != nil {
		s += fmt.Sprintf(" ($%.2f at list prices)", *u.ListCostUsd)
	}
	return s
}

// note is what a list says about an item that is being planned or is not ready.
func (p *backlogPlanning) note() string {
	switch {
	case p == nil:
		return ""
	case p.Now && deref(p.WaitsBehind) != "":
		return "being planned. " + *p.WaitsBehind
	case p.Now:
		return "being planned"
	case p.Problem != nil && p.Why != nil && p.Why.Code != "no-plan":
		// A try that failed says nothing of what the item waits for.
		return strings.TrimSuffix(*p.Problem, ".") + ". " + p.Why.Text
	case p.Problem != nil:
		return *p.Problem
	case p.Why != nil:
		return p.Why.Text
	case p.StartAsked:
		return "starts next"
	}
	return ""
}

func printBacklogItem(out io.Writer, it backlogItem) {
	fmt.Fprintf(out, "%s  %s\n%s, %s priority, %s\n", it.ID, it.Title, it.State, it.Priority, it.ProjectName)
	fmt.Fprintln(out, "Runs with:", it.backlogStart)
	if b := deref(it.BaseBranch); b != "" {
		fmt.Fprintln(out, "Starts from and ends on:", b)
	}
	if it.Permissions != nil {
		fmt.Fprintln(out, "Permissions:", it.Permissions.Text)
	}
	p := it.Planning
	if p == nil {
		return
	}
	if n := p.note(); n != "" {
		fmt.Fprintln(out, n)
	}
	fmt.Fprintf(out, "revision %d\n", p.Revision)
	list := func(name string, items []string) {
		if len(items) > 0 {
			fmt.Fprintf(out, "%s:\n  %s\n", name, strings.Join(items, "\n  "))
		}
	}
	if w := p.Why; w != nil && len(w.Files) > 0 {
		files := make([]string, 0, len(w.Files)+1)
		for _, f := range w.Files {
			files = append(files, f.String())
		}
		if more := w.FilesTotal - len(w.Files); more > 0 {
			files = append(files, fmt.Sprintf("and %d more", more))
		}
		list("In common with "+deref(w.ItemID), files)
	}
	if pl := p.Plan; pl != nil {
		fmt.Fprintf(out, "\n%s\n\n", pl.Summary)
		if f := pl.First; f != nil && len(f.Serves) > 0 {
			fmt.Fprintf(out, "Refactored first: %s\nIt serves: %s\n", f.What, strings.Join(f.Serves, ", "))
		} else if f != nil {
			fmt.Fprintln(out, "Nothing is refactored first:", f.What)
		}
		questions := slices.Clone(pl.Questions)
		for _, c := range pl.Choices {
			at := slices.Index(pl.Questions, c.Question)
			if at < 0 {
				continue
			}
			for _, o := range c.Options {
				line := "\n    - " + o.Label
				if d := deref(o.Detail); d != "" {
					line += ": " + d
				}
				if o.Label == deref(c.Recommended) {
					line += " (recommended)"
				}
				questions[at] += line
			}
			if w := deref(c.Why); w != "" {
				questions[at] += "\n    Why: " + w
			}
		}
		list("Questions for the user", questions)
		if pl.Nothing {
			fmt.Fprintln(out, "Changes: nothing in the repository")
		}
		list("Changes", pl.Touches)
		released := make([]string, 0, len(p.Released)+1)
		for _, f := range p.Released {
			path := f.Path
			if path == "" {
				path = "the whole repository"
			}
			released = append(released, fmt.Sprintf("%s (%s)", path, clockText(time.UnixMilli(f.At), time.Now())))
		}
		if more := p.ReleasedTotal - len(p.Released); more > 0 {
			released = append(released, fmt.Sprintf("and %d more", more))
		}
		list("Released, and held only while it changes them", released)
		list("Relies on", pl.ReliesOn)
		list("After", pl.DependsOn)
		if t := deref(pl.TestedBy); t != "" {
			fmt.Fprintln(out, "Tested by:", t)
		}
		if c := deref(pl.Commit); c != "" {
			if b := deref(pl.BaseBranch); b != "" {
				c += " on " + b
			}
			fmt.Fprintln(out, "Checked against:", c)
		}
		fmt.Fprintln(out, "Written by:", pl.WrittenBy)
	}
	if p.Used != nil {
		fmt.Fprintln(out, "Used:", *p.Used)
	}
}

// backlogFind reads one item from the list, which holds every item with its plan.
func backlogFind(raw json.RawMessage, id string) (json.RawMessage, error) {
	var r struct {
		Items []json.RawMessage `json:"items"`
	}
	if err := json.Unmarshal(raw, &r); err != nil {
		return nil, fmt.Errorf("unreadable reply: %v", err)
	}
	for _, it := range r.Items {
		var one struct {
			ID string `json:"id"`
		}
		if json.Unmarshal(it, &one) == nil && one.ID == id {
			return it, nil
		}
	}
	return nil, fmt.Errorf("no item %s (bctl backlog list --all shows the ids)", id)
}

// planOf reads a plan's JSON object; the daemon judges what it says.
func planOf(text string) (map[string]any, error) {
	var plan map[string]any
	if err := json.Unmarshal([]byte(text), &plan); err != nil || plan == nil {
		return nil, errors.New("the plan is not a JSON object")
	}
	return plan, nil
}

// revisionOf is the revision a start names: that of the plan as it is now, which the caller has just read.
func revisionOf(raw json.RawMessage, id string) (int, error) {
	found, err := backlogFind(raw, id)
	if err != nil {
		return 0, err
	}
	var it backlogItem
	if err := json.Unmarshal(found, &it); err != nil {
		return 0, fmt.Errorf("unreadable reply: %v", err)
	}
	if it.Planning == nil {
		return 0, errors.New("this host starts its backlog without plans")
	}
	return it.Planning.Revision, nil
}

type backlogReadyCall struct {
	call   func(string, map[string]any) (json.RawMessage, int)
	item   func(json.RawMessage, string) int
	fail   func(string, ...any) int
	asJSON bool
	env    backlogEnv
	out    io.Writer
}

// runBacklogReady runs the commands of this file; false: sub is none of them.
func runBacklogReady(sub string, flags []string, r backlogReadyCall) (int, bool) {
	id := func(rest []string) (string, bool) {
		return strings.Join(rest, " "), len(rest) == 1 && !strings.HasPrefix(rest[0], "-")
	}
	switch sub {
	case "show":
		one, ok := id(flags)
		if !ok {
			return r.fail("usage: bctl backlog show ID"), true
		}
		raw, code := r.call("backlog.list", map[string]any{})
		if code != 0 {
			return code, true
		}
		found, err := backlogFind(raw, one)
		if err != nil {
			_ = r.fail("%v", err)
			return exitNotFound, true
		}
		if r.asJSON {
			fmt.Fprintln(r.out, string(found))
			return 0, true
		}
		var it backlogItem
		if err := json.Unmarshal(found, &it); err != nil {
			return r.fail("unreadable reply: %v", err), true
		}
		printBacklogItem(r.out, it)
		return 0, true

	case "plan-now":
		one, ok := id(flags)
		if !ok {
			return r.fail("usage: bctl backlog plan-now ID"), true
		}
		raw, code := r.call("backlog.planNow", map[string]any{"id": one})
		if code != 0 {
			return code, true
		}
		return r.item(raw, "planned next"), true

	case "set-plan":
		revision, rest := takeStringFlag(flags, "--revision")
		file, rest := takeStringFlag(rest, "--file")
		one, ok := id(rest)
		n := 0
		if revision != "" {
			v, err := strconv.Atoi(revision)
			ok = ok && err == nil && v >= 0
			n = v
		}
		if !ok {
			return r.fail("usage: bctl backlog set-plan ID [--revision N] (--file F | stdin)"), true
		}
		var text string
		if file != "" && file != "-" {
			b, err := readBounded(r.env.readFile, file, backlogMaxPlanBytes)
			if err != nil {
				return r.fail("%v", err), true
			}
			text = string(b)
		} else {
			if file == "" && r.env.stdinTTY != nil && r.env.stdinTTY() {
				return r.fail("backlog set-plan: no plan (give it with --file, or pipe it on stdin)"), true
			}
			s, err := r.env.stdin()
			if err != nil {
				return r.fail("reading stdin: %v", err), true
			}
			text = s
		}
		plan, err := planOf(text)
		if err != nil {
			return r.fail("%v", err), true
		}
		raw, code := r.call("backlog.setPlan", map[string]any{"id": one, "revision": n, "plan": plan})
		if code != 0 {
			return code, true
		}
		return r.item(raw, "plan stored"), true

	case "release-files":
		if len(flags) < 2 || slices.ContainsFunc(flags, func(f string) bool { return strings.HasPrefix(f, "-") }) {
			return r.fail("usage: bctl backlog release-files ID PATH…"), true
		}
		raw, code := r.call("backlog.releaseFiles", map[string]any{"id": flags[0], "paths": flags[1:]})
		if code != 0 {
			return code, true
		}
		return r.item(raw, "files released"), true

	case "start":
		one, ok := id(flags)
		if !ok {
			return r.fail("usage: bctl backlog start ID"), true
		}
		raw, code := r.call("backlog.list", map[string]any{})
		if code != 0 {
			return code, true
		}
		n, err := revisionOf(raw, one)
		if err != nil {
			return r.fail("%v", err), true
		}
		raw, code = r.call("backlog.start", map[string]any{"id": one, "revision": n})
		if code != 0 {
			return code, true
		}
		return r.item(raw, "starts next"), true

	case "hold", "release":
		one, ok := id(flags)
		if !ok {
			return r.fail("usage: bctl backlog %s ID", sub), true
		}
		raw, code := r.call("backlog.hold", map[string]any{"id": one, "held": sub == "hold"})
		if code != 0 {
			return code, true
		}
		if sub == "hold" {
			return r.item(raw, "held back"), true
		}
		return r.item(raw, "may go on"), true

	case "done":
		givenUp := hasFlag(flags, "--given-up")
		one, ok := id(dropFlag(flags, "--given-up"))
		if !ok {
			return r.fail("usage: bctl backlog done ID [--given-up]"), true
		}
		raw, code := r.call("backlog.finish", map[string]any{"id": one, "landed": !givenUp})
		if code != 0 {
			return code, true
		}
		var said struct {
			Item struct {
				Unsolved bool   `json:"unsolved"`
				State    string `json:"state"`
				Planning struct {
					SaidDone bool   `json:"saidDone"`
					Landing  string `json:"landing"`
				} `json:"planning"`
			} `json:"item"`
		}
		if json.Unmarshal(raw, &said) == nil && givenUp && said.Item.Unsolved {
			if said.Item.State == "running" && said.Item.Planning.Landing == "" {
				return r.item(raw, "noted as not solved; its task will not be marked done, and its files are free once its turn is over"), true
			}
			return r.item(raw, "noted as not solved; its task will not be marked done"), true
		}
		if json.Unmarshal(raw, &said) == nil && said.Item.Planning.SaidDone {
			return r.item(raw, "noted; its files are free once your turn is over"), true
		}
		if json.Unmarshal(raw, &said) == nil && said.Item.State == "running" && said.Item.Planning.Landing == "" {
			return r.item(raw, "noted as solved"), true
		}
		return r.item(raw, "its files are free"), true

	case "reopen":
		if len(flags) != 1 || strings.HasPrefix(flags[0], "-") {
			return r.fail("usage: bctl backlog reopen ID"), true
		}
		raw, code := r.call("backlog.reopen", map[string]any{"id": flags[0]})
		if code != 0 {
			return code, true
		}
		return r.item(raw, "open again; its terminal stays open until its next turn"), true

	case "stay-open":
		var minutes int
		var err error
		if len(flags) == 2 {
			minutes, err = strconv.Atoi(flags[1])
		}
		if len(flags) != 2 || strings.HasPrefix(flags[0], "-") || err != nil || minutes < 0 {
			return r.fail("usage: bctl backlog stay-open ID MINUTES"), true
		}
		raw, code := r.call("backlog.stayOpen", map[string]any{"id": flags[0], "minutes": minutes})
		if code != 0 {
			return code, true
		}
		if minutes == 0 {
			return r.item(raw, "closes by itself again once nothing needs it"), true
		}
		return r.item(raw, fmt.Sprintf("its terminal stays open for %d minutes, or until its next turn", minutes)), true

	case "plans":
		project, rest := takeStringFlag(flags, "--project")
		on, off := hasFlag(rest, "--on"), hasFlag(rest, "--off")
		rest = dropFlag(dropFlag(rest, "--on"), "--off")
		var shared []map[string]any
		var values []string
		values, rest = takeStringFlags(rest, "--shared")
		for _, s := range values {
			path, merge, ok := strings.Cut(s, "=")
			if !ok || path == "" || merge == "" {
				return r.fail("--shared %q: want PATH=HOW-TO-MERGE", s), true
			}
			shared = append(shared, map[string]any{"path": path, "merge": merge})
		}
		branches, rest := takeStringFlags(rest, "--branch")
		if len(rest) != 0 || (on && off) || len(branches) > 1 || ((shared != nil || branches != nil) && project == "") {
			return r.fail("usage: bctl backlog plans [--project P] [--on | --off] [--shared PATH=HOW-TO-MERGE …] [--branch B] (--shared and --branch need --project)"), true
		}
		params := map[string]any{}
		if project != "" {
			params["project"] = project
		}
		if on || off {
			params["onItsOwn"] = on
		}
		if shared != nil {
			params["shared"] = shared
		}
		if branches != nil {
			params["baseBranch"] = branches[0]
		}
		raw, code := r.call("backlog.planSettings", params)
		if code != 0 {
			return code, true
		}
		var reply struct {
			// BaseBranch is absent for the repository's default, and on a session server from before it.
			BaseBranch *string `json:"baseBranch"`
			Plans      *struct {
				OnItsOwn     bool            `json:"onItsOwn"`
				Writer       bool            `json:"writer"`
				AccountShort bool            `json:"accountShort"`
				Used         *backlogPlanUse `json:"used"`
				UsedItems    int             `json:"usedItems"`
				Shared       []struct {
					Path  string `json:"path"`
					Merge string `json:"merge"`
				} `json:"shared"`
				ProposedShared []struct {
					Path    string `json:"path"`
					Merge   string `json:"merge"`
					Changes int    `json:"changes"`
					Days    int    `json:"days"`
				} `json:"proposedShared"`
			} `json:"plans"`
		}
		if err := json.Unmarshal(raw, &reply); err != nil {
			return r.fail("unreadable reply: %v", err), true
		}
		if branches != nil && deref(reply.BaseBranch) != branches[0] {
			return r.fail("backlog plans: the branch was not kept: this host's session server is too old for that"), true
		}
		if r.asJSON {
			fmt.Fprintln(r.out, string(raw))
			return 0, true
		}
		if b := deref(reply.BaseBranch); b != "" {
			fmt.Fprintln(r.out, "work starts from and ends on the branch", b)
		} else if branches != nil {
			fmt.Fprintln(r.out, "work starts from and ends on the repository's default branch")
		}
		p := reply.Plans
		switch {
		case p == nil:
			fmt.Fprintln(r.out, "this host starts its backlog without plans")
			return 0, true
		case !p.Writer:
			fmt.Fprintln(r.out, "this host has no agent that can write plans")
		case !p.OnItsOwn:
			fmt.Fprintln(r.out, "plans are written only when asked for (bctl backlog plan-now ID)")
		case p.AccountShort:
			fmt.Fprintln(r.out, "no plans for now: the AI account would run out before it refills")
		default:
			fmt.Fprintln(r.out, "plans are written while there is room")
		}
		if p.Used != nil {
			fmt.Fprintf(r.out, "used for the %d items listed: %s\n", p.UsedItems, *p.Used)
		}
		for _, s := range p.Shared {
			fmt.Fprintf(r.out, "shared  %s: %s\n", s.Path, s.Merge)
		}
		for _, s := range p.ProposedShared {
			path := oneLine(stripControl(s.Path), 300)
			fmt.Fprintf(r.out, "could be shared  %s: changed %d times on main in %d days  (--shared %s)\n", path, s.Changes, s.Days, shellQuote(path+"="+s.Merge))
		}
		if len(p.ProposedShared) > 0 {
			fmt.Fprintln(r.out, "A change of a shared file makes no plan wrong. --shared replaces the project's list: name those it should keep as well.")
		}
		return 0, true
	}
	return 0, false
}

func backlogReadyMCPTools() []mcpTool {
	id := str("The item id (bl_…) backlog_add or backlog_list returned.")
	list := func(what string) map[string]any {
		return map[string]any{"type": "array", "items": map[string]any{"type": "string"}, "description": what}
	}
	return []mcpTool{
		{
			Name: "backlog_set_plan",
			Description: "Give an entered backlog item its plan. An item is ready to run only with a plan that fits the current main and " +
				"changes at most three files that another ready or running item changes too; the reply's planning.why says what is still in the way. Without one, " +
				"an agent on the host writes it when there is room.",
			InputSchema: schema(map[string]map[string]any{
				"id":       id,
				"revision": {"type": "integer", "description": "planning.revision of the item you read. Default 0: it has no plan yet."},
				"plan": map[string]any{"type": "object", "required": []string{"commit", "summary"}, "properties": map[string]any{
					"commit":  str("Full id of the commit you read."),
					"summary": str("What changes, in a few sentences."),
					"touches": list("Files and folders it changes, relative to the repository. Needed unless changesNothing is true."),
					"changesNothing": map[string]any{"type": "boolean", "description": "The work leaves every file of the repository as it is, such as a report kept elsewhere. " +
						"It then runs beside any other item."},
					"reliesOn": list("Files it assumes but does not change."),
					"testedBy": str("How it is tested."),
					"needs":    map[string]any{"type": "object", "description": "{cores, memMb, kind: linux | windows}"},
					"size":     str("s, m, l or xl. A plan of size l or xl needs refactorFirst."),
					"refactorFirst": map[string]any{"type": "object", "description": "{what, serves: [ids]}: the refactoring that comes first, as a pull request of its own without a change of behaviour, " +
						"and the items it serves. When none is worth it, what says why and serves is empty."},
					"dependsOn": list("Items whose work must be on main first."),
					"questions": map[string]any{"type": "array", "description": "What only the user can answer, asked as one card per question in the panel, the Inbox and on the phone. The item waits for the answer. " +
						"Each is a text, or an object with options where the likely answers are known; the user can always write their own.",
						"items": map[string]any{"anyOf": []any{
							map[string]any{"type": "string"},
							map[string]any{"type": "object", "required": []string{"question"}, "properties": map[string]any{
								"question": str("The question itself, short."),
								"options": map[string]any{"type": "array", "items": map[string]any{"type": "object", "required": []string{"label"},
									"properties": map[string]any{"label": str("The answer."), "detail": str("What it means, in a line.")}}},
								"recommended": str("The label of the option you would take."),
								"why":         str("One line: why it asks, or why you recommend that."),
							}},
						}}},
				}},
			}, "id", "plan"),
			handler: func(s *mcpServer, a map[string]any) (string, error) {
				one, err := requireStr(a, "id")
				if err != nil {
					return "", err
				}
				plan, ok, err := objArg(a, "plan")
				if err != nil || !ok {
					return "", errors.New("plan must be an object")
				}
				return backlogCall(s, a, "backlog.setPlan", map[string]any{"id": one, "revision": int(numArg(a, "revision", 0)), "plan": plan})
			},
		},
		{
			Name: "backlog_release_files",
			Description: "Say that your own started item will not change these files of its plan (any more), so that items waiting for them can start. " +
				"Refused, with nothing released, while one has changes that are not on main. A file it changes later after all is held again.",
			InputSchema: schema(map[string]map[string]any{
				"id":    id,
				"paths": list("Files the plan names, or files in a folder it names, relative to the repository. At most 100."),
			}, "id", "paths"),
			handler: func(s *mcpServer, a map[string]any) (string, error) {
				one, err := requireStr(a, "id")
				if err != nil {
					return "", err
				}
				paths := strListArg(a, "paths")
				if len(paths) == 0 {
					return "", errors.New("paths must name at least one file")
				}
				return backlogCall(s, a, "backlog.releaseFiles", map[string]any{"id": one, "paths": paths})
			},
		},
		{
			Name:        "backlog_plan_now",
			Description: "Have an entered item's plan written next, before the others and whatever limits there are. The user's call: don't use it to jump the line for your own item.",
			InputSchema: schema(map[string]map[string]any{"id": id}, "id"),
			handler:     backlogByID("backlog.planNow"),
		},
		{
			Name:        "backlog_start",
			Description: "Start a ready item before the others, as soon as there is room. Refused while it is not ready. The user's call, like backlog_plan_now.",
			InputSchema: schema(map[string]map[string]any{
				"id":       id,
				"revision": {"type": "integer", "description": "planning.revision of the plan you read."},
			}, "id", "revision"),
			handler: func(s *mcpServer, a map[string]any) (string, error) {
				one, err := requireStr(a, "id")
				if err != nil {
					return "", err
				}
				return backlogCall(s, a, "backlog.start", map[string]any{"id": one, "revision": int(numArg(a, "revision", 0))})
			},
		},
		{
			Name:        "backlog_hold",
			Description: "Put a ready item back to entered so that it doesn't start (held, the default), or let it go on (held: false). The user's call, like backlog_plan_now.",
			InputSchema: schema(map[string]map[string]any{"id": id, "held": flag("Default true.")}, "id"),
			handler: func(s *mcpServer, a map[string]any) (string, error) {
				one, err := requireStr(a, "id")
				if err != nil {
					return "", err
				}
				held := true
				if v, ok := a["held"].(bool); ok {
					held = v
				}
				return backlogCall(s, a, "backlog.hold", map[string]any{"id": one, "held": held})
			},
		},
		{
			Name:        "backlog_done",
			Description: "Say that the work of an item whose agent has ended or stopped is on main (landed, the default), when the host can't see it; of your own item you may say it before your turn ends, and it counts from then. Other items may then change its files. Or say that an item ends without solving its task (landed: false): at any time, also while it runs, by you or for another item. Its task is then not marked done, also when the agent exits with 0. Say one of the two of your own item as the last thing you do: an agent that ends without either is reminded, and its task does not count as done.",
			InputSchema: schema(map[string]map[string]any{"id": id, "landed": flag("Default true.")}, "id"),
			handler: func(s *mcpServer, a map[string]any) (string, error) {
				one, err := requireStr(a, "id")
				if err != nil {
					return "", err
				}
				landed := true
				if v, ok := a["landed"].(bool); ok {
					landed = v
				}
				return backlogCall(s, a, "backlog.finish", map[string]any{"id": one, "landed": landed})
			},
		},
		{
			Name:        "backlog_reopen",
			Description: "Have a finished item go on in the conversation it had, in a terminal of its own and the same folder; a worktree that was removed is made again from main. For an item whose session closed while something was still to be said to it. Refused while the backlog is paused or full. backlog_retry starts the task anew instead.",
			InputSchema: schema(map[string]map[string]any{"id": id}, "id"),
			handler:     backlogByID("backlog.reopen"),
		},
		{
			Name:        "backlog_stay_open",
			Description: "Keep an item's terminal open when its agent is finished. Without it the terminal closes by itself once the work is on main and nothing is open. For your own item say it before your turn ends, when something is still to come that the host can't see. It ends with the time or the next turn.",
			InputSchema: schema(map[string]map[string]any{"id": id, "minutes": {"type": "integer", "minimum": 0, "maximum": 1440, "description": "For how long; 0 takes it back."}}, "id", "minutes"),
			handler: func(s *mcpServer, a map[string]any) (string, error) {
				one, err := requireStr(a, "id")
				if err != nil {
					return "", err
				}
				minutes := int(numArg(a, "minutes", -1))
				if minutes < 0 {
					return "", errors.New("minutes is required: 1 to 1440, or 0 to take it back")
				}
				return backlogCall(s, a, "backlog.stayOpen", map[string]any{"id": one, "minutes": minutes})
			},
		},
	}
}
