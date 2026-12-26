package main

import (
	"bytes"
	"errors"
	"strings"
	"sync"
	"testing"
	"time"
)

func noticeTestEnv(stdin string, files map[string]string) noticeEnv {
	return noticeEnv{
		stdin: func() (string, error) { return stdin, nil },
		readFile: func(p string) ([]byte, error) {
			if s, ok := files[p]; ok {
				return []byte(s), nil
			}
			return nil, errors.New("no such file " + p)
		},
		getwd: func() (string, error) { return "/work/proj", nil },
		now:   func() time.Time { return time.Date(2026, 12, 4, 12, 0, 0, 0, time.UTC) },
	}
}

func runNoticeTest(t *testing.T, c *fakeCaller, env noticeEnv, args ...string) (int, string, string) {
	t.Helper()
	var out, errOut bytes.Buffer
	asJSON := false
	var rest []string
	for _, a := range args[1:] {
		if a == "--json" {
			asJSON = true
			continue
		}
		rest = append(rest, a)
	}
	code := runNotice(c, args[0], rest, asJSON, env, &out, &errOut)
	return code, out.String(), errOut.String()
}

func TestParseNoticeAction_SplitsAtTheFirstEqualsThenTheFirstColon(t *testing.T) {
	cases := []struct {
		in   string
		want noticeAction
	}{
		{"done=Done", noticeAction{"done", "Done", "event"}},
		{"ok=Looks good:event", noticeAction{"ok", "Looks good", "event"}},
		{"log=Show log:open-file:build/push.log:120", noticeAction{"log", "Show log", "open-file:build/push.log:120"}},
		{"p=Status:open-panel:gitStatus", noticeAction{"p", "Status", "open-panel:gitStatus"}},
		{"go=Go there:open-terminal:%7", noticeAction{"go", "Go there", "open-terminal:%7"}},
		{"run=Retry:command:make test ARGS=a=b", noticeAction{"run", "Retry", "command:make test ARGS=a=b"}},
	}
	for _, c := range cases {
		got, err := parseNoticeAction(c.in)
		if err != nil || got != c.want {
			t.Errorf("%q: got %+v %v, want %+v", c.in, got, err, c.want)
		}
	}
	for _, bad := range []string{"noequals", "=Label", "bad id=Label", "x=", "x=L:open", "x=L:open-file:", "x=L:command: ",
		strings.Repeat("a", 65) + "=L", "x=" + strings.Repeat("l", 81)} {
		if _, err := parseNoticeAction(bad); err == nil {
			t.Errorf("%q must be refused", bad)
		}
	}
}

func TestNoticePostSendsTheParamsAndPrintsTheID(t *testing.T) {
	c := &fakeCaller{answers: map[string][]string{"notice.post": {`{"notice":{"id":"n-1"},"replaced":false}`}}}
	code, out, errOut := runNoticeTest(t, c, noticeTestEnv("", nil), "post", "--kind", "action", "--severity", "warning",
		"--category", "kw.verify", "--key", "build", "--title", "Sign in", "--body", "**now**", "--project", "beagle",
		"--action", "done=Done", "--action", "log=Log:open-file:a.log:3")
	if code != 0 || out != "n-1\n" {
		t.Fatalf("exit %d out %q err %q", code, out, errOut)
	}
	p := c.last("notice.post")
	if p["cwd"] != "/work/proj" || p["kind"] != "action" || p["severity"] != "warning" || p["category"] != "kw.verify" ||
		p["key"] != "build" || p["title"] != "Sign in" || p["body"] != "**now**" || p["project"] != "beagle" || p["html"] != nil {
		t.Fatalf("params %v", p)
	}
	acts, _ := p["actions"].([]any)
	if len(acts) != 2 {
		t.Fatalf("actions %v", p["actions"])
	}
	second, _ := acts[1].(map[string]any)
	if second["id"] != "log" || second["label"] != "Log" || second["effect"] != "open-file:a.log:3" {
		t.Fatalf("action %v", second)
	}
}

func TestNoticePostNamesTheTerminalItIsAbout(t *testing.T) {
	c := &fakeCaller{answers: map[string][]string{"notice.post": {`{"notice":{"id":"n-1"},"replaced":false}`}}}
	code, _, errOut := runNoticeTest(t, c, noticeTestEnv("", nil), "post", "--title", "Press a key there", "--terminal", "%7")
	if p := c.last("notice.post"); code != 0 || p["terminal"] != "%7" || p["title"] != "Press a key there" {
		t.Fatalf("exit %d: %s; params %v", code, errOut, p)
	}
	// This daemon answered without it: an older one, which leads the user to the author's terminal.
	if !strings.Contains(errOut, terminalTooOld) {
		t.Fatalf("an older daemon's silence was not said: %q", errOut)
	}
	c.answers["notice.post"] = []string{`{"notice":{"id":"n-1","terminal":{"processId":"p7","name":"neon"}}}`}
	if _, _, errOut := runNoticeTest(t, c, noticeTestEnv("", nil), "post", "--title", "t", "--terminal", "%7"); errOut != "" {
		t.Fatalf("stderr %q", errOut)
	}
}

func TestNoticePostPrintsTheDaemonsHintOnStderr_AndOnlyTheIDOnStdout(t *testing.T) {
	c := &fakeCaller{answers: map[string][]string{"notice.post": {
		`{"notice":{"id":"n-2"},"replaced":false,"hint":"use interview_ask for several decisions"}`}}}
	code, out, errOut := runNoticeTest(t, c, noticeTestEnv("", nil), "post", "--kind", "action", "--title", "Decide these")
	if code != 0 || out != "n-2\n" {
		t.Fatalf("exit %d out %q err %q", code, out, errOut)
	}
	if errOut != "hint: use interview_ask for several decisions\n" {
		t.Fatalf("stderr %q", errOut)
	}
}

func TestNoticePostOmitsWhatWasNotGiven_AndAlwaysSendsCwd(t *testing.T) {
	c := &fakeCaller{}
	code, _, errOut := runNoticeTest(t, c, noticeTestEnv("", nil), "post", "--title", "hi")
	if code != 0 {
		t.Fatalf("exit %d: %s", code, errOut)
	}
	p := c.last("notice.post")
	if len(p) != 2 || p["cwd"] != "/work/proj" || p["title"] != "hi" {
		t.Fatalf("params %v", p)
	}
}

func TestNoticePostReadsMarkdownFromStdinAndHTMLFromAFile(t *testing.T) {
	c := &fakeCaller{}
	env := noticeTestEnv("# report\n", map[string]string{"r.html": "<!DOCTYPE html><p>x</p>", "r.md": "from file"})
	if code, _, e := runNoticeTest(t, c, env, "post", "--file", "-"); code != 0 || c.last("notice.post")["body"] != "# report\n" {
		t.Fatalf("stdin: %d %s %v", code, e, c.last("notice.post"))
	}
	if code, _, e := runNoticeTest(t, c, env, "post", "--file", "r.md"); code != 0 || c.last("notice.post")["body"] != "from file" {
		t.Fatalf("file: %d %s", code, e)
	}
	if code, _, e := runNoticeTest(t, c, env, "post", "--html", "r.html", "--title", "R"); code != 0 ||
		c.last("notice.post")["html"] != "<!DOCTYPE html><p>x</p>" || c.last("notice.post")["body"] != nil {
		t.Fatalf("html: %d %s %v", code, e, c.last("notice.post"))
	}
}

func TestNoticePostRefusesBeforeSending(t *testing.T) {
	big := strings.Repeat("x", noticeMaxBody+1)
	env := noticeTestEnv("", map[string]string{"r.html": "<p/>"})
	cases := [][]string{
		{"post", "--body", "a", "--html", "r.html"},
		{"post", "--body", "a", "--file", "-"},
		{"post", "--body", "a", "--body", "b"},
		{"post"},
		{"post", "--title", "t", "--kind", "urgent"},
		{"post", "--title", "t", "--severity", "fatal"},
		{"post", "--title", "t", "--category", "KW.Verify"},
		{"post", "--title", "t", "--category", strings.Repeat("a", 65)},
		{"post", "--title", "t", "--key", strings.Repeat("k", 129)},
		{"post", "--title", strings.Repeat("t", 201)},
		{"post", "--title", "t", "--summary", strings.Repeat("s", 201)},
		{"post", "--title", "t", "--summary", "two\nlines"},
		{"post", "--body", big},
		{"post", "--title", "t", "--action", "a=A", "--action", "a=B"},
		{"post", "--title", "t", "--action", "nolabel"},
		{"post", "--title", "t", "stray"},
		{"post", "--html", "missing.html"},
	}
	var nine []string
	for i := 0; i < 9; i++ {
		nine = append(nine, "--action", "a"+string(rune('0'+i))+"=L")
	}
	cases = append(cases, append([]string{"post", "--title", "t"}, nine...))
	for _, args := range cases {
		c := &fakeCaller{}
		code, _, errOut := runNoticeTest(t, c, env, args...)
		if code != 1 || len(c.calls) != 0 || errOut == "" {
			t.Errorf("%v: exit %d calls %d err %q", args, code, len(c.calls), errOut)
		}
	}
}

func TestNoticeParamsCarryTheSummary(t *testing.T) {
	params, err := noticePost{Title: "Build", Summary: "Green on buildhost3; 3 flakes noted."}.params("/")
	if err != nil {
		t.Fatal(err)
	}
	if params["summary"] != "Green on buildhost3; 3 flakes noted." {
		t.Fatalf("summary not sent: %v", params)
	}
	params, _ = noticePost{Title: "Build"}.params("/")
	if _, ok := params["summary"]; ok {
		t.Fatalf("an empty summary must not be sent: %v", params)
	}
}

func TestNoticeParamsBoundsHTMLSize(t *testing.T) {
	p := noticePost{HTML: strings.Repeat("h", noticeMaxHTML+1)}
	if _, err := p.params("/"); err == nil {
		t.Fatal("an HTML page over the bound must be refused")
	}
	p.HTML = strings.Repeat("h", noticeMaxHTML)
	if _, err := p.params("/"); err != nil {
		t.Fatalf("exactly the bound is allowed: %v", err)
	}
}

func TestNoticeRefusalNamesTheReasonAndTheCandidates(t *testing.T) {
	c := &fakeCaller{answers: map[string][]string{"notice.post": {
		`ERR:project is ambiguous|{"reason":"ambiguous","candidates":[{"key":"k1","name":"web"},{"key":"k2","name":"web"}]}`}}}
	code, _, errOut := runNoticeTest(t, c, noticeTestEnv("", nil), "post", "--title", "t", "--project", "web")
	if code != 1 || !strings.Contains(errOut, "web (k1), web (k2)") {
		t.Fatalf("exit %d %q", code, errOut)
	}
}

func TestNoticeListSendsTheFiltersAndPrintsATable(t *testing.T) {
	c := &fakeCaller{answers: map[string][]string{"notice.list": {`{"notices":[
		{"id":"n1","projectName":"beagle","kind":"action","severity":"warning","title":"Sign in","from":{"processId":"p1","name":"claude"},"createdAt":"2026-12-04T11:50:00Z"},
		{"id":"n2","projectKey":"pk","kind":"update","body":"line one\nline two","from":{"processId":"p2"},"updatedAt":"2026-12-04T09:00:00Z","readAt":"2026-12-04T09:01:00Z"}]}`}}}
	code, out, errOut := runNoticeTest(t, c, noticeTestEnv("", nil), "list", "--unread", "--limit", "20")
	if code != 0 {
		t.Fatalf("exit %d %s", code, errOut)
	}
	p := c.last("notice.list")
	if p["unread"] != true || p["limit"] != float64(20) || p["all"] != nil || p["cwd"] != "/work/proj" {
		t.Fatalf("params %v", p)
	}
	lines := strings.Split(strings.TrimSpace(out), "\n")
	if len(lines) != 3 || !strings.HasPrefix(lines[0], "WHEN") {
		t.Fatalf("table %q", out)
	}
	for _, want := range []string{"10m ago", "action/warning", "beagle", "Sign in", "claude", "unread", "n1"} {
		if !strings.Contains(lines[1], want) {
			t.Errorf("row 1 lacks %q: %q", want, lines[1])
		}
	}
	for _, want := range []string{"3h ago", "pk", "line one line two", "p2", "read", "n2"} {
		if !strings.Contains(lines[2], want) {
			t.Errorf("row 2 lacks %q: %q", want, lines[2])
		}
	}
	if code, _, _ := runNoticeTest(t, &fakeCaller{}, noticeTestEnv("", nil), "list", "--all", "--project", "x"); code != 1 {
		t.Fatal("--all with --project must be refused")
	}
	c2 := &fakeCaller{}
	runNoticeTest(t, c2, noticeTestEnv("", nil), "list", "--all")
	if c2.last("notice.list")["all"] != true {
		t.Fatalf("%v", c2.last("notice.list"))
	}
}

func TestNoticeWithdrawNeedsExactlyOneOfIDOrKey(t *testing.T) {
	c := &fakeCaller{answers: map[string][]string{"notice.withdraw": {`{"withdrawn":1}`}}}
	code, out, _ := runNoticeTest(t, c, noticeTestEnv("", nil), "withdraw", "--key", "build", "--project", "beagle")
	if code != 0 || out != "withdrew 1\n" {
		t.Fatalf("exit %d %q", code, out)
	}
	if p := c.last("notice.withdraw"); p["key"] != "build" || p["project"] != "beagle" || p["id"] != nil {
		t.Fatalf("params %v", p)
	}
	// --scope reaches the daemon as given: --scope host names the host's queue, where `post --scope host` filed it.
	c3 := &fakeCaller{answers: map[string][]string{"notice.withdraw": {`{"withdrawn":1}`}}}
	if code, _, _ := runNoticeTest(t, c3, noticeTestEnv("", nil), "withdraw", "--key", "disk", "--scope", "host"); code != 0 {
		t.Fatalf("exit %d", code)
	}
	if p := c3.last("notice.withdraw"); p["key"] != "disk" || p["scope"] != "host" || p["project"] != nil {
		t.Fatalf("params %v", p)
	}
	for _, args := range [][]string{{"withdraw"}, {"withdraw", "--id", "a", "--key", "b"}} {
		c := &fakeCaller{}
		if code, _, _ := runNoticeTest(t, c, noticeTestEnv("", nil), args...); code != 1 || len(c.calls) != 0 {
			t.Errorf("%v: exit %d", args, code)
		}
	}
}

func TestNoticeTakeoverAsksTheUserAndSaysWhatWasAsked(t *testing.T) {
	c := &fakeCaller{answers: map[string][]string{"notice.takeOver": {`{"asked":true,"noticeId":"n-9","title":"Give 2 open questions of a to b?","hint":"The user decides."}`}}}
	code, out, errOut := runNoticeTest(t, c, noticeTestEnv("", nil), "takeover", "n-1")
	if code != 0 || out != "asked the user: Give 2 open questions of a to b? (n-9)\n" || errOut != "hint: The user decides.\n" {
		t.Fatalf("exit %d out %q err %q", code, out, errOut)
	}
	if p := c.last("notice.takeOver"); p["id"] != "n-1" {
		t.Fatalf("params %v", p)
	}
	for _, args := range [][]string{{"takeover"}, {"takeover", "a", "b"}, {"takeover", "--all"}} {
		c := &fakeCaller{}
		if code, _, _ := runNoticeTest(t, c, noticeTestEnv("", nil), args...); code != 1 || len(c.calls) != 0 {
			t.Errorf("%v: exit %d, %d calls", args, code, len(c.calls))
		}
	}
}

func TestNoticeWithdrawOfNothingFailsAndSaysWhy(t *testing.T) {
	nothing := func(reply string) *fakeCaller {
		return &fakeCaller{answers: map[string][]string{"notice.withdraw": {reply}}}
	}
	for reply, says := range map[string]string{
		`{"withdrawn":0,"reason":"none"}`:           "no such notice",
		`{"withdrawn":0,"reason":"not-yours"}`:      "another process posted it",
		`{"withdrawn":0,"reason":"already-closed"}`: "closed already",
		`{"withdrawn":0,"reason":"surface"}`:        "surface close",
		`{"withdrawn":0}`:                           "nothing withdrawn", // an older server
	} {
		code, out, errOut := runNoticeTest(t, nothing(reply), noticeTestEnv("", nil), "withdraw", "--key", "build")
		if code != 3 || out != "withdrew 0\n" || !strings.Contains(errOut, says) {
			t.Errorf("%s: exit %d out %q err %q", reply, code, out, errOut)
		}
	}
	reply := `{"withdrawn":0,"reason":"none"}`
	if code, out, _ := runNoticeTest(t, nothing(reply), noticeTestEnv("", nil), "withdraw", "--key", "build", "--json"); code != 3 || out != reply+"\n" {
		t.Errorf("--json: exit %d out %q", code, out)
	}
	if code, out, errOut := runNoticeTest(t, nothing(reply), noticeTestEnv("", nil), "withdraw", "--key", "build", "--if-any"); code != 0 || out != "withdrew 0\n" || errOut != "" {
		t.Errorf("--if-any: exit %d out %q err %q", code, out, errOut)
	}
}

func TestNoticeWaitPrintsThePressedActionOrTimesOut(t *testing.T) {
	c := &fakeCaller{answers: map[string][]string{"notice.waitAction": {`{"actionId":"done","at":"2026-12-04T12:00:00Z"}`, `{"timedOut":true}`}}}
	code, out, _ := runNoticeTest(t, c, noticeTestEnv("", nil), "wait", "n-1", "--timeout", "90s")
	if code != 0 || out != "done\n" {
		t.Fatalf("exit %d %q", code, out)
	}
	if p := c.last("notice.waitAction"); p["id"] != "n-1" || p["timeoutMs"] != float64(90000) {
		t.Fatalf("params %v", p)
	}
	code, out, _ = runNoticeTest(t, c, noticeTestEnv("", nil), "wait", "n-1")
	if code != exitTimedOut || out != "" || c.last("notice.waitAction")["timeoutMs"] != float64(600000) {
		t.Fatalf("exit %d %q %v", code, out, c.last("notice.waitAction"))
	}
	for _, bad := range []string{"11m", "0", "soon"} {
		c := &fakeCaller{}
		if code, _, _ := runNoticeTest(t, c, noticeTestEnv("", nil), "wait", "n", "--timeout", bad); code != 1 || len(c.calls) != 0 {
			t.Errorf("--timeout %s: exit %d", bad, code)
		}
	}
	if d, err := parseNoticeTimeout("120"); err != nil || d != 2*time.Minute {
		t.Fatalf("bare seconds: %v %v", d, err)
	}
}

// The user put the question off: the wait says until when, on the user's clock, and is still a wait that ran out.
func TestNoticeWait_SaysUntilWhenTheUserSnoozedIt(t *testing.T) {
	until := time.Now().Add(3 * time.Hour).UTC().Truncate(time.Second)
	c := &fakeCaller{answers: map[string][]string{"notice.waitAction": {`{"timedOut":true,"snoozedUntil":"` + until.Format(time.RFC3339) + `"}`}}}
	code, out, errOut := runNoticeTest(t, c, noticeTestEnv("", nil), "wait", "n-1")
	if want := "the user snoozed it until " + clockText(until, time.Now()); code != exitTimedOut || out != "" || !strings.Contains(errOut, want) {
		t.Fatalf("exit %d %q %q, want %q", code, out, errOut, want)
	}
	for _, none := range []string{"", "soon"} {
		if got := snoozedWords(none, time.Now()); got != "" {
			t.Errorf("%q: %q", none, got)
		}
	}
}

func TestNoticeWaitExits3WhenTheNoticeEndedWithoutAnAnswer(t *testing.T) {
	for reason, want := range map[string]int{"dismissed": 3, "withdrawn": 3, "replaced": 3, "over-cap": 3, "poster-gone": 3, "expired": 3, "answered": 3, "pressed": 3, "failed": 3, "ran-out": 3, "not-found": 1, "not-yours": 1} {
		c := &fakeCaller{answers: map[string][]string{"notice.waitAction": {`ERR:It ended|{"reason":"` + reason + `"}`}}}
		code, out, errOut := runNoticeTest(t, c, noticeTestEnv("", nil), "wait", "n-1")
		if code != want || out != "" || errOut == "" {
			t.Errorf("%s: exit %d (want %d) out %q err %q", reason, code, want, out, errOut)
		}
	}
}

func TestNoticeWait_AnotherTerminalsRound_SaysHowItEnded(t *testing.T) {
	f := newFakePQ(t, func(string, map[string]any) (any, map[string]any) {
		return nil, map[string]any{"code": -32000, "message": "No such round", "data": map[string]any{"reason": "not-found"}}
	})
	env := noticeTestEnv("", nil)
	env.getenv = f.env("tok")
	for reason, want := range map[string]int{"answered": 3, "poster-gone": 3, "not-yours": 1, "not-found": 1} {
		c := &fakeCaller{answers: map[string][]string{"notice.waitAction": {`ERR:Another terminal's|{"reason":"` + reason + `"}`}}}
		code, out, errOut := runNoticeTest(t, c, env, "wait", "q_abcdefghijklmnop")
		if code != want || out != "" || !strings.Contains(errOut, "Another terminal's") || c.last("notice.waitAction")["id"] != "q_abcdefghijklmnop" {
			t.Errorf("%s: exit %d (want %d) out %q err %q", reason, code, want, out, errOut)
		}
	}
}

func TestNoticeListClosedShowsHowEachEnded(t *testing.T) {
	list := func(notice string) *fakeCaller {
		return &fakeCaller{answers: map[string][]string{"notice.list": {`{"notices":[` + notice + `]}`}}}
	}
	c := list(`{"id":"n-1","kind":"action","title":"Ship it?","createdAt":"2026-12-04T12:00:00Z","readAt":"2026-12-04T12:01:00Z","ended":"poster-gone"}`)
	code, out, _ := runNoticeTest(t, c, noticeTestEnv("", nil), "list", "--all", "--closed")
	if code != 0 || !strings.Contains(out, "poster-gone") || c.last("notice.list")["closed"] != true {
		t.Fatalf("exit %d %q %v", code, out, c.last("notice.list"))
	}
	// A server that does not know the filter answers with the open ones.
	code, out, errOut := runNoticeTest(t, list(`{"id":"n-1","kind":"action","title":"Ship it?","createdAt":"2026-12-04T12:00:00Z"}`), noticeTestEnv("", nil), "list", "--all", "--closed")
	if code != 1 || out != "" || !strings.Contains(errOut, "too old") {
		t.Fatalf("exit %d %q %q", code, out, errOut)
	}
}

// notice.* carries the terminal's token: the daemon refuses a post with no-identity without it.
func TestNoticeMethodsCarryTheCallerToken(t *testing.T) {
	var mu sync.Mutex
	seen := map[string]any{}
	sock := serveMany(t, func(req map[string]any) []string {
		p, _ := req["params"].(map[string]any)
		mu.Lock()
		seen[req["method"].(string)] = p["callerToken"]
		mu.Unlock()
		return reply(req, `{}`)
	})
	c, err := Connect(sock)
	if err != nil {
		t.Fatal(err)
	}
	defer c.Close()
	c.token = "tok"
	methods := []string{"notice.post", "notice.list", "notice.withdraw", "notice.waitAction", "notice.takeOver"}
	for _, m := range methods {
		if _, err := c.Call(m, map[string]any{"x": 1}); err != nil {
			t.Fatalf("%s: %v", m, err)
		}
	}
	mu.Lock()
	defer mu.Unlock()
	for _, m := range methods {
		if seen[m] != "tok" {
			t.Errorf("%s must carry the token, got %v", m, seen[m])
		}
	}
}

func TestNoticePostWithOptionsIsAQuestion_AndBadQuestionsAreRefusedUnsent(t *testing.T) {
	c := &fakeCaller{answers: map[string][]string{"notice.post": {`{"notice":{"id":"n-2"}}`}}}
	code, out, errOut := runNoticeTest(t, c, noticeTestEnv("", nil), "post", "--title", "Which database?",
		"--option", "pg=Postgres:what prod runs", "--option", "sqlite=SQLite", "--recommend", "pg")
	if code != 0 || out != "n-2\n" {
		t.Fatalf("exit %d out %q err %q", code, out, errOut)
	}
	p := c.last("notice.post")
	if p["kind"] != "action" {
		t.Fatalf("a question is kind action: %v", p)
	}
	q, _ := p["question"].(map[string]any)
	opts, _ := q["options"].([]any)
	first, _ := func() (map[string]any, bool) {
		if len(opts) == 0 {
			return nil, false
		}
		m, ok := opts[0].(map[string]any)
		return m, ok
	}()
	rec, _ := q["recommended"].([]any)
	if len(opts) != 2 || first["id"] != "pg" || first["label"] != "Postgres" || first["detail"] != "what prod runs" ||
		len(rec) != 1 || rec[0] != "pg" || q["freeText"] != nil || q["multiple"] != nil {
		t.Fatalf("question %#v", p["question"])
	}

	for _, bad := range [][]string{
		{"post", "--title", "t", "--option", "a=A", "--recommend", "b"},
		{"post", "--title", "t", "--option", "a=A", "--multiple"},
		{"post", "--title", "t", "--option", "a=A", "--option", "b=B", "--recommend", "a", "--recommend", "b"},
		{"post", "--title", "t", "--option", "a=A", "--option", "a=Again"},
		{"post", "--title", "t", "--option", "bad id=A"},
		{"post", "--title", "t", "--kind", "update", "--ask"},
	} {
		before := len(c.calls)
		if code, _, _ := runNoticeTest(t, c, noticeTestEnv("", nil), bad...); code == 0 || len(c.calls) != before {
			t.Errorf("%v: must be refused before anything is sent", bad)
		}
	}
}

func TestNoticeWaitPrintsTheChosenOptions_AndTheUsersWordsWhereAScriptExpectsThem(t *testing.T) {
	both := `{"actionId":"answer","answer":{"choices":["pg"],"labels":["Postgres"],"text":"with pgvector","via":"event"}}`
	c := &fakeCaller{answers: map[string][]string{"notice.waitAction": {both, both,
		`{"actionId":"answer","answer":{"choices":[],"text":"yes, squash","via":"mailbox"}}`,
		`{"actionId":"deploy","at":"x"}`,
	}}}
	for i, want := range []string{"pg\n", "pg\nwith pgvector\n", "\nyes, squash\n", "deploy\n"} {
		args := []string{"wait", "n-1", "--timeout", "5s"}
		if i == 1 {
			args = append(args, "--free-text")
		}
		code, out, errOut := runNoticeTest(t, c, noticeTestEnv("", nil), args...)
		if code != 0 || out != want || (i == 0) != strings.Contains(errOut, "with pgvector") {
			t.Fatalf("exit %d out %q (want %q) err %q", code, out, want, errOut)
		}
	}
}

func TestNoticePostSendsScopeAndDemand_AndRefusesBadOnesUnsent(t *testing.T) {
	c := &fakeCaller{}
	code, _, errOut := runNoticeTest(t, c, noticeTestEnv("", nil), "post", "--title", "Disk 95% full", "--scope", "host", "--demand", "ambient")
	if code != 0 {
		t.Fatalf("exit %d: %s", code, errOut)
	}
	if p := c.last("notice.post"); p["scope"] != "host" || p["demand"] != "ambient" {
		t.Fatalf("params %v", p)
	}
	for _, bad := range [][]string{
		{"post", "--title", "x", "--scope", "galaxy"},
		{"post", "--title", "x", "--demand", "urgent"},
		{"post", "--title", "x", "--scope", "host", "--project", "app"},
	} {
		c := &fakeCaller{}
		if code, _, _ := runNoticeTest(t, c, noticeTestEnv("", nil), bad...); code == 0 || c.last("notice.post") != nil {
			t.Fatalf("%v: exit %d, sent %v", bad, code, c.last("notice.post"))
		}
	}
}

func TestNoticePostErrand_SendsThePlaceAndRefusesWhatIsNone(t *testing.T) {
	const run = "https://github.com/acme/web/actions/runs/7"
	c := &fakeCaller{answers: map[string][]string{"notice.post": {`{"notice":{"id":"n-1","errand":{"url":"` + run + `"}}}`, `{"notice":{"id":"n-2"}}`}}}
	code, out, errOut := runNoticeTest(t, c, noticeTestEnv("", nil), "post", "--title", "Approve 1.4", "--errand", run, "--until", "90m")
	if code != 0 || out != "n-1\n" || errOut != "" {
		t.Fatalf("exit %d out %q err %q", code, out, errOut)
	}
	p := c.last("notice.post")
	e, _ := p["errand"].(map[string]any)
	if e["url"] != run || e["until"] != "2026-12-04T13:30:00Z" || p["kind"] != "action" || p["demand"] != "blocked" || p["body"] != "<"+run+">" {
		t.Fatalf("params %v", p)
	}
	// An older server takes it as an ordinary notice, and that is said.
	if code, out, errOut := runNoticeTest(t, c, noticeTestEnv("", nil), "post", "--title", "Approve 1.4", "--errand", run); code != 0 || out != "n-2\n" || !strings.Contains(errOut, "too old") {
		t.Fatalf("exit %d out %q err %q", code, out, errOut)
	}
	for _, bad := range [][]string{
		{"post", "--title", "x", "--errand", "http://example.com/"},
		{"post", "--title", "x", "--errand", "https://github.com@example.com/"},
		{"post", "--title", "x", "--errand", ""},
		{"post", "--body", "x", "--errand", run},
		{"post", "--title", "x", "--errand", run, "--option", "a=A"},
		{"post", "--title", "x", "--errand", run, "--action", "a=A"},
		{"post", "--title", "x", "--errand", run, "--demand", "ambient"},
		{"post", "--title", "x", "--errand", run, "--until", "2020-01-01T00:00:00Z"},
		{"post", "--title", "x", "--errand", run, "--until", "soon"},
		{"post", "--title", "x", "--until", "90m"},
	} {
		c := &fakeCaller{}
		if code, _, _ := runNoticeTest(t, c, noticeTestEnv("", nil), bad...); code == 0 || c.last("notice.post") != nil {
			t.Errorf("%v: exit %d, sent %v", bad, code, c.last("notice.post"))
		}
	}
}
