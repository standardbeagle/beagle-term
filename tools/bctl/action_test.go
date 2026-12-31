package main

import (
	"bytes"
	"encoding/json"
	"path/filepath"
	"strings"
	"testing"
)

func mustParseAction(t *testing.T, sub string, args ...string) actionRequest {
	t.Helper()
	req, err := parseActionArgs(sub, args, true)
	if err != nil {
		t.Fatalf("action %s %v: %v", sub, args, err)
	}
	return req
}

func paramsJSON(t *testing.T, p map[string]any) string {
	t.Helper()
	b, err := json.Marshal(p)
	if err != nil {
		t.Fatal(err)
	}
	return string(b)
}

func TestActionRegisterSendsTheContractsFields(t *testing.T) {
	req := mustParseAction(t, "register", "open-pr", "--title", "Open the PR", "--description", "gh pr view --web",
		"--target", "folder", "--target", "palette", "--when", "repo", "--install", "--", "gh", "pr", "view", "--web")
	if req.method != "action.register" {
		t.Fatalf("method %s", req.method)
	}
	want := `{"command":["gh","pr","view","--web"],"description":"gh pr view --web","id":"open-pr","install":true,` +
		`"targets":["folder","palette"],"title":"Open the PR","when":"repo"}`
	if got := paramsJSON(t, req.params); got != want {
		t.Fatalf("params\n got %s\nwant %s", got, want)
	}

	// The minimum: no description, when or install is sent when not given; a repeated target is sent once.
	req = mustParseAction(t, "register", "lint", "--title=Lint", "--target", "folder", "--target", "folder", "--", "./lint.sh")
	if got := paramsJSON(t, req.params); got != `{"command":["./lint.sh"],"id":"lint","targets":["folder"],"title":"Lint"}` {
		t.Fatalf("params %s", got)
	}
}

func TestActionRegisterRefusesWhatTheDaemonWouldWithAGoodMessage(t *testing.T) {
	long := strings.Repeat("x", 81)
	for _, c := range []struct {
		args []string
		says string
	}{
		{[]string{"--title", "T", "--target", "folder", "--", "x"}, "id"},
		{[]string{"Bad_Id", "--title", "T", "--target", "folder", "--", "x"}, "a-z 0-9"},
		{[]string{"-x", "--title", "T", "--target", "folder", "--", "x"}, "a-z 0-9"},
		{[]string{strings.Repeat("a", 65), "--title", "T", "--target", "folder", "--", "x"}, "1-64"},
		{[]string{"a", "--target", "folder", "--", "x"}, "--title"},
		{[]string{"a", "--title", long, "--target", "folder", "--", "x"}, "80"},
		{[]string{"a", "--title", "\x07\x01", "--target", "folder", "--", "x"}, "--title"},
		{[]string{"a", "--title", "T", "--description", strings.Repeat("d", 301), "--target", "folder", "--", "x"}, "300"},
		{[]string{"a", "--title", "T", "--", "x"}, "--target"},
		{[]string{"a", "--title", "T", "--target", "menu", "--", "x"}, "palette, folder, project, worktree or host"},
		{[]string{"a", "--title", "T", "--target", "folder", "--when", "always", "--", "x"}, "any, repo or worktree"},
		{[]string{"a", "--title", "T", "--target", "folder"}, "command"},
		{[]string{"a", "--title", "T", "--target", "folder", "--"}, "command"},
		{[]string{"a", "--title", "T", "--target", "folder", "--", "a\x00b"}, "NUL"},
		{[]string{"a", "--title", "T", "--target", "folder", "--", strings.Repeat("w", 1025)}, "1024"},
		{[]string{"a", "--title", "T", "--target", "folder", "--colour", "red", "--", "x"}, "unknown flag"},
		{[]string{"a", "b", "--title", "T", "--target", "folder", "--", "x"}, "one id"},
	} {
		_, err := parseActionArgs("register", c.args, true)
		if err == nil || !strings.Contains(err.Error(), c.says) {
			t.Errorf("register %q: err %v, want one saying %q", c.args, err, c.says)
		}
	}
	argv := make([]string, 33)
	for i := range argv {
		argv[i] = "w"
	}
	if _, err := parseActionArgs("register", append([]string{"a", "--title", "T", "--target", "host", "--"}, argv...), true); err == nil ||
		!strings.Contains(err.Error(), "32") {
		t.Errorf("33 words: %v", err)
	}
}

func TestActionListRunRemoveGetPayloads(t *testing.T) {
	req := mustParseAction(t, "list", "--target", "folder", "--path", "/src/app", "--json")
	if req.method != "action.list" || paramsJSON(t, req.params) != `{"path":"/src/app","target":"folder"}` || !req.json {
		t.Fatalf("list: %s %s json=%v", req.method, paramsJSON(t, req.params), req.json)
	}
	if req := mustParseAction(t, "list"); paramsJSON(t, req.params) != `{}` {
		t.Fatalf("bare list sends %s", paramsJSON(t, req.params))
	}

	req = mustParseAction(t, "run", "lint-here", "--path", "/src/app", "--wait")
	if req.method != "action.run" || paramsJSON(t, req.params) != `{"context":{"path":"/src/app"},"id":"lint-here"}` || !req.wait {
		t.Fatalf("run: %s %s wait=%v", req.method, paramsJSON(t, req.params), req.wait)
	}
	if req := mustParseAction(t, "run", "x"); paramsJSON(t, req.params) != `{"context":{},"id":"x"}` || req.wait {
		t.Fatalf("run without a path sends %s", paramsJSON(t, req.params))
	}

	req = mustParseAction(t, "remove", "lint-here")
	if req.method != "action.remove" || paramsJSON(t, req.params) != `{"id":"lint-here"}` {
		t.Fatalf("remove: %s %s", req.method, paramsJSON(t, req.params))
	}
	req = mustParseAction(t, "get", "run-1", "--wait")
	if req.method != "action.get" || paramsJSON(t, req.params) != `{"runId":"run-1","waitMs":600000}` {
		t.Fatalf("get: %s %s", req.method, paramsJSON(t, req.params))
	}
	if req := mustParseAction(t, "get", "run-1"); paramsJSON(t, req.params) != `{"runId":"run-1"}` {
		t.Fatalf("get without --wait sends %s", paramsJSON(t, req.params))
	}
}

func TestActionPathIsMadeAbsoluteHereAndLeftToTheRemoteHost(t *testing.T) {
	req := mustParseAction(t, "run", "x", "--path", "sub")
	p := req.params["context"].(map[string]any)["path"].(string)
	if !filepath.IsAbs(p) || filepath.Base(p) != "sub" {
		t.Fatalf("local relative path became %q", p)
	}
	req, err := parseActionArgs("run", []string{"x", "--path", "sub"}, false)
	if err != nil || req.params["context"].(map[string]any)["path"] != "sub" {
		t.Fatalf("remote: %v %v", req.params, err)
	}
	if _, err := parseActionArgs("run", []string{"x", "--path", " "}, true); err == nil {
		t.Fatal("a blank --path names no folder and must be refused")
	}
}

func TestActionResultPayloads(t *testing.T) {
	req := mustParseAction(t, "result", "--toast", "12 Go files", "--tone", "info")
	if req.method != "action.result" || paramsJSON(t, req.params) != `{"toast":"12 Go files","tone":"info"}` {
		t.Fatalf("toast: %s %s", req.method, paramsJSON(t, req.params))
	}
	req = mustParseAction(t, "result", "--toast", "Worktree /w on b", "--tone", "ok",
		"--open-terminal", "--cwd", "/w", "--title", "claude · w", "--placement", "desktop", "--", "claude", "fix it")
	want := `{"open":{"argv":["claude","fix it"],"cwd":"/w","placement":"desktop","title":"claude · w"},"toast":"Worktree /w on b","tone":"ok"}`
	if got := paramsJSON(t, req.params); got != want {
		t.Fatalf("open\n got %s\nwant %s", got, want)
	}
	// No argv: the host's default shell; placement defaults to a tile.
	req = mustParseAction(t, "result", "--open-terminal", "--cwd", "/w")
	if got := paramsJSON(t, req.params); got != `{"open":{"argv":[],"cwd":"/w","placement":"tile"}}` {
		t.Fatalf("shell: %s", got)
	}

	for _, c := range []struct {
		args []string
		says string
	}{
		{nil, "nothing to report"},
		{[]string{"--toast", "x", "--tone", "red"}, "ok, info, warn or bad"},
		{[]string{"--toast", strings.Repeat("t", 201)}, "200"},
		{[]string{"--toast", "two\nlines"}, "one line"},
		{[]string{"--message", "hi"}, "unknown flag"},
		{[]string{"--open-terminal"}, "--cwd"},
		{[]string{"--open-terminal", "--cwd", "/w", "--placement", "window"}, "tile or desktop"},
		{[]string{"--toast", "x", "--cwd", "/w"}, "--open-terminal"},
		{[]string{"--toast", "x", "--", "claude"}, "--open-terminal"},
	} {
		_, err := parseActionArgs("result", c.args, true)
		if err == nil || !strings.Contains(err.Error(), c.says) {
			t.Errorf("result %q: err %v, want one saying %q", c.args, err, c.says)
		}
	}
}

func TestActionCallsCarryTheTerminalsToken(t *testing.T) {
	for _, m := range []string{"action.register", "action.remove", "action.run", "action.result", "action.list", "action.get"} {
		if !wantsCallerToken(m) {
			t.Errorf("%s must carry callerToken: the daemon knows the owner, the caller and the run only from it", m)
		}
	}
}

func TestActionRefusalsSayWhy(t *testing.T) {
	refuse := func(reason, field string) error {
		data := `{"reason":"` + reason + `"`
		if field != "" {
			data += `,"field":"` + field + `"`
		}
		return &RPCError{Code: -32602, Message: "Refused", Data: []byte(data + "}")}
	}
	for _, c := range []struct {
		err  error
		says string
	}{
		{refuse("no-identity", ""), "BEAGLE_PROCESS_TOKEN"},
		{refuse("taken", "id"), "another terminal"},
		{refuse("too-many", ""), "too many"},
		{refuse("not-applicable", ""), "does not apply"},
		{refuse("bad-path", "path"), "path"},
		{&RPCError{Code: -32601, Message: "Method 'action.register' not found"}, "update BeagleTerm"},
	} {
		if got := actionRefusalText(c.err); !strings.Contains(got, c.says) {
			t.Errorf("%v -> %q, want it to say %q", c.err, got, c.says)
		}
	}
	if got := actionRefusalText(refuse("taken", "id")); strings.Contains(got, "callerToken") {
		t.Fatalf("a refusal must never mention the token's value or field: %q", got)
	}
}

func TestActionRegisterPrintsTheSource_AndARefusalExitsOne(t *testing.T) {
	c := &scriptedCaller{results: map[string]string{"action.register": `{"id":"lint","source":"installed"}`}}
	var out, errOut bytes.Buffer
	req := mustParseAction(t, "register", "lint", "--title", "Lint", "--target", "folder", "--install", "--", "./lint.sh")
	if code := runAction(c, req, &out, &errOut); code != 0 || !strings.Contains(out.String(), "lint") ||
		!strings.Contains(out.String(), "installed") {
		t.Fatalf("exit %d, out %q, err %q", code, out.String(), errOut.String())
	}
	refused := &scriptedCaller{errs: map[string]error{"action.register": &RPCError{Code: -32602, Message: "Not a terminal",
		Data: []byte(`{"reason":"no-identity"}`)}}}
	errOut.Reset()
	if code := runAction(refused, req, &out, &errOut); code != 1 || !strings.Contains(errOut.String(), "BEAGLE_PROCESS_TOKEN") {
		t.Fatalf("exit %d, stderr %q", code, errOut.String())
	}
}

func TestActionListPrintsEachActionWhereItAppliesAndWho(t *testing.T) {
	c := &scriptedCaller{results: map[string]string{"action.list": `{"daemonInstanceId":"d1","actions":[
		{"id":"new-agent-here","title":"New agent here","targets":["folder","project","palette"],"when":"any","command":["bctl","agent-here","new"],"source":"bundled","applicable":true},
		{"id":"remove-worktree","title":"Remove this worktree","targets":["worktree","folder"],"when":"worktree","command":["bctl","agent-here","remove"],"source":"bundled","applicable":false,"reason":"not a linked worktree"},
		{"id":"open-pr","title":"Open the PR","targets":["folder"],"when":"repo","command":["gh","pr","view","--web"],"source":"terminal","ownerProcessId":"abcdef0123","ownerName":"claude"}]}`}}
	var out, errOut bytes.Buffer
	if code := runAction(c, mustParseAction(t, "list", "--path", "/src/app"), &out, &errOut); code != 0 {
		t.Fatalf("exit %d: %s", code, errOut.String())
	}
	text := out.String()
	for _, want := range []string{"new-agent-here", "New agent here", "folder,project,palette", "bundled",
		"not here: not a linked worktree", "terminal abcdef01 (claude)", "gh pr view --web"} {
		if !strings.Contains(text, want) {
			t.Errorf("list output lacks %q:\n%s", want, text)
		}
	}
	empty := &scriptedCaller{results: map[string]string{"action.list": `{"actions":[]}`}}
	out.Reset()
	_ = runAction(empty, mustParseAction(t, "list"), &out, &errOut)
	if !strings.Contains(out.String(), "No actions") {
		t.Fatalf("empty list: %q", out.String())
	}
}

func TestActionRunWaitFollowsTheRunToItsEnd(t *testing.T) {
	c := &sequenceCaller{replies: map[string][]string{
		"action.run": {`{"runId":"r1","processId":"p1","context":{"path":"/src/app"}}`},
		"action.get": {
			`{"run":{"runId":"r1","actionId":"lint","title":"Lint","state":"running","exitCode":null,"endedAt":null}}`,
			`{"run":{"runId":"r1","actionId":"lint","title":"Lint","state":"exited","exitCode":0,"endedAt":"2026-12-21T10:00:00Z",
			  "result":{"toast":"12 Go files","tone":"ok","messaged":false}}}`},
	}}
	var out, errOut bytes.Buffer
	if code := runAction(c, mustParseAction(t, "run", "lint", "--path", "/src/app", "--wait"), &out, &errOut); code != 0 {
		t.Fatalf("exit %d: %s", code, errOut.String())
	}
	if !strings.Contains(out.String(), "12 Go files") {
		t.Fatalf("out %q", out.String())
	}
	gets := 0
	for _, call := range c.calls {
		if call.Method == "action.get" {
			gets++
			if call.Params["runId"] != "r1" || call.Params["waitMs"] != float64(600000) {
				t.Fatalf("get sent %v", call.Params)
			}
		}
	}
	if gets != 2 {
		t.Fatalf("%d action.get calls; want one per wait until the run ended", gets)
	}

	failed := &sequenceCaller{replies: map[string][]string{
		"action.run": {`{"runId":"r2","processId":"p2","context":{}}`},
		"action.get": {`{"run":{"runId":"r2","actionId":"lint","title":"Lint","state":"exited","exitCode":3,"endedAt":"2026-12-21T10:00:00Z"}}`},
	}}
	out.Reset()
	errOut.Reset()
	if code := runAction(failed, mustParseAction(t, "run", "lint", "--wait"), &out, &errOut); code == 0 ||
		!strings.Contains(errOut.String(), "exit code 3") {
		t.Fatalf("a failed run: exit %d, stderr %q", code, errOut.String())
	}

	// Without --wait it prints the run id and returns.
	quick := &sequenceCaller{replies: map[string][]string{"action.run": {`{"runId":"r3","processId":"p3","context":{}}`}}}
	out.Reset()
	if code := runAction(quick, mustParseAction(t, "run", "lint"), &out, &errOut); code != 0 || strings.TrimSpace(out.String()) != "r3" {
		t.Fatalf("exit %d, out %q", code, out.String())
	}
}

func TestActionGetReadsTheRunInTheReply(t *testing.T) {
	c := &sequenceCaller{replies: map[string][]string{"action.get": {
		`{"run":{"runId":"r1","actionId":"lint","title":"Lint","state":"exited","exitCode":0,"endedAt":"2026-12-21T10:00:00Z","result":{"toast":"12 Go files"}}}`}}}
	var out, errOut bytes.Buffer
	if code := runAction(c, mustParseAction(t, "get", "r1"), &out, &errOut); code != 0 || !strings.Contains(out.String(), "12 Go files") {
		t.Fatalf("exit %d, out %q, stderr %q", code, out.String(), errOut.String())
	}
}

func TestActionRunEnded(t *testing.T) {
	for raw, want := range map[string][2]bool{ // ended, failed
		`{"state":"running"}`:                                       {false, false},
		`{"state":"exited","exitCode":0,"endedAt":"x"}`:             {true, false},
		`{"state":"exited","exitCode":1,"endedAt":"x"}`:             {true, true},
		`{"state":"failed","endedAt":"x"}`:                          {true, true},
		`{"state":"done","exitCode":null,"endedAt":"x","error":""}`: {true, false},
		`{"state":"failed","error":"could not start"}`:              {true, true},
	} {
		var r actionRun
		_ = json.Unmarshal([]byte(raw), &r)
		if r.ended() != want[0] || r.failed() != want[1] {
			t.Errorf("%s: ended=%v failed=%v, want %v", raw, r.ended(), r.failed(), want)
		}
	}
}

func TestActionMCPToolsAreListedWithTheirSchemas(t *testing.T) {
	have := map[string]mcpTool{}
	for _, tool := range mcpTools() {
		have[tool.Name] = tool
	}
	for name, required := range map[string]string{
		"action_register": "id,title,targets,command", "action_list": "", "action_run": "id", "action_remove": "id"} {
		tool, ok := have[name]
		if !ok {
			t.Errorf("bctl mcp does not list %s", name)
			continue
		}
		req, _ := tool.InputSchema["required"].([]string)
		if strings.Join(req, ",") != required {
			t.Errorf("%s requires %v, want %s", name, req, required)
		}
		if len(tool.Description) < 80 {
			t.Errorf("%s: a description an agent can decide from, please", name)
		}
	}
	props := have["action_register"].InputSchema["properties"].(map[string]any)
	targets := props["targets"].(map[string]any)
	if targets["type"] != "array" || targets["items"].(map[string]any)["enum"] == nil {
		t.Errorf("targets must be an array of the five places: %v", targets)
	}
	if have["action_list"].Annotations["readOnlyHint"] != true {
		t.Error("action_list is read-only")
	}
}

func TestActionMCPRegisterAndRunSendTheSameAsTheCLI(t *testing.T) {
	c := &sequenceCaller{replies: map[string][]string{
		"action.register": {`{"id":"lint","source":"terminal"}`},
		"action.run":      {`{"runId":"r1","processId":"p1","context":{}}`},
		"action.get":      {`{"runId":"r1","state":"exited","exitCode":0,"endedAt":"x","result":{"toast":"ok"}}`},
	}}
	if _, err := mcpActionRegister(c, map[string]any{"id": "lint", "title": "Lint", "targets": []any{"folder"},
		"command": []any{"./lint.sh", "-v"}, "when": "repo"}); err != nil {
		t.Fatal(err)
	}
	if got := paramsJSON(t, c.calls[0].Params); got != `{"command":["./lint.sh","-v"],"id":"lint","targets":["folder"],"title":"Lint","when":"repo"}` {
		t.Fatalf("register sent %s", got)
	}
	got, err := mcpActionRun(c, map[string]any{"id": "lint", "path": "/src", "wait_seconds": float64(30)})
	if err != nil || !strings.Contains(got, `"toast":"ok"`) {
		t.Fatalf("run: %q %v", got, err)
	}
	if paramsJSON(t, c.calls[1].Params) != `{"context":{"path":"/src"},"id":"lint"}` ||
		c.calls[2].Params["waitMs"] != float64(30000) {
		t.Fatalf("run sent %v then %v", c.calls[1].Params, c.calls[2].Params)
	}
	if _, err := mcpActionRegister(c, map[string]any{"id": "lint", "title": "Lint", "targets": []any{"menu"}, "command": []any{"x"}}); err == nil {
		t.Fatal("a bad target is refused before anything is sent")
	}
	if _, err := mcpActionRun(c, map[string]any{"id": "lint", "path": "relative/dir"}); err == nil {
		t.Fatal("an agent's path must be absolute: the MCP server's own directory means nothing to it")
	}
}

// sequenceCaller answers each method with its replies in turn (the last one repeats).
type sequenceCaller struct {
	replies map[string][]string
	calls   []fakeCall
}

func (s *sequenceCaller) Call(method string, params any) (json.RawMessage, error) {
	raw, _ := json.Marshal(params)
	var p map[string]any
	_ = json.Unmarshal(raw, &p)
	s.calls = append(s.calls, fakeCall{method, p})
	list := s.replies[method]
	if len(list) == 0 {
		return nil, &RPCError{Code: -32601, Message: "Method '" + method + "' not found"}
	}
	r := list[0]
	if len(list) > 1 {
		s.replies[method] = list[1:]
	}
	return json.RawMessage(r), nil
}
