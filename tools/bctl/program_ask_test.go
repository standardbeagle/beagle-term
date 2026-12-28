package main

import (
	"bufio"
	"bytes"
	"encoding/json"
	"net"
	"os"
	"path/filepath"
	"strings"
	"sync"
	"testing"
	"time"
)

// fakePQ is a Program Question endpoint on a Unix socket: it answers hello, records every request, and answers
// question.ask / question.wait / edit.* with what the test scripts.
type fakePQ struct {
	t        *testing.T
	path     string
	mu       sync.Mutex
	requests []map[string]any
	reply    func(method string, params map[string]any) (any, map[string]any)
}

func newFakePQ(t *testing.T, reply func(string, map[string]any) (any, map[string]any)) *fakePQ {
	t.Helper()
	dir := shortTempDir(t)
	f := &fakePQ{t: t, path: filepath.Join(dir, "pq.sock"), reply: reply}
	l, err := net.Listen("unix", f.path)
	if err != nil {
		t.Skipf("unix sockets unavailable: %v", err)
	}
	t.Cleanup(func() { l.Close() })
	go func() {
		for {
			conn, err := l.Accept()
			if err != nil {
				return
			}
			go f.serve(conn)
		}
	}()
	return f
}

func (f *fakePQ) serve(conn net.Conn) {
	defer conn.Close()
	r := bufio.NewReader(conn)
	for {
		line, err := r.ReadBytes('\n')
		if err != nil {
			return
		}
		var req struct {
			ID     any            `json:"id"`
			Method string         `json:"method"`
			Params map[string]any `json:"params"`
		}
		if json.Unmarshal(line, &req) != nil {
			return
		}
		f.mu.Lock()
		f.requests = append(f.requests, map[string]any{"method": req.Method, "params": req.Params})
		f.mu.Unlock()
		var result any
		var rpcErr map[string]any
		if req.Params["token"] != "tok" {
			rpcErr = map[string]any{"code": -32001, "message": "Unknown token", "data": map[string]any{"reason": "bad-token"}}
		} else if req.Method == "hello" {
			result = map[string]any{"terminal": "fake", "protocols": map[string]any{"question": map[string]any{"revision": "0.1"}, "edit": map[string]any{"revision": "0.1"}}}
		} else {
			result, rpcErr = f.reply(req.Method, req.Params)
		}
		msg := map[string]any{"jsonrpc": "2.0", "id": req.ID}
		if rpcErr != nil {
			msg["error"] = rpcErr
		} else {
			msg["result"] = result
		}
		b, _ := json.Marshal(msg)
		conn.Write(append(b, '\n'))
	}
}

func (f *fakePQ) last(method string) map[string]any {
	f.mu.Lock()
	defer f.mu.Unlock()
	for i := len(f.requests) - 1; i >= 0; i-- {
		if f.requests[i]["method"] == method {
			return f.requests[i]["params"].(map[string]any)
		}
	}
	f.t.Fatalf("no %s request", method)
	return nil
}

func (f *fakePQ) env(token string) func(string) string {
	return func(k string) string {
		switch k {
		case pqSocketEnv:
			return f.path
		case pqTokenEnv:
			return token
		}
		return ""
	}
}

func answered(choices []string, text any) map[string]any {
	return map[string]any{"id": "q_abcdefghijklmnop", "state": "answered", "answer": map[string]any{
		"questions": map[string]any{"answer": map[string]any{"choices": choices, "text": text}}, "at": "2026-12-06T00:00:00Z"}}
}

func runAsk(t *testing.T, env func(string) string, stdin string, args ...string) (int, string, string) {
	t.Helper()
	var out, errOut bytes.Buffer
	code := programAskMain(args, env, strings.NewReader(stdin), os.ReadFile, &out, &errOut)
	return code, out.String(), errOut.String()
}

func TestProgramAsk_ChoicePrintsIdsAndSendsTheSpecShape(t *testing.T) {
	f := newFakePQ(t, func(m string, p map[string]any) (any, map[string]any) {
		return answered([]string{"staging"}, nil), nil
	})
	code, out, _ := runAsk(t, f.env("tok"), "", "--app", "deploy", "--title", "Deploy where?",
		"--option", "staging=Staging", "--option", "prod=Production:Live traffic", "--recommend", "staging")
	if code != askAnswered || out != "staging\n" {
		t.Fatalf("code=%d out=%q", code, out)
	}
	p := f.last("question.ask")
	if p["wait"] != true || p["app"] != "deploy" || p["bind"] != nil {
		t.Fatalf("params %v: waits forever on its own connection", p)
	}
	q := p["questions"].([]any)[0].(map[string]any)
	if q["kind"] != "choice" || len(q["options"].([]any)) != 2 || q["options"].([]any)[1].(map[string]any)["detail"] != "Live traffic" {
		t.Fatalf("question %v", q)
	}
}

func TestProgramAsk_TextPrintsOnlyTheWords(t *testing.T) {
	f := newFakePQ(t, func(string, map[string]any) (any, map[string]any) { return answered([]string{}, "ship it"), nil })
	code, out, _ := runAsk(t, f.env("tok"), "", "--title", "Release notes?", "--text")
	if code != 0 || out != "ship it\n" {
		t.Fatalf("code=%d out=%q", code, out)
	}
}

func TestProgramAsk_ExitStatusesFollowTheSpec(t *testing.T) {
	for state, want := range map[string]int{"dismissed": askDismissed, "withdrawn": askOtherClosed, "owner-gone": askOtherClosed, "open": askTimedOut} {
		f := newFakePQ(t, func(string, map[string]any) (any, map[string]any) {
			return map[string]any{"id": "q_abcdefghijklmnop", "state": state}, nil
		})
		code, _, _ := runAsk(t, f.env("tok"), "", "--title", "Q?", "--option", "a=A", "--option", "b=B", "--timeout", "5")
		if code != want {
			t.Fatalf("%s: code %d, want %d", state, code, want)
		}
		if state == "open" && f.last("question.ask")["wait"] != float64(5) {
			t.Fatalf("--timeout is the wait")
		}
	}
}

func TestProgramAsk_ExpiredPrintsTheDefault(t *testing.T) {
	f := newFakePQ(t, func(string, map[string]any) (any, map[string]any) {
		return map[string]any{"id": "q_abcdefghijklmnop", "state": "expired"}, nil
	})
	code, out, _ := runAsk(t, f.env("tok"), "", "--title", "Q?", "--option", "a=A", "--option", "b=B", "--expires", "60", "--default", "b")
	if code != askExpired || out != "b\n" {
		t.Fatalf("code=%d out=%q", code, out)
	}
	if q := f.last("question.ask")["questions"].([]any)[0].(map[string]any); q["default"].([]any)[0] != "b" {
		t.Fatalf("the default is sent for the terminal to SHOW: %v", q)
	}
}

func TestProgramAsk_UnavailableIs69(t *testing.T) {
	code, _, _ := runAsk(t, func(string) string { return "" }, "", "--title", "Q?", "--text")
	if code != askUnavailable {
		t.Fatalf("no endpoint: %d", code)
	}
	f := newFakePQ(t, func(string, map[string]any) (any, map[string]any) { return nil, nil })
	if code, _, _ := runAsk(t, f.env("wrong"), "", "--title", "Q?", "--text"); code != askUnavailable {
		t.Fatalf("bad token: %d (fall back, the terminal does not know us)", code)
	}
}

func TestProgramAsk_RefusalIs64(t *testing.T) {
	f := newFakePQ(t, func(string, map[string]any) (any, map[string]any) {
		return nil, map[string]any{"code": -32602, "message": "title is too long", "data": map[string]any{"reason": "bad-request"}}
	})
	if code, _, errOut := runAsk(t, f.env("tok"), "", "--title", "Q?", "--text"); code != askUsage || !strings.Contains(errOut, "title is too long") {
		t.Fatalf("code=%d err=%q", code, errOut)
	}
	if code, _, _ := runAsk(t, f.env("tok"), "", "--option", "a=A"); code != askUsage {
		t.Fatalf("no --title is a usage error")
	}
	if code, _, _ := runAsk(t, f.env("tok"), "", "--title", "Q", "--default", "a", "--option", "a=A", "--option", "b=B"); code != askUsage {
		t.Fatalf("--default without --expires is a usage error")
	}
}

func TestProgramAsk_JSONModePassesParamsAndPrintsTheState(t *testing.T) {
	f := newFakePQ(t, func(string, map[string]any) (any, map[string]any) { return answered([]string{"x"}, nil), nil })
	code, out, _ := runAsk(t, f.env("tok"), `{"title":"T","questions":[{"id":"q1","kind":"text"}],"token":"stolen","bind":"process"}`, "--json")
	if code != 0 || !strings.Contains(out, `"state":"answered"`) {
		t.Fatalf("code=%d out=%q", code, out)
	}
	p := f.last("question.ask")
	if p["token"] != "tok" || p["bind"] != nil {
		t.Fatalf("the helper's own token and binding: %v", p)
	}
}

func TestIsProgramAskName(t *testing.T) {
	for _, n := range []string{"program-ask", "/opt/bt/program-ask", `C:\bt\program-ask.exe`} {
		if !isProgramAskName(n) {
			t.Fatalf("%s", n)
		}
	}
	if isProgramAskName("bctl") {
		t.Fatal("bctl")
	}
}

func TestNoticePost_PlainQuestionIsAProtocolRound(t *testing.T) {
	f := newFakePQ(t, func(m string, p map[string]any) (any, map[string]any) {
		if m == "question.wait" {
			return answered([]string{"a", "b"}, "and more"), nil
		}
		return map[string]any{"id": "q_abcdefghijklmnop", "state": "open"}, nil
	})
	env := noticeTestEnv("", nil)
	env.getenv = f.env("tok")
	c := &fakeCaller{}
	code, out, _ := runNoticeTest(t, c, env, "post", "--title", "Pick", "--option", "a=A", "--option", "b=B", "--multiple")
	if code != 0 || out != "q_abcdefghijklmnop\n" {
		t.Fatalf("code=%d out=%q", code, out)
	}
	p := f.last("question.ask")
	if p["bind"] != "process" || p["questions"].([]any)[0].(map[string]any)["kind"] != "multi" {
		t.Fatalf("params %v", p)
	}
	code, out, _ = runNoticeTest(t, c, env, "wait", "q_abcdefghijklmnop", "--timeout", "1m", "--free-text")
	if code != 0 || out != "a,b\nand more\n" {
		t.Fatalf("wait: code=%d out=%q", code, out)
	}
	if f.last("question.wait")["timeout"] != float64(60) {
		t.Fatal("timeout in seconds")
	}
}

func TestNoticePost_BeagleTermOnlyFlagsKeepTheDaemonPath(t *testing.T) {
	f := newFakePQ(t, func(string, map[string]any) (any, map[string]any) { return nil, nil })
	env := noticeTestEnv("", nil)
	env.getenv = f.env("tok")
	if (noticePost{Title: "T", Severity: "warning", Question: &noticeQuestion{}}).questionOnly() {
		t.Fatal("severity is BeagleTerm's")
	}
	if (noticePost{Title: "T", Terminal: "%7", Question: &noticeQuestion{}}).questionOnly() {
		t.Fatal("the open protocol cannot say which terminal it is about")
	}
	if !(noticePost{Title: "T", Question: &noticeQuestion{}}).questionOnly() {
		t.Fatal("a plain question")
	}
}

func TestAskerPid_SkipsThrowawayShellsNotTheTerminalShell(t *testing.T) {
	procs := map[int]askerStat{
		30: {comm: "bash", ppid: 20, session: 10}, // an agent's bash -c
		20: {comm: "claude", ppid: 10, session: 10},
		10: {comm: "bash", ppid: 1, session: 10}, // the terminal's shell, session leader
	}
	stat := func(pid int) (askerStat, bool) { s, ok := procs[pid]; return s, ok }
	if got := askerPidFrom(30, stat); got != 20 {
		t.Fatalf("agent: %d", got)
	}
	procs[30] = askerStat{comm: "bash", ppid: 10, session: 10}
	if got := askerPidFrom(30, stat); got != 10 {
		t.Fatalf("interactive: %d, the terminal's shell", got)
	}
	if got := askerPidFrom(99, stat); got != 99 {
		t.Fatalf("unknown: %d", got)
	}
}

func TestEdit_WaitRequestsThenWaitsAndFallsBack(t *testing.T) {
	dir := t.TempDir()
	file := filepath.Join(dir, "COMMIT_EDITMSG")
	f := newFakePQ(t, func(m string, p map[string]any) (any, map[string]any) {
		if m == "edit.request" {
			return map[string]any{"id": "e_abcdefghijklmnop", "state": "open"}, nil
		}
		return map[string]any{"id": "e_abcdefghijklmnop", "state": "saved", "hash": "x", "bytes": 3}, nil
	})
	var out, errOut bytes.Buffer
	code := runEdit([]string{"--wait", "+3", file}, f.env("tok"), &out, &errOut, func(func(string) string, []string) int {
		t.Fatal("no fallback when the protocol is there")
		return 0
	})
	if code != 0 {
		t.Fatalf("code %d: %s", code, errOut.String())
	}
	if _, err := os.Stat(file); err != nil {
		t.Fatal("the shim creates the file, as an editor would")
	}
	if p := f.last("edit.request"); p["path"] != file || p["line"] != float64(3) || p["title"] == nil {
		t.Fatalf("request %v", p)
	}
	fellBack := false
	code = runEdit([]string{"--wait", file}, func(string) string { return "" }, &out, &errOut, func(func(string) string, []string) int {
		fellBack = true
		return 0
	})
	if !fellBack || code != 0 {
		t.Fatal("no protocol: the fallback editor")
	}
	if !namesEditShim("bctl edit --wait") || namesEditShim("vim") {
		t.Fatal("namesEditShim")
	}
}

func TestEdit_DiffOffersAgainstAPathOrARevision(t *testing.T) {
	dir := t.TempDir()
	file := filepath.Join(dir, "plan.md")
	other := filepath.Join(dir, "plan.old.md")
	f := newFakePQ(t, func(string, map[string]any) (any, map[string]any) {
		return map[string]any{"id": "e_abcdefghijklmnop"}, nil
	})
	noFallback := func(func(string) string, []string) int { t.Fatal("a diff never falls back"); return 0 }
	var out, errOut bytes.Buffer
	if code := runEdit([]string{"--against", other, file}, f.env("tok"), &out, &errOut, noFallback); code != 0 {
		t.Fatalf("code %d: %s", code, errOut.String())
	}
	p := f.last("edit.open")
	if p["path"] != file || p["view"] != "diff" || p["against"].(map[string]any)["path"] != other {
		t.Fatalf("against path: %v", p)
	}
	if code := runEdit([]string{file, "--git=HEAD~1"}, f.env("tok"), &out, &errOut, noFallback); code != 0 {
		t.Fatalf("code %d: %s", code, errOut.String())
	}
	if p := f.last("edit.open"); p["against"].(map[string]any)["git"] != "HEAD~1" {
		t.Fatalf("against git: %v", p)
	}
	for _, bad := range [][]string{
		{"--wait", "--git", "HEAD", file}, {"--git", "HEAD", "--against", other, file}, {"--git", "HEAD", file, other},
	} {
		if code := runEdit(bad, f.env("tok"), &out, &errOut, noFallback); code != 64 {
			t.Fatalf("%v: code %d", bad, code)
		}
	}
	if code := runEdit([]string{"--git", "HEAD", file}, func(string) string { return "" }, &out, &errOut, noFallback); code != 69 {
		t.Fatalf("no protocol: code %d", code)
	}
}

var _ = time.Second
