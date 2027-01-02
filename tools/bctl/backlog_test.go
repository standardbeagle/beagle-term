package main

import (
	"bytes"
	"encoding/json"
	"errors"
	"fmt"
	"os"
	"strings"
	"sync"
	"testing"
	"time"
)

func backlogTestEnv(stdin string, tty bool, files map[string]string) backlogEnv {
	return backlogEnv{
		stdin:    func() (string, error) { return stdin, nil },
		stdinTTY: func() bool { return tty },
		readFile: func(p string) ([]byte, error) {
			if s, ok := files[p]; ok {
				return []byte(s), nil
			}
			return nil, errors.New("no such file " + p)
		},
		getwd: func() (string, error) { return "/work/proj/sub", nil },
	}
}

func runBacklogTest(t *testing.T, c *fakeCaller, env backlogEnv, args ...string) (int, string, string) {
	t.Helper()
	var out, errOut bytes.Buffer
	code := runBacklog(c, args[0], args[1:], env, &out, &errOut)
	return code, out.String(), errOut.String()
}

const addedItem = `{"item":{"id":"bl_0123456789","project":"origin:github.com/x/y","projectName":"y","state":"queued","priority":"normal","waitingFor":"behind","waitingText":"2 items are ahead of it"}}`

func TestBacklogAdd_PromptAfterDashesAndTheCallersCwdWhenNoProject(t *testing.T) {
	c := &fakeCaller{answers: map[string][]string{"backlog.add": {addedItem}}}
	code, out, errOut := runBacklogTest(t, c, backlogTestEnv("", true, nil), "add", "--", "fix", "the", "--title", "bug")
	if code != 0 || out != "bl_0123456789\n" || !strings.Contains(errOut, "2 items are ahead of it") {
		t.Fatalf("exit %d out %q err %q", code, out, errOut)
	}
	p := c.last("backlog.add")
	// Everything after -- is the prompt, flags included.
	if p["prompt"] != "fix the --title bug" || p["cwd"] != "/work/proj/sub" || p["project"] != nil || p["title"] != nil {
		t.Fatalf("params %v", p)
	}
	src, _ := p["source"].(map[string]any)
	if src["kind"] != "bctl" || src["ref"] != nil || src["url"] != nil {
		t.Fatalf("default source %v", p["source"])
	}
	if p["estimate"] != nil || p["agent"] != nil || p["model"] != nil || p["effort"] != nil || p["priority"] != nil {
		t.Fatalf("unset options were sent: %v", p)
	}
}

func TestBacklogAdd_SendsEveryOption(t *testing.T) {
	c := &fakeCaller{answers: map[string][]string{"backlog.add": {strings.Replace(addedItem, `"state"`, `"baseBranch":"develop","proof":"video=never","state"`, 1)}}}
	code, _, errOut := runBacklogTest(t, c, backlogTestEnv("", true, nil), "add", "--project", "web", "--agent", "agy",
		"--model", "gemini-helium-high", "--effort", "low", "--title", "Fix it", "--cwd", "/abs/dir", "--branch", "develop", "--proof", "video=never", "--priority", "urgent", "--desktop", "Work", "--cores", "2", "--mem", "4096",
		"--source", "github:owner/repo#12:extra", "--url", "https://example.test/12", "--", "do", "it")
	if code != 0 {
		t.Fatalf("exit %d err %q", code, errOut)
	}
	p := c.last("backlog.add")
	if p["project"] != "web" || p["agent"] != "agy" || p["model"] != "gemini-helium-high" || p["effort"] != "low" || p["title"] != "Fix it" || p["cwd"] != "/abs/dir" || p["baseBranch"] != "develop" ||
		p["priority"] != "urgent" || p["proof"] != "video=never" || p["desktop"] != "Work" || p["prompt"] != "do it" {
		t.Fatalf("params %v", p)
	}
	est, _ := p["estimate"].(map[string]any)
	if est["cores"] != 2.0 || est["memMb"] != 4096.0 {
		t.Fatalf("estimate %v", p["estimate"])
	}
	src, _ := p["source"].(map[string]any)
	if src["kind"] != "github" || src["ref"] != "owner/repo#12:extra" || src["url"] != "https://example.test/12" {
		t.Fatalf("source %v", p["source"])
	}
}

func TestBacklogAdd_AHostThatIgnoresTheBranchKeepsNoItem(t *testing.T) {
	c := &fakeCaller{answers: map[string][]string{"backlog.add": {addedItem}, "backlog.remove": {addedItem}}}
	code, _, errOut := runBacklogTest(t, c, backlogTestEnv("", true, nil), "add", "--branch", "develop", "--", "x")
	if code == 0 || !strings.Contains(errOut, "too old") || !strings.Contains(errOut, "nothing was queued") {
		t.Fatalf("exit %d %q", code, errOut)
	}
	if p := c.last("backlog.remove"); p["id"] != "bl_0123456789" {
		t.Fatalf("removed %v", p)
	}
}

func TestBacklogAdd_SettlesBranchesNeedsNoPrompt(t *testing.T) {
	for _, args := range [][]string{{"add", "--settles-branches"}, {"add", "--settles-branches", "--", "only", "the", "fixes"}} {
		c := &fakeCaller{answers: map[string][]string{"backlog.add": {addedItem}}}
		if code, _, e := runBacklogTest(t, c, backlogTestEnv("", true, nil), args...); code != 0 {
			t.Fatalf("exit %d %q", code, e)
		}
		if p := c.last("backlog.add"); p["settlesBranches"] != true || p["cwd"] != "/work/proj/sub" || p["prompt"] != strings.Join(args[min(3, len(args)):], " ") {
			t.Fatalf("params %v", p)
		}
	}
}

func TestBacklogAdd_WithAProjectSendsNoCwdUnlessNamed(t *testing.T) {
	c := &fakeCaller{answers: map[string][]string{"backlog.add": {addedItem}}}
	if code, _, e := runBacklogTest(t, c, backlogTestEnv("", true, nil), "add", "--project", "web", "--", "x"); code != 0 {
		t.Fatalf("exit %d %q", code, e)
	}
	if p := c.last("backlog.add"); p["cwd"] != nil || p["project"] != "web" {
		t.Fatalf("params %v", p)
	}
}

func TestBacklogAdd_PromptFromFileOrStdin(t *testing.T) {
	c := &fakeCaller{answers: map[string][]string{"backlog.add": {addedItem, addedItem, addedItem}}}
	env := backlogTestEnv("from stdin\n", false, map[string]string{"task.md": "# Task\nfrom file\n"})
	if code, _, e := runBacklogTest(t, c, env, "add", "--prompt-file", "task.md"); code != 0 {
		t.Fatalf("exit %d %q", code, e)
	}
	if p := c.last("backlog.add"); p["prompt"] != "# Task\nfrom file" {
		t.Fatalf("file prompt %q", p["prompt"])
	}
	if code, _, e := runBacklogTest(t, c, env, "add"); code != 0 {
		t.Fatalf("exit %d %q", code, e)
	}
	if p := c.last("backlog.add"); p["prompt"] != "from stdin" {
		t.Fatalf("stdin prompt %q", p["prompt"])
	}
	// --prompt-file - reads stdin even from a terminal: the user asked for it.
	if code, _, e := runBacklogTest(t, c, backlogTestEnv("typed", true, nil), "add", "--prompt-file", "-"); code != 0 {
		t.Fatalf("exit %d %q", code, e)
	}
	if p := c.last("backlog.add"); p["prompt"] != "typed" {
		t.Fatalf("stdin prompt %q", p["prompt"])
	}
}

func TestBacklogAdd_RefusesBadInputUnsent(t *testing.T) {
	long := strings.Repeat("é", backlogMaxPrompt+1)
	cases := []struct {
		name  string
		env   backlogEnv
		args  []string
		error string
	}{
		{"no prompt on a terminal", backlogTestEnv("", true, nil), []string{"add"}, "no prompt"},
		{"empty prompt", backlogTestEnv("  \n", false, nil), []string{"add"}, "empty"},
		{"too long", backlogTestEnv("", true, nil), []string{"add", "--", long}, "at most 16000"},
		{"too long file", backlogTestEnv("", true, map[string]string{"f": long}), []string{"add", "--prompt-file", "f"}, "at most 16000"},
		{"both sources", backlogTestEnv("", true, map[string]string{"f": "x"}), []string{"add", "--prompt-file", "f", "--", "y"}, "not both"},
		{"stray word", backlogTestEnv("", true, nil), []string{"add", "fix", "it"}, "after --"},
		{"bad agent", backlogTestEnv("", true, nil), []string{"add", "--agent", "gpt", "--", "x"}, "agent"},
		{"bad priority", backlogTestEnv("", true, nil), []string{"add", "--priority", "asap", "--", "x"}, "priority"},
		{"bad cores", backlogTestEnv("", true, nil), []string{"add", "--cores", "0", "--", "x"}, "--cores"},
		{"bad mem", backlogTestEnv("", true, nil), []string{"add", "--mem", "lots", "--", "x"}, "--mem"},
		{"bad source", backlogTestEnv("", true, nil), []string{"add", "--source", "has space:x", "--", "x"}, "--source"},
		{"empty source kind", backlogTestEnv("", true, nil), []string{"add", "--source", ":ref", "--", "x"}, "--source"},
		{"long title", backlogTestEnv("", true, nil), []string{"add", "--title", strings.Repeat("t", 121), "--", "x"}, "title"},
	}
	for _, tc := range cases {
		c := &fakeCaller{}
		code, _, errOut := runBacklogTest(t, c, tc.env, tc.args...)
		if code == 0 || !strings.Contains(errOut, tc.error) {
			t.Errorf("%s: exit %d err %q", tc.name, code, errOut)
		}
		if len(c.calls) != 0 {
			t.Errorf("%s: sent %v", tc.name, c.calls)
		}
	}
}

func TestParseBacklogSource(t *testing.T) {
	for in, want := range map[string]backlogSource{
		"github:o/r#1":   {Kind: "github", Ref: "o/r#1"},
		"jira:ABC-1:sub": {Kind: "jira", Ref: "ABC-1:sub"},
		"manual":         {Kind: "manual"},
	} {
		got, err := parseBacklogSource(in)
		if err != nil || got.Kind != want.Kind || got.Ref != want.Ref || got.URL != nil {
			t.Errorf("%q: %+v %v", in, got, err)
		}
	}
	for _, bad := range []string{"", ":x", strings.Repeat("k", 33) + ":x", "a b:c"} {
		if _, err := parseBacklogSource(bad); err == nil {
			t.Errorf("%q must be refused", bad)
		}
	}
}

func TestBacklogVerbsSendTheirParams(t *testing.T) {
	item := `{"item":{"id":"bl_a","state":"queued","priority":"high"}}`
	cases := []struct {
		args   []string
		method string
		want   map[string]any
	}{
		{[]string{"remove", "bl_a"}, "backlog.remove", map[string]any{"id": "bl_a"}},
		{[]string{"retry", "bl_a"}, "backlog.retry", map[string]any{"id": "bl_a"}},
		{[]string{"move", "bl_a", "--before", "bl_b"}, "backlog.reorder", map[string]any{"id": "bl_a", "beforeId": "bl_b"}},
		{[]string{"move", "--top", "bl_a"}, "backlog.reorder", map[string]any{"id": "bl_a", "position": "top"}},
		{[]string{"move", "bl_a", "--top", "--priority", "medium"}, "backlog.reorder", map[string]any{"id": "bl_a", "position": "top", "priority": "normal"}},
		{[]string{"move", "bl_a", "--bottom"}, "backlog.reorder", map[string]any{"id": "bl_a", "position": "bottom"}},
		{[]string{"pause"}, "backlog.pause", map[string]any{}},
		{[]string{"pause", "--project", "web"}, "backlog.pause", map[string]any{"project": "web"}},
		{[]string{"resume"}, "backlog.resume", map[string]any{}},
		{[]string{"resume", "--project", "web"}, "backlog.resume", map[string]any{"project": "web"}},
		{[]string{"limit", "3"}, "backlog.limit", map[string]any{"most": 3}},
		{[]string{"clear"}, "backlog.clear", map[string]any{}},
		{[]string{"clear", "--project", "web"}, "backlog.clear", map[string]any{"project": "web"}},
		{[]string{"list"}, "backlog.list", map[string]any{}},
		{[]string{"list", "--project", "web", "--all"}, "backlog.list", map[string]any{"project": "web"}},
	}
	for _, tc := range cases {
		c := &fakeCaller{answers: map[string][]string{
			"backlog.remove": {`{"id":"bl_a","removed":true}`}, "backlog.retry": {item}, "backlog.reorder": {item},
			"backlog.pause": {`{"paused":{"global":true,"projects":[]}}`}, "backlog.resume": {`{"paused":{"global":false,"projects":[]}}`},
			"backlog.list":  {`{"items":[],"paused":{"global":false,"projects":[]},"maxRunning":2,"running":0}`},
			"backlog.clear": {`{"removed":2}`}, "backlog.limit": {`{"maxRunning":3}`},
		}}
		code, _, errOut := runBacklogTest(t, c, backlogTestEnv("", true, nil), tc.args...)
		if code != 0 {
			t.Errorf("%v: exit %d err %q", tc.args, code, errOut)
			continue
		}
		got := c.last(tc.method)
		gb, _ := json.Marshal(got)
		wb, _ := json.Marshal(tc.want)
		if len(c.calls) != 1 || string(gb) != string(wb) {
			t.Errorf("%v: sent %s %s, want %s %s", tc.args, c.calls[0].method, gb, tc.method, wb)
		}
	}
}

func TestBacklogVerbsRefuseBadUsageUnsent(t *testing.T) {
	for _, args := range [][]string{
		{"remove"}, {"remove", "a", "b"}, {"retry", "--x"}, {"move", "bl_a"}, {"move", "bl_a", "--top", "--bottom"},
		{"move", "--top"}, {"pause", "extra"}, {"clear", "extra"}, {"list", "extra"}, {"remove", "--", "bl_a"}, {"frobnicate"},
	} {
		c := &fakeCaller{}
		if code, _, _ := runBacklogTest(t, c, backlogTestEnv("", true, nil), args...); code == 0 || len(c.calls) != 0 {
			t.Errorf("%v: exit %d calls %v", args, code, c.calls)
		}
	}
}

func TestBacklogRefusalsSayTheReason(t *testing.T) {
	c := &fakeCaller{answers: map[string][]string{
		"backlog.add":    {`ERR:project is ambiguous|{"reason":"ambiguous-project","candidates":[{"key":"k1","name":"web"},{"key":"k2","name":"web"}]}`},
		"backlog.remove": {`ERR:no such item|{"reason":"not-found"}`},
	}}
	code, _, errOut := runBacklogTest(t, c, backlogTestEnv("", true, nil), "add", "--project", "web", "--", "x")
	if code != 1 || !strings.Contains(errOut, "web (k1), web (k2)") || !strings.Contains(errOut, "--project") {
		t.Fatalf("exit %d err %q", code, errOut)
	}
	code, _, errOut = runBacklogTest(t, c, backlogTestEnv("", true, nil), "remove", "bl_x")
	if code != exitNotFound || !strings.Contains(errOut, "no such item") {
		t.Fatalf("exit %d err %q", code, errOut)
	}
}

const backlogListReplyJSON = `{"items":[
 {"id":"bl_1","project":"k-web","projectName":"web","title":"Fix login","priority":"urgent","state":"running","activity":"needs-input","processId":"p-7"},
 {"id":"bl_2","project":"k-web","projectName":"web","title":"Upgrade the SDK","priority":"normal","state":"queued","waitingFor":"running-cap","waitingText":"2 of 2 agents are running","reason":"spawn-failed: no claude"},
 {"id":"bl_3","project":"k-api","projectName":"api","title":"Old work","priority":"low","state":"finished","processId":"p-2","exitCode":0},
 {"id":"bl_4","project":"k-api","projectName":"api","title":"Broken","priority":"high","state":"failed","reason":"no-folder"}
],"paused":{"global":true,"projects":["k-api"]},"maxRunning":2,"running":2,"capacity":{"provider":"local","state":"ok","text":"6 of 16 cores free"},"daemonInstanceId":"d","persistent":true}`

func TestBacklogListPrintsAGroupedTable_HidingFinished(t *testing.T) {
	c := &fakeCaller{answers: map[string][]string{"backlog.list": {backlogListReplyJSON}}}
	code, out, errOut := runBacklogTest(t, c, backlogTestEnv("", true, nil), "list")
	if code != 0 {
		t.Fatalf("exit %d err %q", code, errOut)
	}
	lines := strings.Split(out, "\n")
	if !strings.HasPrefix(lines[0], "PAUSED  running 2/2") || !strings.Contains(lines[0], "capacity: 6 of 16 cores free") {
		t.Fatalf("header %q", lines[0])
	}
	for _, want := range []string{"web  (k-web)", "api  (k-api)  PAUSED", "running/needs-input", "p-7",
		"2 of 2 agents are running; spawn-failed: no claude", "no-folder", "bl_2", "bl_4"} {
		if !strings.Contains(out, want) {
			t.Errorf("missing %q in\n%s", want, out)
		}
	}
	if strings.Contains(out, "bl_3") || strings.Contains(out, "Old work") {
		t.Errorf("a finished item is listed without --all:\n%s", out)
	}
	if strings.Index(out, "web  (k-web)") > strings.Index(out, "api  (k-api)") {
		t.Errorf("projects are not in the daemon's order:\n%s", out)
	}

	c = &fakeCaller{answers: map[string][]string{"backlog.list": {backlogListReplyJSON}}}
	_, out, _ = runBacklogTest(t, c, backlogTestEnv("", true, nil), "list", "--all")
	if !strings.Contains(out, "bl_3") || !strings.Contains(out, "exit 0") {
		t.Errorf("--all must list finished items:\n%s", out)
	}
}

func TestBacklogListNamesAnIdleAgentsSlot(t *testing.T) {
	c := &fakeCaller{answers: map[string][]string{"backlog.list": {`{"items":[
 {"id":"bl_1","project":"k","title":"Merged","state":"running","activity":"ready","slot":{"held":false,"idleSince":"2026-12-21T14:05:00Z","text":"finished, waiting for you"}},
 {"id":"bl_2","project":"k","title":"Hm","state":"running","activity":"ready","slot":{"held":true,"idleSince":"2026-12-21T14:05:00Z","text":"idle, keeps its slot: only its screen says that its turn is over"}},
 {"id":"bl_3","project":"k","title":"New","state":"running","activity":"ready","slot":{"held":true,"idleSince":"2026-12-21T14:05:00Z","text":null}}
],"paused":{"global":false,"projects":[]},"maxRunning":2,"running":2,"finishedWaiting":1}`}}}
	_, out, _ := runBacklogTest(t, c, backlogTestEnv("", true, nil), "list")
	at := userFormats().clock(time.Date(2026, 12, 21, 14, 5, 0, 0, time.UTC), time.Now())
	for _, want := range []string{"running 2/2, 1 finished and waiting for you", at + ": finished, waiting for you",
		at + ": idle, keeps its slot: only its screen says that its turn is over"} {
		if !strings.Contains(out, want) {
			t.Errorf("missing %q in\n%s", want, out)
		}
	}
}

func TestBacklogListSaysThatAnAgentHasNotBegun(t *testing.T) {
	c := &fakeCaller{answers: map[string][]string{"backlog.list": {`{"items":[
 {"id":"bl_1","project":"k","title":"New","state":"running","activity":"needs-input","slot":{"held":true,"idleSince":"2026-12-21T14:05:00Z","text":"idle, keeps its slot: x"},"notBegun":{"since":"2026-12-21T14:05:00Z","text":"it stands at its first-run page"}},
 {"id":"bl_2","project":"k","title":"Old","state":"running","activity":"working","notBegun":null}
],"paused":{"global":false,"projects":[]},"maxRunning":2,"running":2}`}}}
	_, out, _ := runBacklogTest(t, c, backlogTestEnv("", true, nil), "list")
	for _, want := range []string{"not begun ", "it stands at its first-run page", "running/working"} {
		if !strings.Contains(out, want) {
			t.Errorf("missing %q in\n%s", want, out)
		}
	}
	if strings.Contains(out, "running/needs-input") || strings.Contains(out, "keeps its slot") {
		t.Errorf("it is still said to run in\n%s", out)
	}
}

func TestBacklogListSaysThatNoLimitIsSet(t *testing.T) {
	c := &fakeCaller{answers: map[string][]string{"backlog.list": {`{"items":[],"paused":{"global":false,"projects":[]},"maxRunning":16,"limitSet":false,"running":3}`}}}
	_, out, _ := runBacklogTest(t, c, backlogTestEnv("", true, nil), "list")
	if !strings.Contains(out, "running 3, no limit set") {
		t.Errorf("no word of the open limit in\n%s", out)
	}
}

func TestBacklogListJSONKeepsTheReplyButHidesFinished(t *testing.T) {
	c := &fakeCaller{answers: map[string][]string{"backlog.list": {backlogListReplyJSON, backlogListReplyJSON}}}
	_, out, _ := runBacklogTest(t, c, backlogTestEnv("", true, nil), "list", "--json")
	var r map[string]any
	if err := json.Unmarshal([]byte(out), &r); err != nil {
		t.Fatalf("%v: %q", err, out)
	}
	if items := r["items"].([]any); len(items) != 3 || r["maxRunning"] != 2.0 || r["persistent"] != true {
		t.Fatalf("reply %v", r)
	}
	_, out, _ = runBacklogTest(t, c, backlogTestEnv("", true, nil), "list", "--all", "--json")
	_ = json.Unmarshal([]byte(out), &r)
	if items := r["items"].([]any); len(items) != 4 {
		t.Fatalf("--all --json items %v", items)
	}
}

func TestBacklogListEmpty(t *testing.T) {
	c := &fakeCaller{answers: map[string][]string{"backlog.list": {`{"items":[],"paused":{"global":false,"projects":[]},"maxRunning":3,"running":0}`}}}
	_, out, _ := runBacklogTest(t, c, backlogTestEnv("", true, nil), "list")
	if out != "running 0/3\n(the backlog is empty)\n" {
		t.Fatalf("%q", out)
	}
}

func TestPausedText(t *testing.T) {
	if s := pausedText(backlogPaused{Global: true}); !strings.Contains(s, "everything") {
		t.Error(s)
	}
	if s := pausedText(backlogPaused{Projects: []string{"a", "b"}}); s != "paused projects: a, b" {
		t.Error(s)
	}
	if s := pausedText(backlogPaused{}); !strings.HasPrefix(s, "not paused") {
		t.Error(s)
	}
}

func TestBacklogMethodsCarryTheCallerToken(t *testing.T) {
	for _, m := range []string{"backlog.add", "backlog.list", "backlog.remove"} {
		if !wantsCallerToken(m) {
			t.Errorf("%s does not send callerToken", m)
		}
	}
}

// ---- MCP --------------------------------------------------------------------------------------------

func backlogDaemon(t *testing.T) (string, func() []map[string]any) {
	t.Helper()
	var mu sync.Mutex
	var seen []map[string]any
	sock := serveMany(t, func(req map[string]any) []string {
		method, _ := req["method"].(string)
		params, _ := req["params"].(map[string]any)
		mu.Lock()
		seen = append(seen, map[string]any{"method": method, "params": params})
		mu.Unlock()
		id, _ := json.Marshal(req["id"])
		switch method {
		case "backlog.add":
			if params["project"] == "dup" {
				return []string{`{"jsonrpc":"2.0","id":` + string(id) + `,"error":{"code":-32602,"message":"project is ambiguous","data":{"reason":"ambiguous-project","candidates":[{"key":"k1","name":"dup"}]}}}`}
			}
			return reply(req, addedItem)
		case "backlog.list":
			// One frame per line: the fake daemon's reply must not carry the constant's newlines.
			return reply(req, strings.ReplaceAll(backlogListReplyJSON, "\n", ""))
		case "backlog.remove":
			return reply(req, `{"id":"bl_a","removed":true}`)
		case "backlog.reorder", "backlog.retry":
			return reply(req, `{"item":{"id":"bl_a"}}`)
		case "backlog.pause", "backlog.resume":
			return reply(req, `{"paused":{"global":false,"projects":["web"]}}`)
		case "backlog.clear":
			return reply(req, `{"removed":1}`)
		case "backlog.sources":
			return reply(req, strings.ReplaceAll(sourcesReplyJSON, "\n", ""))
		case "backlog.addSource":
			return reply(req, `{"source":{"id":"src_9"}}`)
		case "backlog.updateSource":
			return reply(req, `{"source":{"id":"src_9"}}`)
		case "backlog.removeSource":
			return reply(req, `{"id":"src_9","removed":true,"dropped":0}`)
		}
		return []string{`{"jsonrpc":"2.0","id":` + string(id) + `,"error":{"code":-32601,"message":"Method not found"}}`}
	})
	return sock, func() []map[string]any {
		mu.Lock()
		defer mu.Unlock()
		return append([]map[string]any(nil), seen...)
	}
}

func TestBacklogToolsAreListedWithSchemas(t *testing.T) {
	tools := map[string]mcpTool{}
	for _, tool := range mcpTools() {
		tools[tool.Name] = tool
	}
	required := map[string][]string{
		"backlog_add": {"prompt"}, "backlog_assign": {"id"}, "backlog_list": nil, "backlog_remove": {"id"}, "backlog_reorder": {"id"}, "backlog_plan": nil,
		"backlog_limit": {"most"}, "backlog_pause": nil, "backlog_resume": nil, "backlog_retry": {"id"}, "backlog_clear": nil,
		"backlog_source_list": nil, "backlog_source_add": {"kind"}, "backlog_source_update": {"id"}, "backlog_source_remove": {"id"},
	}
	for name, req := range required {
		tool, ok := tools[name]
		if !ok {
			t.Errorf("missing tool %s", name)
			continue
		}
		if tool.Description == "" || tool.InputSchema["type"] != "object" {
			t.Errorf("%s: %+v", name, tool)
		}
		got, _ := tool.InputSchema["required"].([]string)
		if strings.Join(got, ",") != strings.Join(req, ",") {
			t.Errorf("%s required %v, want %v", name, got, req)
		}
	}
	props := tools["backlog_add"].InputSchema["properties"].(map[string]any)
	for _, k := range []string{"prompt", "project", "cwd", "branch", "proof", "agent", "model", "effort", "title", "priority", "desktop", "settles_branches", "estimate", "source", "host"} {
		if _, ok := props[k]; !ok {
			t.Errorf("backlog_add has no %s", k)
		}
	}
	if tools["backlog_list"].Annotations["readOnlyHint"] != true || tools["backlog_remove"].Annotations["destructiveHint"] != true {
		t.Error("annotations")
	}
}

func TestBacklogAssign(t *testing.T) {
	for _, tc := range []struct {
		args         []string
		update, take bool
		want         map[string]any
	}{
		{[]string{"assign", "bl_1", "--agent", "agy", "--model", "gemini-helium-high"}, true, false, map[string]any{"id": "bl_1", "agent": "agy", "model": "gemini-helium-high"}},
		{[]string{"assign", "bl_1", "--agent", "any"}, true, false, map[string]any{"id": "bl_1", "agent": nil}},
		{[]string{"assign", "bl_1", "--effort", "default", "--here"}, true, true, map[string]any{"id": "bl_1", "effort": nil}},
		{[]string{"assign", "bl_1", "--here"}, false, true, nil},
	} {
		item := map[string]any{"state": "entered", "priority": "normal"}
		for k, v := range tc.want {
			item[k] = v
		}
		item["id"] = "bl_1"
		b, _ := json.Marshal(map[string]any{"item": item})
		c := &fakeCaller{answers: map[string][]string{"backlog.update": {string(b)}, "backlog.takeHere": {string(b)}}}
		code, out, errOut := runBacklogTest(t, c, backlogTestEnv("", true, nil), tc.args...)
		if code != 0 || out != "bl_1\n" {
			t.Fatalf("%v: exit %d out %q err %q", tc.args, code, out, errOut)
		}
		if got := c.last("backlog.update"); (got != nil) != tc.update || tc.update && fmt.Sprint(got) != fmt.Sprint(tc.want) {
			t.Errorf("%v: update %v, want %v", tc.args, got, tc.want)
		}
		if got := c.last("backlog.takeHere"); (got != nil) != tc.take {
			t.Errorf("%v: takeHere %v", tc.args, got)
		}
	}
	for _, args := range [][]string{{"assign", "bl_1"}, {"assign", "--here"}, {"assign", "bl_1", "--agent", "gpt"}} {
		c := &fakeCaller{}
		if code, _, _ := runBacklogTest(t, c, backlogTestEnv("", true, nil), args...); code == 0 {
			t.Errorf("%v was taken", args)
		}
	}
}

func TestBacklogAssignSaysWhenAnOlderDaemonChangedNothing(t *testing.T) {
	for _, agent := range []string{"agy", "any"} {
		c := &fakeCaller{answers: map[string][]string{"backlog.update": {`{"item":{"id":"bl_1","state":"entered","priority":"normal","agent":"claude"}}`}}}
		code, out, errOut := runBacklogTest(t, c, backlogTestEnv("", true, nil), "assign", "bl_1", "--agent", agent, "--here")
		if code == 0 || out != "" || !strings.Contains(errOut, "too old") || c.last("backlog.takeHere") != nil {
			t.Errorf("%s: exit %d out %q err %q", agent, code, out, errOut)
		}
	}
}

func TestBacklogListSaysWhichItemsHaveNoAgent(t *testing.T) {
	c := &fakeCaller{answers: map[string][]string{"backlog.list": {`{"items":[{"id":"bl_1","project":"k","title":"T","state":"entered","agent":null,"unassignedHost":true,
 "priority":"normal","planning":{"why":{"code":"no-host","text":"Waits for a host"}}}],"paused":{},"maxRunning":2}`}}}
	_, out, _ := runBacklogTest(t, c, backlogTestEnv("", true, nil), "list")
	if !strings.Contains(out, "any agent") || !strings.Contains(out, "Waits for a host") {
		t.Fatalf("%q", out)
	}
}

func TestBacklogAddToolMapsItsArguments(t *testing.T) {
	sock, calls := backlogDaemon(t)
	r := runMCP(t, sock, call(1, "backlog_add",
		`{"prompt":"fix it","agent":"agy","model":"gemini-4-neon-high","priority":"high","title":"Fix","desktop":"Work","cwd":"/abs",`+
			`"estimate":{"cores":2,"mem_mb":2048},"source":{"kind":"github","ref":"o/r#1","url":"https://x.test"}}`),
		call(2, "backlog_add", `{"prompt":"plain"}`),
		call(3, "backlog_add", `{"prompt":"x","project":"dup"}`),
		call(4, "backlog_add", `{"prompt":"x","priority":"asap"}`),
		call(5, "backlog_add", `{"prompt":"","settles_branches":true}`))
	if text, isErr := toolText(t, r["1"]); isErr || !strings.Contains(text, "bl_0123456789") {
		t.Fatalf("%q", text)
	}
	var adds []map[string]any
	for _, c := range calls() {
		if c["method"] == "backlog.add" {
			adds = append(adds, c["params"].(map[string]any))
		}
	}
	if len(adds) != 4 {
		t.Fatalf("adds %v (a bad priority must not be sent)", adds)
	}
	var full, plain, all map[string]any
	for _, p := range adds {
		switch p["prompt"] {
		case "fix it":
			full = p
		case "plain":
			plain = p
		case "":
			all = p
		}
	}
	if all["settlesBranches"] != true || plain["settlesBranches"] != nil {
		t.Fatalf("settles branches: %v, plain %v", all, plain)
	}
	est, _ := full["estimate"].(map[string]any)
	src, _ := full["source"].(map[string]any)
	if full["agent"] != "agy" || full["model"] != "gemini-4-neon-high" || full["priority"] != "high" || full["title"] != "Fix" || full["desktop"] != "Work" ||
		full["cwd"] != "/abs" || est["cores"] != 2.0 || est["memMb"] != 2048.0 ||
		src["kind"] != "github" || src["ref"] != "o/r#1" || src["url"] != "https://x.test" {
		t.Fatalf("params %v", full)
	}
	wd, _ := os.Getwd()
	psrc, _ := plain["source"].(map[string]any)
	if plain["cwd"] != wd || psrc["kind"] != "mcp" {
		t.Fatalf("plain params %v", plain)
	}
	if text, isErr := toolText(t, r["3"]); !isErr || !strings.Contains(text, "dup (k1)") {
		t.Fatalf("ambiguous: %q", text)
	}
	if text, isErr := toolText(t, r["4"]); !isErr || !strings.Contains(text, "priority") {
		t.Fatalf("bad priority: %q", text)
	}
}

func TestBacklogToolsSendTheirParams(t *testing.T) {
	sock, calls := backlogDaemon(t)
	r := runMCP(t, sock,
		call(1, "backlog_list", `{}`),
		call(2, "backlog_list", `{"project":"web","all":true}`),
		call(3, "backlog_remove", `{"id":"bl_a"}`),
		call(4, "backlog_reorder", `{"id":"bl_a","before_id":"bl_b"}`),
		call(5, "backlog_reorder", `{"id":"bl_a","position":"top"}`),
		call(6, "backlog_pause", `{"project":"web"}`),
		call(7, "backlog_resume", `{}`),
		call(8, "backlog_retry", `{"id":"bl_a"}`),
		call(9, "backlog_reorder", `{"id":"bl_a"}`),
		call(0, "backlog_clear", `{"project":"web"}`))
	if text, _ := toolText(t, r["1"]); strings.Contains(text, "bl_3") || !strings.Contains(text, "bl_4") {
		t.Errorf("backlog_list must hide finished items: %q", text)
	}
	if text, _ := toolText(t, r["2"]); !strings.Contains(text, "bl_3") {
		t.Errorf("all=true must keep them: %q", text)
	}
	if _, isErr := toolText(t, r["9"]); !isErr {
		t.Error("reorder with neither before_id nor position must fail")
	}
	var got []string
	for _, c := range calls() {
		b, _ := json.Marshal(c["params"])
		got = append(got, c["method"].(string)+" "+string(b))
	}
	joined := strings.Join(got, "\n")
	for _, want := range []string{
		`backlog.list {}`, `backlog.list {"project":"web"}`, `backlog.remove {"id":"bl_a"}`,
		`backlog.reorder {"beforeId":"bl_b","id":"bl_a"}`, `backlog.reorder {"id":"bl_a","position":"top"}`,
		`backlog.pause {"project":"web"}`, `backlog.resume {}`, `backlog.retry {"id":"bl_a"}`, `backlog.clear {"project":"web"}`,
	} {
		if !strings.Contains(joined, want) {
			t.Errorf("missing %s in\n%s", want, joined)
		}
	}
	if strings.Count(joined, "backlog.reorder") != 2 {
		t.Errorf("an invalid reorder was sent:\n%s", joined)
	}
}

const sourcesReplyJSON = `{"sources":[{"id":"src_1","kind":"worktrack","project":"k-web","projectName":"web",
 "settings":{"workspace":"alpha","tag":"agent"},"agent":"claude","status":{"lastPullAt":"2026-12-09T09:00:00Z","ready":3,"imported":4,"skipped":1,"queued":2,"running":1}},
 {"id":"src_2","kind":"worktrack","project":"k-api","projectName":"api","settings":{"workspace":"beta"},"agent":"agy","model":"gemini-helium-high",
 "rules":[{"tag":"neon","agent":"agy","model":"gemini-4-neon-high"},{"tag":"hard","agent":"claude","model":"opus","effort":"max"}],"skipPermissions":true,
 "status":{"lastPullAt":"2026-12-09T09:00:00Z","lastError":"worktrack could not be started"}}],
 "kinds":[{"kind":"worktrack","settings":[{"name":"workspace","required":true,"help":"the workspace"},{"name":"tag","required":false,"help":"tags"}]}],
 "agents":[{"agent":"claude","models":["opus"],"efforts":["low","max"],"effortInModel":false}]}`

func TestBacklogSourceAdd_SendsKindSettingsAndTheCallersProject(t *testing.T) {
	c := &fakeCaller{answers: map[string][]string{"backlog.addSource": {
		`{"source":{"id":"src_9","kind":"worktrack","projectName":"proj","settings":{"workspace":"alpha"}}}`,
		`{"source":{"id":"src_9"}}`}}}
	code, out, errOut := runBacklogTest(t, c, backlogTestEnv("", true, nil), "source", "add", "worktrack", "workspace=alpha", "tag=a,b", "web=https://x.test/?q=1")
	if code != 0 || strings.TrimSpace(out) != "src_9" || !strings.Contains(errOut, "importing from worktrack") {
		t.Fatalf("exit %d out %q err %q", code, out, errOut)
	}
	p := c.last("backlog.addSource")
	settings, _ := p["settings"].(map[string]any)
	if p["kind"] != "worktrack" || p["project"] != "/work/proj/sub" || p["agent"] != nil ||
		settings["workspace"] != "alpha" || settings["tag"] != "a,b" || settings["web"] != "https://x.test/?q=1" {
		t.Fatalf("params %v", p)
	}
	if code, _, e := runBacklogTest(t, c, backlogTestEnv("", true, nil), "source", "add", "worktrack", "--project", "web", "--agent", "agy", "workspace=b"); code != 0 {
		t.Fatalf("exit %d %q", code, e)
	}
	if p := c.last("backlog.addSource"); p["project"] != "web" || p["agent"] != "agy" {
		t.Fatalf("params %v", p)
	}
}

func TestBacklogSource_SendsTheModelAndTheRulesInOrder(t *testing.T) {
	c := &fakeCaller{answers: map[string][]string{"backlog.addSource": {`{"source":{"id":"src_9"}}`},
		"backlog.updateSource": {`{"source":{"id":"src_9","agent":"agy"}}`, `{"source":{"id":"src_9","agent":"agy"}}`}}}
	env := backlogTestEnv("", true, nil)
	params := func(method string, args ...string) string {
		t.Helper()
		if code, _, e := runBacklogTest(t, c, env, append([]string{"source"}, args...)...); code != 0 {
			t.Fatalf("%v: exit %d %q", args, code, e)
		}
		b, _ := json.Marshal(c.last(method))
		return string(b)
	}
	got := params("backlog.addSource", "add", "worktrack", "--project", "web", "--agent", "claude", "--model", "opus", "--effort", "high",
		"--rule", "neon=agy:gemini-4-neon-high", "--rule", "a=b=agy", "--rule", "quick=claude::low", "workspace=b")
	if want := `{"agent":"claude","effort":"high","kind":"worktrack","model":"opus","project":"web","rules":[{"agent":"agy","model":"gemini-4-neon-high","tag":"neon"},` +
		`{"agent":"agy","tag":"a=b"},{"agent":"claude","effort":"low","tag":"quick"}],"settings":{"workspace":"b"}}`; got != want {
		t.Fatalf("add sent\n%s, want\n%s", got, want)
	}
	got = params("backlog.updateSource", "set", "src_9", "--agent", "agy", "--model", "default", "--no-rules", "--ask-permissions")
	if want := `{"agent":"agy","id":"src_9","model":null,"rules":[],"skipPermissions":false}`; got != want {
		t.Fatalf("set sent %s, want %s", got, want)
	}
	// What is not named is not sent: the host keeps it.
	if got = params("backlog.updateSource", "set", "src_9", "--effort", "low"); got != `{"effort":"low","id":"src_9"}` {
		t.Fatalf("set sent %s", got)
	}
}

func TestBacklogShow_SaysTheModelAndTheHostsWordsOnPermissions(t *testing.T) {
	c := &fakeCaller{answers: map[string][]string{"backlog.list": {`{"items":[{"id":"bl_1","project":"k","title":"T","state":"queued","agent":"agy",
 "model":"gemini-helium-high","permissions":{"skipped":false,"text":"asks: no worktree could be made"}}]}`}}}
	if code, out, e := runBacklogTest(t, c, backlogTestEnv("", true, nil), "show", "bl_1"); code != 0 ||
		!strings.Contains(out, "Runs with: agy gemini-helium-high\nPermissions: asks: no worktree could be made\n") {
		t.Fatalf("exit %d %q\n%s", code, e, out)
	}
}

func TestBacklogSource_RefusesBadUsageUnsent(t *testing.T) {
	for _, args := range [][]string{
		{"source"},
		{"source", "add"},
		{"source", "add", "workspace=alpha"},
		{"source", "add", "has space"},
		{"source", "add", "worktrack", "notakv"},
		{"source", "add", "worktrack", "a=1", "a=2"},
		{"source", "add", "worktrack", "--agent", "gpt", "a=1"},
		{"source", "add", "worktrack", "a=" + strings.Repeat("x", 513)},
		{"source", "add", "worktrack", "--rule", "neon=gpt", "a=1"},
		{"source", "add", "worktrack", "--rule", "=agy", "a=1"},
		{"source", "add", "worktrack", "--rule", "agy", "a=1"},
		{"source", "add", "worktrack", "--rule", "t=agy:m:e:x", "a=1"},
		{"source", "set", "src_1"},
		{"source", "set", "--agent", "agy"},
		{"source", "set", "src_1", "--rule", "t=agy", "--no-rules"},
		{"source", "remove"},
		{"source", "list", "extra"},
		{"source", "frob"},
		{"source", "list", "--", "x"},
	} {
		c := &fakeCaller{}
		if code, _, _ := runBacklogTest(t, c, backlogTestEnv("", true, nil), args...); code == 0 || len(c.calls) != 0 {
			t.Errorf("%v: exit %d, %d calls", args, code, len(c.calls))
		}
	}
}

func TestBacklogSourceList_PrintsSourcesAndKinds(t *testing.T) {
	c := &fakeCaller{answers: map[string][]string{"backlog.sources": {sourcesReplyJSON, sourcesReplyJSON}}}
	code, out, _ := runBacklogTest(t, c, backlogTestEnv("", true, nil), "source", "list")
	if code != 0 {
		t.Fatalf("exit %d", code)
	}
	for _, want := range []string{"src_1", "tag=agent workspace=alpha", "3 ready, 2 queued, 1 running, 4 imported, 1 skipped",
		"src_2", "worktrack could not be started", "agy gemini-helium-high", "src_2  tagged neon: agy gemini-4-neon-high\nsrc_2  tagged hard: claude opus, max effort\nsrc_2  agy asks only before risky commands",
		"agent claude\n  --model   opus\n  --effort  low max", "kind worktrack: workspace [tag]", "workspace  the workspace"} {
		if !strings.Contains(out, want) {
			t.Errorf("missing %q in\n%s", want, out)
		}
	}
	if code, out, _ := runBacklogTest(t, c, backlogTestEnv("", true, nil), "source", "list", "--json"); code != 0 || !strings.Contains(out, `"lastError"`) {
		t.Fatalf("json: exit %d %q", code, out)
	}
}

func TestBacklogSourceRemove_SaysWhatWentAndWhyNot(t *testing.T) {
	c := &fakeCaller{answers: map[string][]string{"backlog.removeSource": {
		`{"id":"src_1","removed":true,"dropped":2}`,
		`ERR:An item of that source is running|{"reason":"source-busy"}`}}}
	code, out, _ := runBacklogTest(t, c, backlogTestEnv("", true, nil), "source", "remove", "src_1")
	if code != 0 || !strings.Contains(out, "removed src_1 (2 queued item(s) dropped)") {
		t.Fatalf("exit %d out %q", code, out)
	}
	code, _, errOut := runBacklogTest(t, c, backlogTestEnv("", true, nil), "source", "rm", "src_1")
	if code != 1 || !strings.Contains(errOut, "is running") {
		t.Fatalf("exit %d err %q", code, errOut)
	}
}

func TestBacklogListSaysWhereAnImportCameFrom(t *testing.T) {
	c := &fakeCaller{answers: map[string][]string{"backlog.list": {`{"items":[
 {"id":"bl_1","project":"k","projectName":"web","title":"From wt","priority":"normal","state":"running","processId":"p1",
  "source":{"kind":"worktrack","ref":"019b","url":"https://t/ui/t/019b","sourceId":"src_1"},"lease":{"state":"held"}},
 {"id":"bl_2","project":"k","projectName":"web","title":"Typed","priority":"normal","state":"queued","source":{"kind":"bctl"}}],
 "paused":{"global":false,"projects":[]},"maxRunning":2,"running":1}`}}}
	code, out, _ := runBacklogTest(t, c, backlogTestEnv("", true, nil), "list")
	if code != 0 || !strings.Contains(out, "from worktrack 019b (lease held)") || strings.Contains(out, "from bctl") {
		t.Fatalf("exit %d\n%s", code, out)
	}
}

func TestBacklogSourceToolsSendTheirParams(t *testing.T) {
	sock, calls := backlogDaemon(t)
	r := runMCP(t, sock,
		call(1, "backlog_source_list", `{}`),
		call(2, "backlog_source_add", `{"kind":"worktrack","project":"web","settings":{"workspace":"alpha"},"agent":"agy"}`),
		call(3, "backlog_source_add", `{"kind":"worktrack","project":"web","settings":{"workspace":3}}`),
		call(4, "backlog_source_remove", `{"id":"src_9"}`),
		call(5, "backlog_source_update", `{"id":"src_9","model":"","rules":[{"tag":"neon","agent":"agy","model":"gemini-4-neon-high"}],"ask_permissions":true}`),
		call(6, "backlog_source_update", `{"id":"src_9"}`))
	if _, isErr := toolText(t, r["6"]); !isErr {
		t.Error("an update that changes nothing must be refused")
	}
	if text, _ := toolText(t, r["1"]); !strings.Contains(text, "src_1") {
		t.Errorf("backlog_source_list: %q", text)
	}
	if _, isErr := toolText(t, r["3"]); !isErr {
		t.Error("a non-string setting must be refused")
	}
	var got []string
	for _, c := range calls() {
		b, _ := json.Marshal(c["params"])
		got = append(got, c["method"].(string)+" "+string(b))
	}
	joined := strings.Join(got, "\n")
	for _, want := range []string{
		`backlog.sources {}`,
		`backlog.addSource {"agent":"agy","kind":"worktrack","project":"web","settings":{"workspace":"alpha"}}`,
		`backlog.removeSource {"id":"src_9"}`,
		`backlog.updateSource {"id":"src_9","model":"","rules":[{"agent":"agy","model":"gemini-4-neon-high","tag":"neon"}],"skipPermissions":false}`,
	} {
		if !strings.Contains(joined, want) {
			t.Errorf("missing %s in\n%s", want, joined)
		}
	}
	if strings.Count(joined, "backlog.addSource") != 1 {
		t.Errorf("the refused add must not be sent:\n%s", joined)
	}
}
