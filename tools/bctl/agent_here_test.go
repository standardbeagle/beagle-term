package main

import (
	"bytes"
	"encoding/json"
	"os"
	"os/exec"
	"path/filepath"
	"strings"
	"testing"
	"time"
)

// ---- real git repositories: a bare "origin" and a clone of it ----------------------------------------------

func gitT(t *testing.T, dir string, args ...string) string {
	t.Helper()
	cmd := exec.Command("git", append([]string{"-C", dir}, args...)...)
	cmd.Env = append(os.Environ(), "GIT_AUTHOR_NAME=t", "GIT_AUTHOR_EMAIL=t@example.com",
		"GIT_COMMITTER_NAME=t", "GIT_COMMITTER_EMAIL=t@example.com", "GIT_CONFIG_NOSYSTEM=1")
	out, err := cmd.CombinedOutput()
	if err != nil {
		t.Fatalf("git %v in %s: %v\n%s", args, dir, err, out)
	}
	return strings.TrimSpace(string(out))
}

// newClone makes <root>/origin.git (default branch main, one commit) and clones it to <root>/src/<name>.
func newClone(t *testing.T, name string) (root, clone string) {
	t.Helper()
	if _, err := exec.LookPath("git"); err != nil {
		t.Skip("no git")
	}
	root, _ = filepath.EvalSymlinks(t.TempDir())
	t.Setenv("GIT_CEILING_DIRECTORIES", root)
	t.Setenv("HOME", root) // no user gitconfig steers the test
	origin := filepath.Join(root, "origin.git")
	gitT(t, root, "init", "-q", "--bare", "-b", "main", origin)
	seed := filepath.Join(root, "seed")
	gitT(t, root, "init", "-q", "-b", "main", seed)
	if err := os.WriteFile(filepath.Join(seed, "README"), []byte("hi\n"), 0o644); err != nil {
		t.Fatal(err)
	}
	gitT(t, seed, "add", "README")
	gitT(t, seed, "commit", "-q", "-m", "first")
	gitT(t, seed, "push", "-q", origin, "main")
	if err := os.MkdirAll(filepath.Join(root, "src"), 0o755); err != nil {
		t.Fatal(err)
	}
	clone = filepath.Join(root, "src", name)
	gitT(t, root, "clone", "-q", origin, clone)
	return root, clone
}

// ---- the daemon, faked --------------------------------------------------------------------------------------

// formAnswer is a surface.waitEvent reply pressing actionID with values.
func formAnswer(actionID string, values map[string]any) string {
	v, _ := json.Marshal(values)
	return `{"events":[{"type":"action","actionId":"` + actionID + `","values":` + string(v) + `}]}`
}

const noEvents = `{"events":[]}`

// foundAgents is a start.found answer listing these agents, after a source that has none of them.
func foundAgents(commands ...string) string {
	entries := []string{`{"id":"powershell:pwsh","source":"powershell","name":"PowerShell","command":"pwsh"}`}
	state := "nothing"
	for _, c := range commands {
		state = "found"
		entries = append(entries, `{"id":"agents:`+c+`","source":"agents","name":"The `+c+`","command":"`+c+`"}`)
	}
	return `{"runId":"s1","revision":2,"sources":[{"id":"powershell","state":"found"},{"id":"agents","state":"` + state +
		`"}],"entries":[` + strings.Join(entries, ",") + `]}`
}

func newAgentHereT(t *testing.T, c caller, env map[string]string) (*agentHere, *bytes.Buffer, *bytes.Buffer) {
	t.Helper()
	var out, errOut bytes.Buffer
	return &agentHere{
		c:            c,
		getenv:       func(k string) string { return env[k] },
		getwd:        func() (string, error) { return "/nowhere", nil },
		now:          func() time.Time { return time.Date(2026, 12, 21, 10, 30, 0, 0, time.Local) },
		out:          &out,
		errOut:       &errOut,
		fetchTimeout: 10 * time.Second,
		waitSeconds:  600,
		home:         t.TempDir(),
		goos:         "linux",
	}, &out, &errOut
}

func callsOf(calls []fakeCall, method string) []fakeCall {
	var got []fakeCall
	for _, c := range calls {
		if c.Method == method {
			got = append(got, c)
		}
	}
	return got
}

func formOf(t *testing.T, post fakeCall) (string, map[string]map[string]any) {
	t.Helper()
	data, _ := post.Params["data"].(map[string]any)
	md, _ := data["markdown"].(string)
	fields := map[string]map[string]any{}
	list, _ := data["fields"].([]any)
	for _, f := range list {
		m := f.(map[string]any)
		fields[m["name"].(string)] = m
	}
	return md, fields
}

// ---- pure rules -------------------------------------------------------------------------------------------

func TestAgentHereSlugIsTheFolderNameMadeSafe(t *testing.T) {
	for in, want := range map[string]string{
		"app":                                "app",
		"My Cool_Repo!!":                     "my-cool-repo",
		"--x--":                              "x",
		"résumé":                             "r-sum",
		"a-very-long-repository-name-indeed": "a-very-long-repository-n",
		"...":                                "agent",
	} {
		if got := slugFor(in); got != want {
			t.Errorf("slugFor(%q) = %q, want %q", in, got, want)
		}
		if len(slugFor(in)) > 24 {
			t.Errorf("slugFor(%q) is longer than 24", in)
		}
	}
}

func TestAgentHereAgentArgv(t *testing.T) {
	for _, c := range []struct {
		agent, prompt string
		want          []string
	}{
		{"claude", "", []string{"claude"}},
		{"claude", "fix the bug", []string{"claude", "fix the bug"}},
		{"codex", "go", []string{"codex", "go"}},
		{"agy", "", []string{"agy"}},
		{"agy", "go", []string{"agy", "-i", "go"}},
		{"opencode", "go", []string{"opencode", "--prompt", "go"}},
		{"opencode", "", []string{"opencode"}},
		{"shell", "ignored", []string{}},
		// A prompt is never an option.
		{"claude", "--dangerously-skip-permissions", []string{"claude", " --dangerously-skip-permissions"}},
		{"opencode", "-x", []string{"opencode", "--prompt", " -x"}},
	} {
		got := agentArgv(c.agent, c.prompt)
		if strings.Join(got, "\x00") != strings.Join(c.want, "\x00") || got == nil {
			t.Errorf("agentArgv(%q, %q) = %q, want %q", c.agent, c.prompt, got, c.want)
		}
	}
}

func TestAgentHereBranchNamesFollowGitsRules(t *testing.T) {
	_, clone := newClone(t, "app")
	for _, bad := range []string{"", "a..b", "-x", "a\x01b", "a b", "a~1", "a/", "x.lock", "refs/../x"} {
		if branchProblem(clone, bad) == "" {
			t.Errorf("branch %q was accepted", bad)
		}
	}
	for _, ok := range []string{"agent/app-20261221-1030", "feature/x_y.z"} {
		if p := branchProblem(clone, ok); p != "" {
			t.Errorf("branch %q refused: %s", ok, p)
		}
	}
	gitT(t, clone, "branch", "taken")
	if p := branchProblem(clone, "taken"); !strings.Contains(p, "already exists") {
		t.Errorf("an existing branch: %q", p)
	}
}

// ---- new ----------------------------------------------------------------------------------------------------

func TestAgentHereNewOutsideARepositoryAsksOnce(t *testing.T) {
	root, _ := filepath.EvalSymlinks(t.TempDir())
	t.Setenv("GIT_CEILING_DIRECTORIES", root)
	plain := filepath.Join(root, "notes")
	if err := os.MkdirAll(plain, 0o755); err != nil {
		t.Fatal(err)
	}

	c := &sequenceCaller{replies: map[string][]string{
		"notice.post":       {`{"notice":{"id":"n1"}}`},
		"notice.waitAction": {`{"answer":{"choices":["cancel"]}}`},
	}}
	h, _, _ := newAgentHereT(t, c, map[string]string{"BEAGLE_ACTION_PATH": plain})
	if code := h.newAgent("", ""); code != 0 {
		t.Fatalf("cancel exits %d", code)
	}
	posts := callsOf(c.calls, "notice.post")
	if len(posts) != 1 {
		t.Fatalf("%d questions", len(posts))
	}
	q, _ := json.Marshal(posts[0].Params["question"])
	if !strings.Contains(string(q), "Start here without a worktree") || !strings.Contains(string(q), "Cancel") {
		t.Fatalf("question %s", q)
	}
	// Starting with no isolation is the user's call: nothing is recommended.
	if strings.Contains(string(q), `"recommended":["`) {
		t.Fatalf("question recommends: %s", q)
	}
	// It says what starting there means: no isolation, the folder's own files.
	if body, _ := posts[0].Params["body"].(string); !strings.Contains(body, "works directly on the files in this folder") {
		t.Fatalf("body %q", body)
	}
	if len(callsOf(c.calls, "action.result")) != 0 || len(callsOf(c.calls, "surface.post")) != 0 {
		t.Fatal("a cancel starts nothing")
	}

	// "Start here": the agent form without branch or base, then the agent opens in the folder itself.
	c = &sequenceCaller{replies: map[string][]string{
		"notice.post":       {`{"notice":{"id":"n1"}}`},
		"notice.waitAction": {`{"answer":{"choices":["here"]}}`},
		"surface.post":      {`{}`},
		"surface.waitEvent": {noEvents, formAnswer("start", map[string]any{"agent": "codex", "open": "A new desktop", "prompt": "tidy"})},
		"action.result":     {`{"runId":"r1","run":{}}`},
	}}
	h, _, _ = newAgentHereT(t, c, map[string]string{"BEAGLE_ACTION_PATH": plain})
	if code := h.newAgent("", ""); code != 0 {
		t.Fatalf("exit %d", code)
	}
	_, fields := formOf(t, callsOf(c.calls, "surface.post")[0])
	if fields["branch"] != nil || fields["base"] != nil || fields["agent"] == nil {
		t.Fatalf("form fields %v", fields)
	}
	res := callsOf(c.calls, "action.result")
	if len(res) != 1 {
		t.Fatalf("%d results", len(res))
	}
	if got := paramsJSON(t, res[0].Params); got != `{"open":{"argv":["codex","tidy"],"cwd":"`+plain+`","placement":"desktop","title":"codex · notes"},"toast":"Started codex in `+plain+`","tone":"ok"}` {
		t.Fatalf("result %s", got)
	}
}

func TestAgentHereNewOffersTheDefaultsAndMakesTheWorktree(t *testing.T) {
	root, clone := newClone(t, "app")
	c := &sequenceCaller{replies: map[string][]string{
		"surface.post":      {`{}`},
		"surface.waitEvent": {noEvents, formAnswer("start", map[string]any{"branch": "agent/app-20261221-1030", "base": "origin/main", "agent": "claude", "open": "A tile beside me", "prompt": "fix the bug"})},
		"action.result":     {`{"runId":"r1","run":{"result":{"opened":{"processId":"p9","cwd":"x","placement":"tile"}}}}`},
		"msg.send":          {`{"results":[]}`},
	}}
	h, out, errOut := newAgentHereT(t, c, map[string]string{"BEAGLE_ACTION_PATH": clone, "BEAGLE_ACTION_CALLER": "caller-1"})
	if code := h.newAgent("", ""); code != 0 {
		t.Fatalf("exit %d: %s", code, errOut.String())
	}
	md, fields := formOf(t, callsOf(c.calls, "surface.post")[0])
	want := map[string]string{"branch": "agent/app-20261221-1030", "base": "origin/main", "agent": "claude", "open": "A tile beside me", "prompt": ""}
	for name, v := range want {
		if fields[name] == nil || fields[name]["value"] != v {
			t.Errorf("field %s = %v, want value %q", name, fields[name], v)
		}
	}
	if fields["agent"]["type"] != "select" || fields["prompt"]["type"] != "textarea" {
		t.Errorf("field types %v", fields)
	}
	wt := filepath.Join(root, "src", "app-wt", "app-20261221-1030")
	// The place leads, on a line of its own; the user's own checkout is said to stay as it is, and Cancel to make nothing.
	if !strings.HasPrefix(md, "**New worktree:** `"+wt+"`") || !strings.Contains(md, "Cancel creates nothing") ||
		!strings.Contains(md, "fetched from origin first") || !strings.Contains(md, "current checkout is not touched") ||
		strings.Contains(md, "uncommitted") {
		t.Errorf("form text:\n%s", md)
	}

	if got := gitT(t, wt, "rev-parse", "--abbrev-ref", "HEAD"); got != "agent/app-20261221-1030" {
		t.Fatalf("worktree on %q", got)
	}
	res := callsOf(c.calls, "action.result")
	wantRes := `{"open":{"argv":["claude","fix the bug"],"cwd":"` + wt + `","placement":"tile","title":"claude · app-20261221-1030"},` +
		`"toast":"claude started on new branch agent/app-20261221-1030 · ` + filepath.Join("app-wt", "app-20261221-1030") + `","tone":"ok"}`
	if len(res) != 1 || paramsJSON(t, res[0].Params) != wantRes {
		t.Fatalf("result\n got %v\nwant %s", res, wantRes)
	}
	mail := callsOf(c.calls, "msg.send")
	if len(mail) != 1 || mail[0].Params["to"] != "caller-1" ||
		!strings.Contains(mail[0].Params["text"].(string), "Started claude in worktree "+wt+" on agent/app-20261221-1030") {
		t.Fatalf("mail %v", mail)
	}
	if !strings.Contains(out.String(), wt) {
		t.Errorf("stdout %q", out.String())
	}
}

func TestAgentHereNewNamesUncommittedChangesThatStayBehind(t *testing.T) {
	_, clone := newClone(t, "app")
	if err := os.WriteFile(filepath.Join(clone, "README"), []byte("changed\n"), 0o644); err != nil {
		t.Fatal(err)
	}
	c := &sequenceCaller{replies: map[string][]string{
		"surface.post":      {`{}`},
		"surface.waitEvent": {noEvents, `{"events":[{"type":"dismissed"}]}`},
	}}
	h, _, _ := newAgentHereT(t, c, map[string]string{"BEAGLE_ACTION_PATH": clone})
	if code := h.newAgent("", ""); code != 0 {
		t.Fatalf("a dismissed form exits %d", code)
	}
	md, _ := formOf(t, callsOf(c.calls, "surface.post")[0])
	if !strings.Contains(md, "uncommitted changes") || !strings.Contains(md, "stay") {
		t.Fatalf("form text:\n%s", md)
	}
	if len(callsOf(c.calls, "action.result")) != 0 {
		t.Fatal("a dismissed form creates nothing")
	}
}

func TestAgentHereNewSaysWhenItCouldNotFetch(t *testing.T) {
	_, clone := newClone(t, "app")
	gitT(t, clone, "remote", "set-url", "origin", filepath.Join(clone, "gone.git"))
	c := &sequenceCaller{replies: map[string][]string{
		"surface.post":      {`{}`},
		"surface.waitEvent": {noEvents, formAnswer("cancel", nil)},
	}}
	h, _, _ := newAgentHereT(t, c, map[string]string{"BEAGLE_ACTION_PATH": clone})
	_ = h.newAgent("", "")
	md, fields := formOf(t, callsOf(c.calls, "surface.post")[0])
	if !strings.Contains(md, "could not fetch, using the last known origin/main") || fields["base"]["value"] != "origin/main" {
		t.Fatalf("form text:\n%s\nbase %v", md, fields["base"])
	}
}

func TestAgentHereNewNeverReusesABranchOrAFolder(t *testing.T) {
	root, clone := newClone(t, "app")
	gitT(t, clone, "branch", "agent/app-20261221-1030")
	if err := os.MkdirAll(filepath.Join(root, "src", "app-wt", "other"), 0o755); err != nil {
		t.Fatal(err)
	}
	start := func(branch string) string {
		return formAnswer("start", map[string]any{"branch": branch, "base": "origin/main", "agent": "shell", "open": "A tile beside me", "prompt": ""})
	}
	c := &sequenceCaller{replies: map[string][]string{
		"surface.post": {`{}`},
		"surface.waitEvent": {noEvents, start("agent/app-20261221-1030"), noEvents, start("agent/other"), noEvents,
			start("bad..name"), noEvents, start("agent/fresh")},
		"action.result": {`{"runId":"r1","run":{}}`},
	}}
	h, _, errOut := newAgentHereT(t, c, map[string]string{"BEAGLE_ACTION_PATH": clone})
	if code := h.newAgent("", ""); code != 0 {
		t.Fatalf("exit %d: %s", code, errOut.String())
	}
	posts := callsOf(c.calls, "surface.post")
	if len(posts) != 4 {
		t.Fatalf("%d forms; want the first and one per problem", len(posts))
	}
	for i, says := range []string{"agent/app-20261221-1030 already exists", "already exists", "not a valid branch name"} {
		md, _ := formOf(t, posts[i+1])
		if !strings.Contains(md, says) {
			t.Errorf("form %d does not say %q:\n%s", i+2, says, md)
		}
	}
	// The folder named in the second problem is the one that was there, and it is untouched.
	md, _ := formOf(t, posts[2])
	if !strings.Contains(md, filepath.Join(root, "src", "app-wt", "other")) {
		t.Errorf("the folder collision does not name the folder:\n%s", md)
	}
	if entries, _ := os.ReadDir(filepath.Join(root, "src", "app-wt", "other")); len(entries) != 0 {
		t.Fatal("an existing folder was written into")
	}
	fresh := filepath.Join(root, "src", "app-wt", "fresh")
	if got := gitT(t, fresh, "rev-parse", "--abbrev-ref", "HEAD"); got != "agent/fresh" {
		t.Fatalf("worktree on %q", got)
	}
	res := callsOf(c.calls, "action.result")
	if len(res) != 1 || paramsJSON(t, res[0].Params["open"].(map[string]any)) != `{"argv":[],"cwd":"`+fresh+`","placement":"tile","title":"shell · fresh"}` {
		t.Fatalf("result %v", res)
	}
}

func TestAgentHereNewKeepsTheWorktreeUnderTheConfiguredRoot(t *testing.T) {
	root, clone := newClone(t, "app")
	wtRoot := filepath.Join(root, "trees")
	c := &sequenceCaller{replies: map[string][]string{
		"surface.post":      {`{}`},
		"surface.waitEvent": {noEvents, formAnswer("start", map[string]any{"branch": "agent/x", "base": "origin/main", "agent": "claude", "open": "A tile beside me"})},
		"action.result":     {`{"runId":"r1","run":{}}`},
	}}
	h, _, errOut := newAgentHereT(t, c, map[string]string{"BEAGLE_ACTION_PATH": clone, "BEAGLE_WORKTREE_ROOT": wtRoot})
	if code := h.newAgent("", ""); code != 0 {
		t.Fatalf("exit %d: %s", code, errOut.String())
	}
	if _, err := os.Stat(filepath.Join(wtRoot, "x", "README")); err != nil {
		t.Fatalf("not made under the configured root: %v", err)
	}
	if p := worktreeFolder(wtRoot, "agent/.."); p != "" {
		t.Fatalf("a branch whose last part leaves the root gave %q", p)
	}
}

// ---- remove -------------------------------------------------------------------------------------------------

func addWorktree(t *testing.T, root, clone, name string) string {
	t.Helper()
	wt := filepath.Join(root, "src", "app-wt", name)
	gitT(t, clone, "worktree", "add", "-q", "-b", "agent/"+name, wt, "origin/main")
	return wt
}

func branchExists(t *testing.T, repo, branch string) bool {
	t.Helper()
	return exec.Command("git", "-C", repo, "rev-parse", "--verify", "--quiet", "refs/heads/"+branch).Run() == nil
}

func TestAgentHereRemoveACleanWorktreeAtOnce(t *testing.T) {
	root, clone := newClone(t, "app")
	wt := addWorktree(t, root, clone, "done")
	c := &sequenceCaller{replies: map[string][]string{"action.result": {`{"runId":"r1","run":{}}`}}}
	h, _, errOut := newAgentHereT(t, c, map[string]string{"BEAGLE_ACTION_PATH": wt})
	if code := h.removeWorktree(""); code != 0 {
		t.Fatalf("exit %d: %s", code, errOut.String())
	}
	if _, err := os.Stat(wt); !os.IsNotExist(err) {
		t.Fatal("the worktree is still there")
	}
	if branchExists(t, clone, "agent/done") {
		t.Fatal("its branch is still there")
	}
	if len(callsOf(c.calls, "notice.post")) != 0 {
		t.Fatal("nothing at risk: no question")
	}
	res := callsOf(c.calls, "action.result")
	if len(res) != 1 || res[0].Params["tone"] != "ok" || !strings.Contains(res[0].Params["toast"].(string), "agent/done") {
		t.Fatalf("result %v", res)
	}
}

func TestAgentHereRemoveAsksBeforeLosingWorkAndNamesIt(t *testing.T) {
	root, clone := newClone(t, "app")
	wt := addWorktree(t, root, clone, "busy")
	if err := os.WriteFile(filepath.Join(wt, "new.go"), []byte("package x\n"), 0o644); err != nil {
		t.Fatal(err)
	}
	gitT(t, wt, "add", "new.go")
	gitT(t, wt, "commit", "-q", "-m", "local only")
	if err := os.WriteFile(filepath.Join(wt, "README"), []byte("edited\n"), 0o644); err != nil {
		t.Fatal(err)
	}
	if err := os.WriteFile(filepath.Join(wt, "scratch.txt"), []byte("x\n"), 0o644); err != nil {
		t.Fatal(err)
	}

	c := &sequenceCaller{replies: map[string][]string{
		"notice.post":       {`{"notice":{"id":"n1"}}`},
		"notice.waitAction": {`{"answer":{"choices":["keep"]}}`},
		"action.result":     {`{"runId":"r1","run":{}}`},
	}}
	h, _, _ := newAgentHereT(t, c, map[string]string{"BEAGLE_ACTION_PATH": wt})
	if code := h.removeWorktree(""); code != 0 {
		t.Fatalf("keep exits %d", code)
	}
	posts := callsOf(c.calls, "notice.post")
	if len(posts) != 1 {
		t.Fatalf("%d questions", len(posts))
	}
	text := posts[0].Params["title"].(string) + "\n" + posts[0].Params["body"].(string)
	if !strings.Contains(text, "1 uncommitted file, 1 untracked file, 1 commit not on any remote") {
		t.Fatalf("the question does not name the loss:\n%s", text)
	}
	q, _ := json.Marshal(posts[0].Params["question"])
	var question struct {
		Options []struct {
			ID    string `json:"id"`
			Label string `json:"label"`
		} `json:"options"`
		Recommended []string `json:"recommended"`
	}
	_ = json.Unmarshal(q, &question)
	if len(question.Options) != 2 || question.Options[0].ID != "keep" || question.Options[0].Label != "Keep it" ||
		question.Options[1].Label != "Remove anyway" || strings.Join(question.Recommended, ",") != "keep" {
		t.Fatalf("question %s: Keep it first and recommended, then Remove anyway", q)
	}
	if _, err := os.Stat(filepath.Join(wt, "scratch.txt")); err != nil || !branchExists(t, clone, "agent/busy") {
		t.Fatal("Keep it removed something")
	}

	c = &sequenceCaller{replies: map[string][]string{
		"notice.post":       {`{"notice":{"id":"n2"}}`},
		"notice.waitAction": {`{"answer":{"choices":["remove"]}}`},
		"action.result":     {`{"runId":"r1","run":{}}`},
	}}
	h, _, errOut := newAgentHereT(t, c, map[string]string{"BEAGLE_ACTION_PATH": wt})
	if code := h.removeWorktree(""); code != 0 {
		t.Fatalf("remove anyway exits %d: %s", code, errOut.String())
	}
	if _, err := os.Stat(wt); !os.IsNotExist(err) || branchExists(t, clone, "agent/busy") {
		t.Fatal("Remove anyway left the worktree or its branch")
	}
}

func TestAgentHereRemoveAnUnansweredQuestionRemovesNothing(t *testing.T) {
	root, clone := newClone(t, "app")
	wt := addWorktree(t, root, clone, "quiet")
	if err := os.WriteFile(filepath.Join(wt, "scratch.txt"), []byte("x\n"), 0o644); err != nil {
		t.Fatal(err)
	}
	c := &sequenceCaller{replies: map[string][]string{
		"notice.post":       {`{"notice":{"id":"n1"}}`},
		"notice.waitAction": {`{"timedOut":true}`},
		"action.result":     {`{"runId":"r1","run":{}}`},
	}}
	h, _, _ := newAgentHereT(t, c, map[string]string{"BEAGLE_ACTION_PATH": wt})
	_ = h.removeWorktree("")
	if _, err := os.Stat(filepath.Join(wt, "scratch.txt")); err != nil {
		t.Fatal("no answer removed the worktree")
	}
}

func TestAgentHereRemoveRefusesAnythingButALinkedWorktreesRoot(t *testing.T) {
	root, clone := newClone(t, "app")
	wt := addWorktree(t, root, clone, "x")
	if err := os.MkdirAll(filepath.Join(wt, "sub"), 0o755); err != nil {
		t.Fatal(err)
	}
	for _, p := range []string{clone, filepath.Join(wt, "sub"), root} {
		c := &sequenceCaller{replies: map[string][]string{"action.result": {`{"runId":"r1","run":{}}`}}}
		h, _, _ := newAgentHereT(t, c, map[string]string{"BEAGLE_ACTION_PATH": p})
		_ = h.removeWorktree("")
		res := callsOf(c.calls, "action.result")
		if len(res) != 1 || res[0].Params["tone"] != "warn" || !strings.Contains(res[0].Params["toast"].(string), "not a linked worktree") {
			t.Errorf("%s: result %v", p, res)
		}
	}
	if _, err := os.Stat(clone); err != nil {
		t.Fatal("the main tree was touched")
	}
}

func TestAgentHereRemoveNamesIgnoredFilesThatAreTheUsers(t *testing.T) {
	root, clone := newClone(t, "app")
	wt := addWorktree(t, root, clone, "secrets")
	for name, body := range map[string]string{".gitignore": ".env\nnode_modules/\n", ".env": "KEY=1\n", "node_modules/x.js": "x\n"} {
		p := filepath.Join(wt, name)
		if err := os.MkdirAll(filepath.Dir(p), 0o755); err != nil {
			t.Fatal(err)
		}
		if err := os.WriteFile(p, []byte(body), 0o644); err != nil {
			t.Fatal(err)
		}
	}
	gitT(t, wt, "add", ".gitignore")
	gitT(t, wt, "commit", "-q", "-m", "ignore")
	gitT(t, wt, "push", "-q", "-u", "origin", "HEAD")

	c := &sequenceCaller{replies: map[string][]string{
		"notice.post":       {`{"notice":{"id":"n1"}}`},
		"notice.waitAction": {`{"answer":{"choices":["keep"]}}`},
		"action.result":     {`{"runId":"r1","run":{}}`},
	}}
	h, _, _ := newAgentHereT(t, c, map[string]string{"BEAGLE_ACTION_PATH": wt})
	if code := h.removeWorktree(""); code != 0 {
		t.Fatalf("keep exits %d", code)
	}
	posts := callsOf(c.calls, "notice.post")
	if len(posts) != 1 {
		t.Fatalf("an ignored .env is the user's: asked %d times", len(posts))
	}
	text := posts[0].Params["title"].(string) + "\n" + posts[0].Params["body"].(string)
	if !strings.Contains(text, "1 ignored file (.env)") {
		t.Fatalf("the question does not name the ignored file (node_modules is not counted):\n%s", text)
	}
	if _, err := os.Stat(filepath.Join(wt, ".env")); err != nil {
		t.Fatal("Keep it removed something")
	}
}

// ---- whose the worktree is (worktree.go) --------------------------------------------------------------------

func TestAgentHereNewPutsTheWorktreeOnRecordBeforeItMakesIt(t *testing.T) {
	root, clone := newClone(t, "app")
	wt := filepath.Join(root, "src", "app-wt", "one")
	start := formAnswer("start", map[string]any{"branch": "agent/one", "base": "origin/main", "agent": "claude", "open": "A tile beside me", "prompt": ""})
	c := &fakeCaller{answers: map[string][]string{
		"surface.post":      {`{}`},
		"surface.waitEvent": {noEvents, start, noEvents, formAnswer("cancel", nil)},
		"lifetime.record":   {"ERR:The record could not be written, so nothing may be made"},
	}}
	h, _, _ := newAgentHereT(t, c, map[string]string{"BEAGLE_ACTION_PATH": clone})
	h.newAgent("", "")
	if _, err := os.Lstat(wt); !os.IsNotExist(err) || branchExists(t, clone, "agent/one") {
		t.Fatal("made, though it is on nobody's record")
	}
	sent := c.last("lifetime.record")
	if sent["path"] != wt || sent["branch"] != "agent/one" || sent["repository"] != clone {
		t.Fatalf("sent %v", sent)
	}

	// A session server from before the records keeps none, and the worktree is made as ever.
	older := &fakeCaller{answers: map[string][]string{"surface.post": {`{}`}, "surface.waitEvent": {noEvents, start}, "action.result": {`{"runId":"r1","run":{}}`}}}
	h, _, errOut := newAgentHereT(t, olderCaller{older}, map[string]string{"BEAGLE_ACTION_PATH": clone})
	h.newAgent("", "")
	if !branchExists(t, clone, "agent/one") {
		t.Fatalf("an older session server stopped it: %s", errOut)
	}
}

func TestAgentHereRemoveAsksWhenSomethingStillNeedsTheWorktree(t *testing.T) {
	root, clone := newClone(t, "app")
	wt := addWorktree(t, root, clone, "used")
	needed := `{"path":"x","exists":true,"record":null,"neededBy":[{"kind":"terminal","name":"t-other"},{"kind":"terminal","name":"t-own"}]}`
	c := &fakeCaller{answers: map[string][]string{
		"lifetime.show":     {needed},
		"notice.post":       {`{"notice":{"id":"n1"}}`},
		"notice.waitAction": {`{"answer":{"choices":["keep"]}}`},
		"action.result":     {`{"runId":"r1","run":{}}`},
	}}
	h, _, _ := newAgentHereT(t, c, map[string]string{"BEAGLE_ACTION_PATH": wt, "BEAGLE_PROCESS_ID": "t-own"})
	h.removeWorktree("")
	body, _ := c.last("notice.post")["body"].(string)
	if !strings.Contains(body, "t-other") || strings.Contains(body, "t-own") {
		t.Fatalf("question %q", body)
	}
	if _, err := os.Stat(wt); err != nil {
		t.Fatal("Keep it removed the worktree")
	}
	// Nothing but the command's own terminal is in it: no question, and its record goes with it.
	c = &fakeCaller{answers: map[string][]string{
		"lifetime.show": {`{"path":"x","exists":true,"record":null,"neededBy":[{"kind":"terminal","name":"t-own"}]}`},
		"action.result": {`{"runId":"r1","run":{}}`},
	}}
	h, _, _ = newAgentHereT(t, c, map[string]string{"BEAGLE_ACTION_PATH": wt, "BEAGLE_PROCESS_ID": "t-own"})
	h.removeWorktree("")
	if _, err := os.Stat(wt); !os.IsNotExist(err) || c.last("lifetime.forget")["path"] != wt || c.last("notice.post") != nil {
		t.Fatalf("there %v, calls %v", err == nil, c.calls)
	}
}
