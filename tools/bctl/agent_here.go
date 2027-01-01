package main

import (
	"bytes"
	"context"
	"encoding/json"
	"errors"
	"fmt"
	"io"
	"os"
	"os/exec"
	"path/filepath"
	"regexp"
	"strconv"
	"strings"
	"time"
	"unicode"
)

// `bctl agent-here start|new|remove`: the commands behind BeagleTerm's bundled UI actions Start an agent (agent_start.go),
// New agent here and Remove this worktree (docs/features/ui-actions.md, "Bundled actions"). They are built only on the public API: the action's
// context from BEAGLE_ACTION_*, a question (notice.post) or a form (surface.post) the user answers, git on this
// host, and action.result to open the agent beside the user. Nothing here is the daemon's: it runs the command and
// carries out the result.

const agentHereUsage = `Usage:
  bctl agent-here start [--path DIR]
        Start an agent that is installed on this computer, in a folder you choose: lists the installed agents, what
        BeagleTerm sees of each, and asks for the agent, the folder (DIR at first), where to open it and a first prompt.
  bctl agent-here new [--path DIR] [--root DIR]
        Start an agent in a fresh worktree of the repository DIR is in: asks for the branch, the base, the agent,
        where to open it and a first prompt, makes <repo-parent>/<repo>-wt/<folder> (or under --root /
        BEAGLE_WORKTREE_ROOT), and opens the agent there. Outside a repository it offers the folder itself.
  bctl agent-here remove [--path DIR]
        Remove the linked worktree DIR and its branch. Work that would be lost (uncommitted, untracked or unpushed)
        is named in one question first; nothing is removed without the answer.
  DIR defaults to BEAGLE_ACTION_PATH (set when a UI action runs this), else the current directory.`

const (
	agentHereFormID     = "new-agent-here"
	agentHereTileLabel  = "A tile beside me"
	agentHereDeskLabel  = "A new desktop"
	agentHereMaxRounds  = 20
	agentHereGitTimeout = 60 * time.Second
)

// agentHereAgents are the agents a first prompt can be handed to (agentArgv), in the order the forms offer them.
var agentHereAgents = []string{"claude", "codex", "agy", "opencode"}

func cmdAgentHere(args []string) {
	if len(args) == 0 || args[0] == "help" || args[0] == "--help" || args[0] == "-h" {
		fmt.Println(agentHereUsage)
		if len(args) == 0 {
			os.Exit(1)
		}
		return
	}
	sub := args[0]
	path, rest := takeStringFlag(args[1:], "--path")
	root, rest := takeStringFlag(rest, "--root")
	if len(rest) != 0 || !contains([]string{"start", "new", "remove"}, sub) || (sub != "new" && root != "") {
		fatal("unexpected arguments\n" + agentHereUsage)
	}
	// An action's command talks to the session server that started it, on this host.
	client, err := connectForOp("")
	if err != nil {
		fatal(err.Error())
	}
	defer client.Close()
	home, goos := thisComputer()
	h := &agentHere{c: client, getenv: os.Getenv, getwd: os.Getwd, now: time.Now, out: os.Stdout, errOut: os.Stderr,
		fetchTimeout: 20 * time.Second, waitSeconds: 600, home: home, goos: goos}
	switch sub {
	case "start":
		os.Exit(h.startAgent(path))
	case "new":
		os.Exit(h.newAgent(path, root))
	}
	os.Exit(h.removeWorktree(path))
}

// agentHere is one run of either command; the tests replace the daemon and the clock.
type agentHere struct {
	c            caller
	getenv       func(string) string
	getwd        func() (string, error)
	now          func() time.Time
	out, errOut  io.Writer
	fetchTimeout time.Duration
	waitSeconds  float64 // how long a question or the form waits for the user
	home, goos   string  // the user's home and this computer's system
}

// folder is the directory the action was chosen on: --path, else BEAGLE_ACTION_PATH, else here.
func (h *agentHere) folder(pathArg string) string {
	p := pathArg
	if p == "" {
		p = h.getenv("BEAGLE_ACTION_PATH")
	}
	if p == "" {
		p, _ = h.getwd()
	}
	if abs, err := filepath.Abs(p); err == nil {
		p = abs
	}
	if real, err := filepath.EvalSymlinks(p); err == nil {
		p = real
	}
	return p
}

// runGit runs git in dir, bounded by timeout; the error is git's own first line, never more.
func runGit(dir string, timeout time.Duration, args ...string) (string, error) {
	ctx, cancel := context.WithTimeout(context.Background(), timeout)
	defer cancel()
	cmd := exec.CommandContext(ctx, "git", append([]string{"-C", dir}, args...)...)
	cmd.Env = append(os.Environ(), "GIT_TERMINAL_PROMPT=0")
	cmd.WaitDelay = 2 * time.Second
	var stderr bytes.Buffer
	cmd.Stderr = &stderr
	out, err := cmd.Output()
	if err != nil {
		if ctx.Err() != nil {
			return "", fmt.Errorf("git %s took longer than %s", args[0], timeout)
		}
		msg := strings.TrimSpace(stderr.String())
		if i := strings.IndexByte(msg, '\n'); i >= 0 {
			msg = msg[:i]
		}
		if msg == "" {
			msg = err.Error()
		}
		return "", errors.New(msg)
	}
	return strings.TrimSpace(string(out)), nil
}

func git(dir string, args ...string) (string, error) {
	return runGit(dir, agentHereGitTimeout, args...)
}

// mainTreeOf is the main working tree of the repository dir is in (for a linked worktree, the tree it belongs to).
func mainTreeOf(dir, top string) string {
	common, err := git(dir, "rev-parse", "--path-format=absolute", "--git-common-dir")
	if err != nil || filepath.Base(common) != ".git" {
		return top
	}
	return filepath.Dir(common)
}

var slugUnsafe = regexp.MustCompile(`[^a-z0-9]+`)

// slugFor makes a folder name safe for a branch and a path: lowercase a-z 0-9 and -, at most 24 characters.
func slugFor(name string) string {
	s := strings.Trim(slugUnsafe.ReplaceAllString(strings.ToLower(name), "-"), "-")
	if len(s) > 24 {
		s = strings.TrimRight(s[:24], "-")
	}
	if s == "" {
		return "agent"
	}
	return s
}

// agentArgv is the command line that starts agent with an optional first prompt. Empty: the host's shell.
func agentArgv(agent, prompt string) []string {
	argv := []string{}
	// A prompt is text, never an option: one that starts with '-' would be read as a flag
	// (--dangerously-skip-permissions). A leading space keeps it an argument to every agent's parser.
	if strings.HasPrefix(prompt, "-") {
		prompt = " " + prompt
	}
	switch agent {
	case "shell":
		return argv
	case "agy":
		argv = append(argv, "agy")
		if prompt != "" {
			argv = append(argv, "-i", prompt)
		}
	case "opencode":
		argv = append(argv, "opencode")
		if prompt != "" {
			argv = append(argv, "--prompt", prompt)
		}
	default: // claude, codex: the prompt is the first argument
		argv = append(argv, agent)
		if prompt != "" {
			argv = append(argv, prompt)
		}
	}
	return argv
}

// branchProblem says what is wrong with a new branch's name in repo, or "".
func branchProblem(repo, branch string) string {
	if branch == "" {
		return "Give the branch a name."
	}
	if strings.IndexFunc(branch, unicode.IsControl) >= 0 || strings.Contains(branch, "..") ||
		strings.HasPrefix(branch, "-") || strings.Contains(branch, "@{") {
		return fmt.Sprintf("%q is not a valid branch name.", branch)
	}
	if _, err := git(repo, "check-ref-format", "--branch", branch); err != nil {
		return fmt.Sprintf("%q is not a valid branch name.", branch)
	}
	if _, err := git(repo, "rev-parse", "--verify", "--quiet", "refs/heads/"+branch); err == nil {
		return fmt.Sprintf("Branch %s already exists: choose another name.", branch)
	}
	return ""
}

// worktreeFolder is where a worktree for branch goes: root/<the branch's last part>, or "" when that would not
// be a folder inside root.
func worktreeFolder(root, branch string) string {
	last := branch[strings.LastIndex(branch, "/")+1:]
	if last == "" || last == "." || last == ".." || strings.ContainsAny(last, `\:`) {
		return ""
	}
	p := filepath.Join(root, last)
	rel, err := filepath.Rel(root, p)
	if err != nil || rel == "." || rel == ".." || strings.HasPrefix(rel, ".."+string(filepath.Separator)) {
		return ""
	}
	return p
}

// defaultBase fetches origin (bounded; a failure is said, never fatal) and names its default branch: origin/HEAD,
// else origin/main, origin/master, else the current branch when there is no origin.
func (h *agentHere) defaultBase(repo string) (base, note string) {
	if _, err := git(repo, "remote", "get-url", "origin"); err != nil {
		return currentRef(repo), ""
	}
	_, fetchErr := runGit(repo, h.fetchTimeout, "fetch", "--quiet", "origin")
	base = ""
	if ref, err := git(repo, "symbolic-ref", "--quiet", "--short", "refs/remotes/origin/HEAD"); err == nil && ref != "" {
		base = ref
	} else {
		for _, b := range []string{"origin/main", "origin/master"} {
			if _, err := git(repo, "rev-parse", "--verify", "--quiet", b+"^{commit}"); err == nil {
				base = b
				break
			}
		}
	}
	if base == "" {
		base = currentRef(repo)
	}
	if fetchErr != nil {
		note = fmt.Sprintf("BeagleTerm could not fetch, using the last known %s (%s).", base, fetchErr.Error())
	}
	return base, note
}

func currentRef(repo string) string {
	if b, err := git(repo, "symbolic-ref", "--quiet", "--short", "HEAD"); err == nil && b != "" {
		return b
	}
	if c, err := git(repo, "rev-parse", "--short", "HEAD"); err == nil {
		return c
	}
	return "HEAD"
}

// agentForm is what the form asks.
type agentForm struct {
	Branch, Base, Agent, Folder, Open, Prompt string
}

// formAsk is one form: its id and words, the agents to choose from, and which of the two places it asks for.
type formAsk struct {
	ID, Title, Markdown string
	Agents              []string
	Branch, Folder      bool
}

func (f agentForm) placement() string {
	if f.Open == agentHereDeskLabel {
		return "desktop"
	}
	return "tile"
}

// askForm posts the form and waits. answered is false when the user cancelled, dismissed it or did not answer.
func (h *agentHere) askForm(ask formAsk, f agentForm) (agentForm, bool, error) {
	var fields []any
	if ask.Branch {
		fields = append(fields,
			map[string]any{"name": "branch", "label": "Branch", "type": "text", "value": f.Branch},
			map[string]any{"name": "base", "label": "Base", "type": "text", "value": f.Base})
	}
	fields = append(fields,
		map[string]any{"name": "agent", "label": "Agent", "type": "select", "options": ask.Agents, "value": f.Agent})
	if ask.Folder {
		fields = append(fields, map[string]any{"name": "folder", "label": "Folder", "type": "text", "value": f.Folder})
	}
	fields = append(fields,
		map[string]any{"name": "open", "label": "Open it in", "type": "select",
			"options": []string{agentHereTileLabel, agentHereDeskLabel}, "value": f.Open},
		map[string]any{"name": "prompt", "label": "First prompt (optional)", "type": "textarea", "value": f.Prompt})
	params := map[string]any{"as": "", "id": ask.ID, "carrier": "rpc", "kind": "form", "title": ask.Title,
		"data": map[string]any{"markdown": ask.Markdown, "fields": fields},
		"actions": []any{
			map[string]any{"id": "start", "label": "Start", "style": "primary"},
			map[string]any{"id": "cancel", "label": "Cancel"},
		}}
	answer, err := askSurface(h.c, "", ask.ID, params, h.waitSeconds)
	if err != nil {
		return f, false, err
	}
	var a struct {
		Answer string `json:"answer"`
		Values struct {
			Branch *string `json:"branch"`
			Base   *string `json:"base"`
			Agent  *string `json:"agent"`
			Folder *string `json:"folder"`
			Open   *string `json:"open"`
			Prompt *string `json:"prompt"`
		} `json:"values"`
	}
	if err := json.Unmarshal([]byte(answer), &a); err != nil {
		return f, false, err
	}
	if a.Answer != "start" {
		return f, false, nil
	}
	for _, v := range []struct {
		got *string
		dst *string
	}{{a.Values.Branch, &f.Branch}, {a.Values.Base, &f.Base}, {a.Values.Agent, &f.Agent}, {a.Values.Folder, &f.Folder},
		{a.Values.Open, &f.Open}, {a.Values.Prompt, &f.Prompt}} {
		if v.got != nil {
			*v.dst = strings.TrimSpace(*v.got)
		}
	}
	return f, true, nil
}

// ask posts one question with options and waits for the chosen option id ("" for no answer).
func (h *agentHere) ask(cwd string, p noticePost) (string, error) {
	params, err := p.params(cwd)
	if err != nil {
		return "", err
	}
	raw, err := h.c.Call("notice.post", params)
	if err != nil {
		return "", errors.New(noticeRefusalText(err))
	}
	var posted struct {
		Notice struct {
			ID string `json:"id"`
		} `json:"notice"`
	}
	_ = json.Unmarshal(raw, &posted)
	raw, err = h.c.Call("notice.waitAction", map[string]any{"id": posted.Notice.ID, "timeoutMs": int64(h.waitSeconds * 1000)})
	if err != nil {
		return "", errors.New(noticeRefusalText(err))
	}
	var reply struct {
		ActionID string `json:"actionId"`
		Answer   *struct {
			Choices []string `json:"choices"`
		} `json:"answer"`
	}
	_ = json.Unmarshal(raw, &reply)
	if reply.Answer != nil && len(reply.Answer.Choices) > 0 {
		return reply.Answer.Choices[0], nil
	}
	return reply.ActionID, nil
}

// result reports the run's result; the reply's opened terminal, if any.
func (h *agentHere) result(params map[string]any) (string, error) {
	raw, err := h.c.Call("action.result", params)
	if err != nil {
		return "", errors.New(actionRefusalText(err))
	}
	var r struct {
		Run struct {
			Result *struct {
				Opened *struct {
					ProcessID string `json:"processId"`
				} `json:"opened"`
			} `json:"result"`
		} `json:"run"`
	}
	_ = json.Unmarshal(raw, &r)
	if r.Run.Result != nil && r.Run.Result.Opened != nil {
		return r.Run.Result.Opened.ProcessID, nil
	}
	return "", nil
}

// toast reports a one-line outcome and prints it; the exit code it implies.
func (h *agentHere) toast(text, tone string) int {
	fmt.Fprintln(h.out, text)
	if _, err := h.result(map[string]any{"toast": text, "tone": tone}); err != nil {
		fmt.Fprintf(h.errOut, "bctl: %s\n", err)
	}
	if tone == "bad" {
		return 1
	}
	return 0
}

// tellCaller mails the terminal that ran the action (bctl action run), when one did.
func (h *agentHere) tellCaller(text string) {
	to := h.getenv("BEAGLE_ACTION_CALLER")
	if to == "" {
		return
	}
	if _, err := sendMessage(h.c, map[string]any{"to": to, "text": text}); err != nil {
		fmt.Fprintf(h.errOut, "bctl: could not tell %s: %s\n", to, msgRefusalText(err))
	}
}

// open opens the agent beside the user and says what was done.
func (h *agentHere) open(f agentForm, cwd, name, toast, mail string) int {
	params := map[string]any{
		"open":  map[string]any{"argv": agentArgv(f.Agent, f.Prompt), "cwd": cwd, "title": f.Agent + " · " + name, "placement": f.placement()},
		"toast": toast, "tone": "ok",
	}
	pid, err := h.result(params)
	if err != nil {
		fmt.Fprintf(h.errOut, "bctl: %s\n", err)
		return 1
	}
	// stdout gets the whole account (the full path), as the calling agent's mail does; the toast is the short receipt.
	fmt.Fprintln(h.out, mail)
	if pid != "" {
		mail += " (terminal " + pid + ")"
	}
	h.tellCaller(mail)
	return 0
}

func (h *agentHere) newAgent(pathArg, rootArg string) int {
	path := h.folder(pathArg)
	top, err := git(path, "rev-parse", "--show-toplevel")
	if err != nil {
		return h.newWithoutRepo(path)
	}
	main := mainTreeOf(path, top)
	base, note := h.defaultBase(top)
	dirty := false
	if st, err := git(top, "status", "--porcelain"); err == nil && st != "" {
		dirty = true
	}
	root := rootArg
	if root == "" {
		root = h.getenv("BEAGLE_WORKTREE_ROOT")
	}
	if root == "" {
		root = filepath.Join(filepath.Dir(main), filepath.Base(main)+"-wt")
	}
	if !filepath.IsAbs(root) {
		return h.toast(fmt.Sprintf("New agent here: the worktree folder %q is not an absolute path", root), "bad")
	}
	root = filepath.Clean(root)

	agents, agentsNote := h.offeredHere()
	stamp := h.now().Format("20060102-1504")
	f := agentForm{Branch: "agent/" + slugFor(filepath.Base(path)) + "-" + stamp, Base: base, Agent: agents[0], Open: agentHereTileLabel}
	problem := ""
	for round := 0; round < agentHereMaxRounds; round++ {
		where := worktreeFolder(root, f.Branch)
		var md strings.Builder
		if problem != "" {
			fmt.Fprintf(&md, "**%s**\n\n", problem)
		}
		if where != "" {
			fmt.Fprintf(&md, "**New worktree:** `%s`\n\n", where)
		} else {
			fmt.Fprintf(&md, "**New worktree in:** `%s`\n\n", root)
		}
		from := "Base"
		if note == "" && strings.HasPrefix(f.Base, "origin/") {
			from = "Base (fetched from origin first)"
		}
		fmt.Fprintf(&md, "Makes the branch below from %s in this new folder, and starts the agent there. "+
			"Your current checkout is not touched. Cancel creates nothing.\n", from)
		if note != "" {
			fmt.Fprintf(&md, "\n_%s_\n", note)
		}
		if agentsNote != "" {
			fmt.Fprintf(&md, "\n%s\n", agentsNote)
		}
		if dirty {
			fmt.Fprintf(&md, "\n`%s` has uncommitted changes: they stay where they are and are not carried over.\n", top)
		}
		got, answered, err := h.askForm(formAsk{ID: agentHereFormID, Title: "New agent here", Markdown: md.String(), Agents: agents, Branch: true}, f)
		if err != nil {
			fmt.Fprintf(h.errOut, "bctl: %s\n", err)
			return 1
		}
		if !answered {
			fmt.Fprintln(h.out, "New agent here: nothing created")
			return 0
		}
		f = got
		if problem = h.formProblem(main, root, agents, f); problem != "" {
			continue
		}
		where = worktreeFolder(root, f.Branch)
		if err := os.MkdirAll(root, 0o755); err != nil {
			return h.toast("New agent here: could not make "+root+": "+err.Error(), "bad")
		}
		if err := recordWorktree(h.c, main, where, f.Branch); err != nil {
			problem = "nothing was made, because it could not be put down whose the worktree is: " + err.Error()
			continue
		}
		if _, err := git(main, "worktree", "add", "-b", f.Branch, "--", where, f.Base); err != nil {
			forgetWorktree(h.c, where)
			problem = "git could not make the worktree: " + err.Error()
			continue
		}
		name := filepath.Base(where)
		// The toast is the receipt: which agent, on which branch, in which folder (beside the repository, so short).
		return h.open(f, where, name, fmt.Sprintf("%s started on new branch %s · %s", f.Agent, f.Branch, filepath.Join(filepath.Base(root), name)),
			fmt.Sprintf("Started %s in worktree %s on %s", f.Agent, where, f.Branch))
	}
	return h.toast("New agent here: gave up after too many attempts", "warn")
}

// formProblem checks an answered form; "" when it can be made.
func (h *agentHere) formProblem(repo, root string, agents []string, f agentForm) string {
	if !contains(agents, f.Agent) {
		return fmt.Sprintf("Choose an agent: %s.", strings.Join(agents, ", "))
	}
	if p := branchProblem(repo, f.Branch); p != "" {
		return p
	}
	where := worktreeFolder(root, f.Branch)
	if where == "" {
		return fmt.Sprintf("The last part of %q cannot name a folder in %s.", f.Branch, root)
	}
	if _, err := os.Lstat(where); err == nil {
		return fmt.Sprintf("The folder %s already exists: choose another branch name.", where)
	}
	if f.Base == "" || strings.HasPrefix(f.Base, "-") {
		return "Give a base to branch from."
	}
	if _, err := git(repo, "rev-parse", "--verify", "--quiet", f.Base+"^{commit}"); err != nil {
		return fmt.Sprintf("Base %s is not a commit in this repository.", f.Base)
	}
	return ""
}

// newWithoutRepo: no repository, so no worktree; asks once whether to start in the folder itself.
func (h *agentHere) newWithoutRepo(path string) int {
	choice, err := h.ask(path, noticePost{Scope: "host", Title: "No git repository here: start the agent in this folder?",
		Body: fmt.Sprintf("%s is not in a git repository, so there is no worktree to make: the agent works directly on the files in this folder.", path),
		Question: &noticeQuestion{FreeText: new(bool), Options: []noticeOption{ // a command asks: nobody reads words
			{ID: "here", Label: "Start here without a worktree"},
			{ID: "cancel", Label: "Cancel"},
		}}}) // nothing recommended: starting with no isolation is the user's call
	if err != nil {
		fmt.Fprintf(h.errOut, "bctl: %s\n", err)
		return 1
	}
	if choice != "here" {
		fmt.Fprintln(h.out, "New agent here: nothing started")
		return 0
	}
	agents, agentsNote := h.offeredHere()
	md := fmt.Sprintf("Starts the agent in `%s`.\n", path)
	if agentsNote != "" {
		md += "\n" + agentsNote + "\n"
	}
	f, answered, err := h.askForm(formAsk{ID: agentHereFormID, Title: "New agent here", Markdown: md, Agents: agents},
		agentForm{Agent: agents[0], Open: agentHereTileLabel})
	if err != nil {
		fmt.Fprintf(h.errOut, "bctl: %s\n", err)
		return 1
	}
	if !answered {
		fmt.Fprintln(h.out, "New agent here: nothing started")
		return 0
	}
	if !contains(agents, f.Agent) {
		f.Agent = agents[0]
	}
	return h.open(f, path, filepath.Base(path), fmt.Sprintf("Started %s in %s", f.Agent, path),
		fmt.Sprintf("Started %s in %s", f.Agent, path))
}

// ---- remove -------------------------------------------------------------------------------------------------

// worktreeWork is what removing a worktree would lose.
type worktreeWork struct {
	changed, untracked, unpushed, ignored int
	ignoredExample                        string
	inProgress                            []string
}

// regenerable are ignored directories a build or an install makes again; anything else ignored (.env, local
// settings, notes) is the user's and is named before it goes, because git worktree remove deletes ignored files.
var regenerable = map[string]bool{"node_modules": true, "bin": true, "obj": true, "dist": true, "build": true,
	"target": true, "out": true, ".venv": true, "venv": true, "__pycache__": true, ".cache": true, ".next": true,
	".svelte-kit": true, ".tman": true, "coverage": true, ".pytest_cache": true, ".mypy_cache": true, ".gradle": true}

func plural(n int, one, many string) string {
	if n == 1 {
		return "1 " + one
	}
	return strconv.Itoa(n) + " " + many
}

// loss names it: "3 uncommitted files, 1 untracked file, 2 commits not on any remote", or "".
func (w worktreeWork) loss() string {
	var parts []string
	if w.changed > 0 {
		parts = append(parts, plural(w.changed, "uncommitted file", "uncommitted files"))
	}
	if w.untracked > 0 {
		parts = append(parts, plural(w.untracked, "untracked file", "untracked files"))
	}
	if w.unpushed > 0 {
		parts = append(parts, plural(w.unpushed, "commit not on any remote", "commits not on any remote"))
	}
	if w.ignored > 0 {
		parts = append(parts, plural(w.ignored, "ignored file", "ignored files")+" ("+w.ignoredExample+")")
	}
	for _, p := range w.inProgress {
		parts = append(parts, "a "+p+" in progress")
	}
	return strings.Join(parts, ", ")
}

func inspectWorktree(top, gitDir string) (worktreeWork, error) {
	var w worktreeWork
	st, err := git(top, "status", "--porcelain=v2", "--branch", "--untracked-files=all")
	if err != nil {
		return w, err
	}
	for _, l := range strings.Split(st, "\n") {
		switch {
		case strings.HasPrefix(l, "1 "), strings.HasPrefix(l, "2 "), strings.HasPrefix(l, "u "):
			w.changed++
		case strings.HasPrefix(l, "? "):
			w.untracked++
		}
	}
	ig, err := git(top, "status", "--porcelain=v2", "--ignored=traditional", "--untracked-files=normal")
	if err != nil {
		return w, err
	}
	for _, l := range strings.Split(ig, "\n") {
		name, ok := strings.CutPrefix(l, "! ")
		if !ok {
			continue
		}
		first, _, _ := strings.Cut(strings.TrimSuffix(name, "/"), "/")
		if regenerable[first] || regenerable[filepath.Base(strings.TrimSuffix(name, "/"))] {
			continue
		}
		if w.ignored == 0 {
			w.ignoredExample = name
		}
		w.ignored++
	}
	n, err := git(top, "rev-list", "--count", "HEAD", "--not", "--remotes")
	if err != nil {
		return w, err
	}
	w.unpushed, _ = strconv.Atoi(n)
	for file, what := range map[string]string{"MERGE_HEAD": "merge", "rebase-merge": "rebase", "rebase-apply": "rebase",
		"CHERRY_PICK_HEAD": "cherry-pick", "REVERT_HEAD": "revert"} {
		if _, err := os.Stat(filepath.Join(gitDir, file)); err == nil && !contains(w.inProgress, what) {
			w.inProgress = append(w.inProgress, what)
		}
	}
	return w, nil
}

func (h *agentHere) removeWorktree(pathArg string) int {
	path := h.folder(pathArg)
	notLinked := func() int {
		return h.toast(fmt.Sprintf("%s is not a linked worktree: nothing removed", path), "warn")
	}
	top, err := git(path, "rev-parse", "--show-toplevel")
	if err != nil {
		return notLinked()
	}
	if real, err := filepath.EvalSymlinks(top); err == nil {
		top = real
	}
	gitDir, err1 := git(path, "rev-parse", "--path-format=absolute", "--git-dir")
	common, err2 := git(path, "rev-parse", "--path-format=absolute", "--git-common-dir")
	if err1 != nil || err2 != nil || filepath.Clean(top) != filepath.Clean(path) ||
		filepath.Clean(gitDir) == filepath.Clean(common) {
		return notLinked() // a subfolder, or the main working tree, which is never removed
	}
	main := filepath.Dir(common)
	branch, _ := git(top, "symbolic-ref", "--quiet", "--short", "HEAD")

	work, err := inspectWorktree(top, gitDir)
	if err != nil {
		return h.toast("Could not read "+top+": "+err.Error(), "bad")
	}
	needed, err := worktreeNeededBy(h.c, top, h.getenv("BEAGLE_PROCESS_ID"))
	if err != nil {
		return h.toast("Kept worktree "+top+": what still needs it could not be read", "bad")
	}
	force := false
	if loss := work.loss(); loss != "" || len(needed) > 0 {
		on := ""
		if branch != "" {
			on = " on " + branch
		}
		title := fmt.Sprintf("Remove worktree %s? It has %s", filepath.Base(top), loss)
		body := fmt.Sprintf("`%s`%s has %s. Removing it deletes them; keeping it changes nothing.", top, on, loss)
		if len(needed) > 0 {
			body = "Still needed by: " + thingsText(needed) + ".\n\n" + body
			if loss == "" {
				title = fmt.Sprintf("Remove worktree %s? Something still works in it", filepath.Base(top))
				body = fmt.Sprintf("`%s`%s is still needed by: %s. Removing it takes the folder away from under it; keeping it changes nothing.", top, on, thingsText(needed))
			}
		}
		choice, err := h.ask(top, noticePost{
			Title: title,
			Body:  body,
			Question: &noticeQuestion{FreeText: new(bool), Options: []noticeOption{ // a command asks: nobody reads words
				{ID: "keep", Label: "Keep it", Detail: "Nothing is removed."},
				{ID: "remove", Label: "Remove anyway", Detail: "Deletes the folder, its branch and the work named above."},
			}, Recommended: []string{"keep"}}})
		if err != nil {
			fmt.Fprintf(h.errOut, "bctl: %s\n", err)
			return 1
		}
		if choice != "remove" {
			return h.toast("Kept worktree "+top, "info")
		}
		// With nothing to lose git keeps its own guard: what was written since is not lost.
		force = loss != ""
	}

	args := []string{"worktree", "remove"}
	if force {
		args = append(args, "--force")
	}
	if _, err := git(main, append(args, "--", top)...); err != nil {
		return h.toast("Could not remove "+top+": "+err.Error(), "bad")
	}
	forgetWorktree(h.c, top)
	if branch == "" {
		return h.toast("Removed worktree "+top, "ok")
	}
	del := "-d"
	if force {
		del = "-D"
	}
	if _, err := git(main, "branch", del, "--", branch); err != nil {
		return h.toast(fmt.Sprintf("Removed worktree %s; kept branch %s (%s)", top, branch, err.Error()), "info")
	}
	return h.toast(fmt.Sprintf("Removed worktree %s and its branch %s", top, branch), "ok")
}
