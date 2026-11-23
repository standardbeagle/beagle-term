package main

import (
	"bytes"
	"encoding/base64"
	"encoding/json"
	"errors"
	"fmt"
	"strings"
	"testing"
)

// fakeDaemon answers pane.* / process.* the way the session server does, over one window @1 holding
// the leader %1 and a teammate %2. Every call is recorded.
type fakeDaemon struct {
	calls   []fakeCall
	panes   []paneRow
	inputs  []map[string]any
	holder  string // process.input refuses a caller that does not name it
	screens map[string][]string
	split   map[string]any // reply to pane.split
	fail    map[string]error
}

type fakeCall struct {
	Method string
	Params map[string]any
}

func intp(n int) *int       { return &n }
func strp(s string) *string { return &s }

func newFakeDaemon() *fakeDaemon {
	return &fakeDaemon{
		panes: []paneRow{
			{PaneID: "%1", Index: 0, ProcessID: "p1", Pid: intp(101), Command: "/usr/bin/bash", Cols: intp(120), Rows: intp(40), Cwd: strp("/home/u"), Active: true},
			{PaneID: "%2", Index: 1, ProcessID: "p2", Pid: intp(102), Command: "cat", Cols: intp(80), Rows: intp(24), Title: strp("researcher")},
		},
		screens: map[string][]string{},
		fail:    map[string]error{},
	}
}

func (f *fakeDaemon) Call(method string, params any) (json.RawMessage, error) {
	raw, _ := json.Marshal(params)
	var p map[string]any
	_ = json.Unmarshal(raw, &p)
	f.calls = append(f.calls, fakeCall{method, p})
	if err := f.fail[method]; err != nil {
		return nil, err
	}
	var result any = map[string]any{}
	switch method {
	case "pane.list":
		target, _ := p["target"].(string)
		focus := ""
		known := strings.HasPrefix(target, "@")
		for _, row := range f.panes {
			if row.PaneID == target {
				focus, known = row.PaneID, true
			}
		}
		if !known && target != "@1" {
			return nil, &RPCError{Code: -32602, Message: "can't find window", Data: json.RawMessage(`{"reason":"no-pane"}`)}
		}
		if focus == "" && len(f.panes) > 0 {
			focus = f.panes[0].PaneID
		}
		result = windowInfo{WindowID: "@1", Focus: focus, Panes: f.panes, DefaultShell: "/bin/bash"}
	case "pane.split":
		if f.split != nil {
			result = f.split
		} else {
			f.panes = append(f.panes, paneRow{PaneID: "%3", Index: len(f.panes), ProcessID: "p3", Command: "cat"})
			result = map[string]any{"paneId": "%3", "windowId": "@1", "processId": "p3"}
		}
	case "process.input":
		if f.holder != "" && p["force"] != f.holder {
			return nil, &RPCError{Code: -32602, Message: "Refused", Data: json.RawMessage(`{"holderClientId":"` + f.holder + `"}`)}
		}
		// Like ManagedProcess.WriteInput: data is base64, and anything else is refused. The
		// recorded input is the decoded text, which is what the tests compare.
		raw, err := base64.StdEncoding.DecodeString(fmt.Sprint(p["data"]))
		if err != nil {
			return nil, &RPCError{Code: -32602, Message: "Invalid base64 input"}
		}
		decoded := map[string]any{}
		for k, v := range p {
			decoded[k] = v
		}
		decoded["data"] = string(raw)
		f.inputs = append(f.inputs, decoded)
	case "process.preview":
		previews := map[string]any{}
		for id, lines := range f.screens {
			previews[id] = map[string]any{"screen": map[string]any{"lines": lines}}
		}
		result = map[string]any{"previews": previews}
	}
	out, _ := json.Marshal(result)
	return out, nil
}

func (f *fakeDaemon) methods() []string {
	var m []string
	for _, c := range f.calls {
		m = append(m, c.Method)
	}
	return m
}

func (f *fakeDaemon) last(method string) map[string]any {
	for i := len(f.calls) - 1; i >= 0; i-- {
		if f.calls[i].Method == method {
			return f.calls[i].Params
		}
	}
	return nil
}

func runTmux(t *testing.T, d *fakeDaemon, args ...string) (code int, passthrough bool, out, errOut string) {
	t.Helper()
	var o, e bytes.Buffer
	env := map[string]string{"TMUX_PANE": "%1", "TMUX": "/x/tmux-shim/default,1,0"}
	r := &tmuxRun{
		daemon: func() (tmuxCaller, error) { return d, nil },
		env:    func(k string) string { return env[k] },
		cwd:    func() (string, error) { return "/work", nil },
		out:    &o,
		errOut: &e,
	}
	code, passthrough = r.run(args)
	return code, passthrough, o.String(), e.String()
}

func TestIsTmuxName(t *testing.T) {
	for _, yes := range []string{"tmux", "/opt/x/tmux-shim/tmux", `C:\app\tmux-shim\tmux.exe`, "TMUX.EXE"} {
		if !isTmuxName(yes) {
			t.Errorf("isTmuxName(%q) = false", yes)
		}
	}
	for _, no := range []string{"beaglectl", "beaglectl.exe", "tmux2", "/usr/bin/tmuxinator"} {
		if isTmuxName(no) {
			t.Errorf("isTmuxName(%q) = true", no)
		}
	}
}

func TestVersionNeedsNoDaemon(t *testing.T) {
	d := newFakeDaemon()
	code, _, out, _ := runTmux(t, d, "-V")
	if code != 0 || strings.TrimSpace(out) != fakeTmuxVersion {
		t.Fatalf("code=%d out=%q", code, out)
	}
	if len(d.calls) != 0 {
		t.Fatalf("calls: %v", d.methods())
	}
}

func TestPassthroughForAPerson(t *testing.T) {
	for _, args := range [][]string{{}, {"new-session", "-s", "x"}, {"attach"}, {"-S", "/tmp/s", "a"}, {"-u"}} {
		_, passthrough, _, _ := runTmux(t, newFakeDaemon(), args...)
		if !passthrough {
			t.Errorf("%v should go to the real tmux", args)
		}
	}
	if _, passthrough, _, _ := runTmux(t, newFakeDaemon(), "list-panes"); passthrough {
		t.Error("list-panes is ours")
	}
}

func TestGlobalFlagsTakeTheirValues(t *testing.T) {
	d := newFakeDaemon()
	// Claude Code passes the socket from $TMUX back as -S; -L/-f also take a value.
	code, _, out, errOut := runTmux(t, d, "-S", "/x/tmux-shim/default", "-L", "name", "display-message", "-p", "#{pane_id}")
	if code != 0 || strings.TrimSpace(out) != "%1" {
		t.Fatalf("code=%d out=%q err=%q", code, out, errOut)
	}
}

func TestSplitTmuxCommands(t *testing.T) {
	got := splitTmuxCommands([]string{"select-pane", "-T", "a", ";", "set", "-p", "x", `y\;`, "lsp", `\;`, "display", "-p", "z"})
	want := [][]string{{"select-pane", "-T", "a"}, {"set", "-p", "x", "y"}, {"lsp"}, {"display", "-p", "z"}}
	if len(got) != len(want) {
		t.Fatalf("got %q", got)
	}
	for i := range want {
		if strings.Join(got[i], " ") != strings.Join(want[i], " ") {
			t.Errorf("command %d = %q want %q", i, got[i], want[i])
		}
	}
	if splitTmuxCommands(nil) != nil {
		t.Error("no args, no commands")
	}
}

func TestChainRunsEachCommandAndStopsOnFailure(t *testing.T) {
	d := newFakeDaemon()
	code, _, out, _ := runTmux(t, d, "display", "-p", "#D", ";", "display", "-p", "#{window_id}")
	if code != 0 || out != "%1\n@1\n" {
		t.Fatalf("code=%d out=%q", code, out)
	}
	code, _, out, errOut := runTmux(t, newFakeDaemon(), "bogus-command", ";", "display", "-p", "#D")
	if code == 0 || out != "" || !strings.Contains(errOut, "unknown command: bogus-command") {
		t.Fatalf("code=%d out=%q err=%q", code, out, errOut)
	}
}

func TestParseTmuxOpts(t *testing.T) {
	o := parseTmuxOpts([]string{"-dh", "-t", "%4", "-l70%", "-P", "-F", "#{pane_id}", "--", "cat", "-n"}, "tlpcFe")
	if !o.flags['d'] || !o.flags['h'] || !o.flags['P'] {
		t.Errorf("flags %v", o.flags)
	}
	if o.vals['t'] != "%4" || o.vals['l'] != "70%" || o.vals['F'] != "#{pane_id}" {
		t.Errorf("vals %v", o.vals)
	}
	if strings.Join(o.rest, " ") != "cat -n" {
		t.Errorf("rest %q", o.rest)
	}
	// The first non-option ends the options; a lone "-" is an argument.
	o = parseTmuxOpts([]string{"-t", "%1", "echo", "-n", "hi"}, "t")
	if strings.Join(o.rest, " ") != "echo -n hi" {
		t.Errorf("rest %q", o.rest)
	}
	o = parseTmuxOpts([]string{"-e", "A=1", "-e", "B=2"}, "e")
	if strings.Join(o.multi['e'], ",") != "A=1,B=2" {
		t.Errorf("multi %v", o.multi)
	}
}

func TestPaneTargets(t *testing.T) {
	d := newFakeDaemon()
	r := &tmuxRun{conn: d, env: func(k string) string {
		if k == "TMUX_PANE" {
			return "%1"
		}
		return ""
	}}
	cases := map[string]string{
		"": "%1", ".": "%1", "%7": "%7", "@1": "@1",
		"beagle:1.1": "%2", "1.0": "%1", ":1": "@1", "beagle:": "%1", "1": "%2", "beagle:@1.%2": "%2",
	}
	for in, want := range cases {
		got, err := r.paneTarget(in)
		if err != nil || got != want {
			t.Errorf("paneTarget(%q) = %q, %v want %q", in, got, err, want)
		}
	}
	for _, bad := range []string{"beagle:x.0", "1.9", "1.z"} {
		if got, err := r.paneTarget(bad); err == nil {
			t.Errorf("paneTarget(%q) = %q, want an error", bad, got)
		}
	}
	none := &tmuxRun{conn: d, env: func(string) string { return "" }}
	if _, err := none.paneTarget(""); err == nil || !strings.Contains(err.Error(), "TMUX_PANE") {
		t.Errorf("no current pane: %v", err)
	}
}

func TestExpandFormat(t *testing.T) {
	vars := map[string]string{
		"pane_id": "%2", "pane_active": "1", "pane_dead": "0", "session_name": "beagle", "window_index": "1",
		"pane_index": "0", "window_name": "bash", "pane_title": "lead",
	}
	cases := map[string]string{
		"#{pane_id}":                            "%2",
		"#{pane_id}#{?pane_active, (active),}":  "%2 (active)",
		"#{?pane_dead,dead,alive}":              "alive",
		"#{?pane_active,#{pane_title},none}":    "lead",
		"#S:#I.#P #D #W #T":                     "beagle:1.0 %2 bash lead",
		"100## #{unknown_var}x":                 "100# x",
		"#{?pane_dead,yes}":                     "",
		"#{?pane_active,a #{session_name} b,c}": "a beagle b",
		"trailing #":                            "trailing #",
		"#{unterminated":                        "#{unterminated",
		"#{?pane_active,#{?pane_dead,x,y},z}":   "y",
		"#Z stays":                              "#Z stays",
	}
	for in, want := range cases {
		if got := expandFormat(in, vars); got != want {
			t.Errorf("expandFormat(%q) = %q want %q", in, got, want)
		}
	}
}

func TestDisplayMessage(t *testing.T) {
	d := newFakeDaemon()
	code, _, out, _ := runTmux(t, d, "display-message", "-p", "#{window_id}")
	if code != 0 || out != "@1\n" {
		t.Fatalf("code=%d out=%q", code, out)
	}
	if got := d.last("pane.list")["target"]; got != "%1" {
		t.Errorf("target = %v, want the caller's pane", got)
	}
	// -F, and -t naming another pane.
	_, _, out, _ = runTmux(t, d, "display", "-p", "-t", "%2", "-F", "#{pane_index} #{pane_title} #{pane_current_command} #{pane_width}x#{pane_height}")
	if out != "1 researcher cat 80x24\n" {
		t.Errorf("out=%q", out)
	}
	// Session-only formats need no daemon.
	quiet := newFakeDaemon()
	_, _, out, _ = runTmux(t, quiet, "display", "-p", "#S")
	if out != "beagle\n" || len(quiet.calls) != 0 {
		t.Errorf("out=%q calls=%v", out, quiet.methods())
	}
	// Without -p it is a status-line message: nothing printed, nothing asked.
	_, _, out, _ = runTmux(t, quiet, "display-message", "hello")
	if out != "" || len(quiet.calls) != 0 {
		t.Errorf("out=%q calls=%v", out, quiet.methods())
	}
}

func TestListPanesLeaderFirst(t *testing.T) {
	d := newFakeDaemon()
	code, _, out, _ := runTmux(t, d, "list-panes", "-t", "@1", "-F", "#{pane_id}")
	if code != 0 || out != "%1\n%2\n" {
		t.Fatalf("code=%d out=%q", code, out)
	}
	_, _, out, _ = runTmux(t, d, "lsp")
	want := "0: [120x40] %1 (active)\n1: [80x24] %2\n"
	if out != want {
		t.Errorf("default format:\n%q\nwant\n%q", out, want)
	}
}

func TestSplitWindowPrintsTheNewPane(t *testing.T) {
	d := newFakeDaemon()
	code, _, out, errOut := runTmux(t, d, "split-window", "-d", "-t", "%1", "-h", "-l", "70%", "-P", "-F", "#{pane_id}", "--", "cat")
	if code != 0 || out != "%3\n" {
		t.Fatalf("code=%d out=%q err=%q", code, out, errOut)
	}
	split := d.last("pane.split")
	if split["target"] != "%1" || split["cwd"] != "/work" {
		t.Errorf("split params %v", split)
	}
	if argv, _ := split["argv"].([]any); len(argv) != 1 || argv[0] != "cat" {
		t.Errorf("argv %v", split["argv"])
	}
	// The format is expanded against the NEW pane.
	if got := d.last("pane.list")["target"]; got != "%3" {
		t.Errorf("format read from %v", got)
	}
}

func TestSplitWindowWithoutPrintIsQuietAndTakesStartDir(t *testing.T) {
	d := newFakeDaemon()
	code, _, out, _ := runTmux(t, d, "splitw", "-c", "/repo", "claude", "--x")
	if code != 0 || out != "" {
		t.Fatalf("code=%d out=%q", code, out)
	}
	split := d.last("pane.split")
	if split["cwd"] != "/repo" || split["target"] != "%1" {
		t.Errorf("split params %v", split)
	}
	if argv, _ := split["argv"].([]any); len(argv) != 2 {
		t.Errorf("argv %v", split["argv"])
	}
	if !strings.Contains(strings.Join(d.methods(), ","), "pane.split") || d.last("pane.list") != nil {
		t.Errorf("calls %v", d.methods())
	}
	// -P alone prints tmux's default session:window.pane.
	d = newFakeDaemon()
	_, _, out, _ = runTmux(t, d, "split-window", "-P")
	if out != "beagle:1.2\n" {
		t.Errorf("out=%q", out)
	}
}

func TestSplitWindowUnknownPane(t *testing.T) {
	d := newFakeDaemon()
	d.fail["pane.split"] = &RPCError{Code: -32602, Message: "can't find pane", Data: json.RawMessage(`{"reason":"no-pane"}`)}
	code, _, _, errOut := runTmux(t, d, "split-window", "-t", "%9")
	if code == 0 || strings.TrimSpace(errOut) != "can't find pane: %9" {
		t.Fatalf("code=%d err=%q", code, errOut)
	}
}

func TestRespawnPane(t *testing.T) {
	d := newFakeDaemon()
	code, _, _, _ := runTmux(t, d, "respawn-pane", "-k", "-t", "%2", "--", "cd /w && env A=b claude --agent x")
	if code != 0 {
		t.Fatalf("code=%d", code)
	}
	p := d.last("pane.respawn")
	if p["target"] != "%2" || p["kill"] != true {
		t.Errorf("params %v", p)
	}
	if argv, _ := p["argv"].([]any); len(argv) != 1 || argv[0] != "cd /w && env A=b claude --agent x" {
		t.Errorf("argv %v", p["argv"])
	}
	d.fail["pane.respawn"] = &RPCError{Code: -32602, Message: "pane still active", Data: json.RawMessage(`{"reason":"pane-active"}`)}
	code, _, _, errOut := runTmux(t, d, "respawnp", "-t", "%2", "bash")
	if code == 0 || !strings.Contains(errOut, "pane %2 still active") {
		t.Errorf("code=%d err=%q", code, errOut)
	}
}

func TestSendKeysTranslatesKeyNames(t *testing.T) {
	d := newFakeDaemon()
	code, _, _, errOut := runTmux(t, d, "send-keys", "-t", "%2", "echo hi", "Enter", "C-c", "M-x", "Up", "a")
	if code != 0 {
		t.Fatalf("code=%d err=%q", code, errOut)
	}
	in := d.inputs[0]
	if in["processId"] != "p2" || in["data"] != "echo hi\r\x03\x1bx\x1b[Aa" {
		t.Errorf("input %q", in)
	}
	// -l is literal; -H is hex; -N repeats.
	d = newFakeDaemon()
	runTmux(t, d, "send-keys", "-l", "Enter")
	runTmux(t, d, "send", "-H", "41", "0d")
	runTmux(t, d, "send", "-N", "3", "x")
	got := []any{d.inputs[0]["data"], d.inputs[1]["data"], d.inputs[2]["data"]}
	if got[0] != "Enter" || got[1] != "A\r" || got[2] != "xxx" {
		t.Errorf("inputs %q", got)
	}
	if d.inputs[0]["processId"] != "p1" {
		t.Errorf("no -t types into the caller's pane: %v", d.inputs[0])
	}
}

func TestTmuxKey(t *testing.T) {
	cases := map[string]string{
		"Enter": "\r", "ESCAPE": "\x1b", "C-a": "\x01", "c-z": "\x1a", "C-[": "\x1b", "C-Space": "\x00", "C-?": "\x7f",
		"BSpace": "\x7f", "F1": "\x1bOP", "F12": "\x1b[24~", "M-Enter": "\x1b\r", "PageUp": "\x1b[5~", "BTab": "\x1b[Z",
	}
	for in, want := range cases {
		if got, ok := tmuxKey(in); !ok || got != want {
			t.Errorf("tmuxKey(%q) = %q,%v want %q", in, got, ok, want)
		}
	}
	for _, literal := range []string{"a", "", "hello", "C-", "C-ab"} {
		if _, ok := tmuxKey(literal); ok {
			t.Errorf("tmuxKey(%q) should be literal", literal)
		}
	}
}

func TestSendKeysRetriesNamingTheHolder(t *testing.T) {
	d := newFakeDaemon()
	d.holder = "gui-client"
	code, _, _, errOut := runTmux(t, d, "send-keys", "-t", "%1", "ls", "Enter")
	if code != 0 {
		t.Fatalf("code=%d err=%q", code, errOut)
	}
	var inputs []map[string]any
	for _, c := range d.calls {
		if c.Method == "process.input" {
			inputs = append(inputs, c.Params)
		}
	}
	if len(inputs) != 2 || inputs[0]["force"] != nil || inputs[1]["force"] != "gui-client" {
		t.Fatalf("input calls %v", inputs)
	}
	// A refusal without a holder is reported, not retried.
	d = newFakeDaemon()
	d.fail["process.input"] = errors.New("boom")
	code, _, _, errOut = runTmux(t, d, "send-keys", "x")
	if code == 0 || !strings.Contains(errOut, "boom") {
		t.Errorf("code=%d err=%q", code, errOut)
	}
}

func TestCapturePane(t *testing.T) {
	d := newFakeDaemon()
	d.screens["p2"] = []string{"$ echo hi", "hi", "", ""}
	code, _, out, _ := runTmux(t, d, "capture-pane", "-p", "-t", "%2")
	if code != 0 || out != "$ echo hi\nhi\n" {
		t.Fatalf("code=%d out=%q", code, out)
	}
	if ids, _ := d.last("process.preview")["processIds"].([]any); len(ids) != 1 || ids[0] != "p2" {
		t.Errorf("preview params %v", d.last("process.preview"))
	}
	// Without -p it goes to a paste buffer nobody reads.
	_, _, out, _ = runTmux(t, d, "capturep", "-t", "%2")
	if out != "" {
		t.Errorf("out=%q", out)
	}
	code, _, _, errOut := runTmux(t, d, "capture-pane", "-p", "-t", "%1")
	if code == 0 || !strings.Contains(errOut, "can't capture pane") {
		t.Errorf("no preview for p1: code=%d err=%q", code, errOut)
	}
}

func TestKillPane(t *testing.T) {
	d := newFakeDaemon()
	if code, _, _, _ := runTmux(t, d, "kill-pane", "-t", "%2"); code != 0 {
		t.Fatalf("code=%d", code)
	}
	if d.last("pane.kill")["target"] != "%2" {
		t.Errorf("kill %v", d.last("pane.kill"))
	}
	// -a: every pane but the target.
	d = newFakeDaemon()
	d.panes = append(d.panes, paneRow{PaneID: "%3", Index: 2, ProcessID: "p3"})
	runTmux(t, d, "killp", "-a", "-t", "%1")
	var killed []string
	for _, c := range d.calls {
		if c.Method == "pane.kill" {
			killed = append(killed, c.Params["target"].(string))
		}
	}
	if strings.Join(killed, ",") != "%2,%3" {
		t.Errorf("killed %v", killed)
	}
}

func TestSelectPaneTitleAndShowOptions(t *testing.T) {
	d := newFakeDaemon()
	runTmux(t, d, "select-pane", "-t", "%2", "-T", "tester")
	if p := d.last("pane.setTitle"); p["target"] != "%2" || p["title"] != "tester" {
		t.Errorf("setTitle %v", p)
	}
	// Focus without a title is the window's business: nothing asked.
	q := newFakeDaemon()
	runTmux(t, q, "select-pane", "-t", "%2")
	if len(q.calls) != 0 {
		t.Errorf("calls %v", q.methods())
	}
	code, _, out, _ := runTmux(t, d, "show-options", "-Av", "-t", "%2", "default-shell")
	if code != 0 || out != "/bin/bash\n" {
		t.Errorf("code=%d out=%q", code, out)
	}
	_, _, out, _ = runTmux(t, d, "show", "-g", "default-shell")
	if out != "default-shell /bin/bash\n" {
		t.Errorf("out=%q", out)
	}
}

func TestCosmeticsAreNoOps(t *testing.T) {
	d := newFakeDaemon()
	for _, args := range [][]string{
		{"set-option", "-p", "-t", "%2", "remain-on-exit", "failed"},
		{"select-layout", "-t", "@1", "main-vertical"},
		{"resize-pane", "-t", "%2", "-x", "30%"},
		{"has-session"},
		{"set", "-w", "pane-border-status", "top"},
	} {
		if code, _, _, errOut := runTmux(t, d, args...); code != 0 {
			t.Errorf("%v: code=%d err=%q", args, code, errOut)
		}
	}
	if len(d.calls) != 0 {
		t.Errorf("calls %v", d.methods())
	}
}

func TestDaemonUnreachable(t *testing.T) {
	var e bytes.Buffer
	r := &tmuxRun{
		daemon: func() (tmuxCaller, error) { return nil, errors.New("no session server") },
		env:    func(k string) string { return map[string]string{"TMUX_PANE": "%1"}[k] },
		cwd:    func() (string, error) { return "/", nil },
		out:    &bytes.Buffer{},
		errOut: &e,
	}
	if code, _ := r.run([]string{"list-panes"}); code == 0 || !strings.Contains(e.String(), "no session server") {
		t.Fatalf("code=%d err=%q", code, e.String())
	}
}
