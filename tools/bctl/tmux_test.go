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
	dropped bool // process.input left a stopped program's signal keys out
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
		known := strings.HasPrefix(target, "@") || strings.HasPrefix(target, "~") || target == "fleet" || target == "%5"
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
	case "pane.kill":
		if p["others"] == true {
			// The daemon picks the set: here it kept the leader.
			result = map[string]any{"killed": []string{"%2"}, "kept": []map[string]any{{"paneId": "%1", "reason": "leader"}}}
		}
	case "pane.newWindow":
		result = map[string]any{"paneId": "%5", "windowId": "@5", "processId": "p5", "desktopId": "desk-5"}
	case "pane.break":
		result = map[string]any{"paneId": "%2", "windowId": "@2", "desktopId": "desk-2"}
	case "pane.windows":
		result = map[string]any{"windows": []map[string]any{
			{"windowId": "@1", "index": 0, "name": "Main", "panes": 2, "activePaneId": "%1", "current": true},
			{"windowId": "@5", "index": 1, "name": "fleet", "panes": 6, "activePaneId": "%5", "current": false},
		}}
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
		if f.dropped {
			result = map[string]any{"written": true, "signalKeysDropped": true}
		}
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
	for _, no := range []string{"bctl", "bctl.exe", "tmux2", "/usr/bin/tmuxinator"} {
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
	for _, args := range [][]string{{}, {"new-session", "-s", "x"}, {"attach"}, {"-S", "/work/s", "a"}, {"-u"}} {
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
	// Claude Code passes the socket from $TMUX back as -S; -L (our socket's name) and -f also take a value.
	code, _, out, errOut := runTmux(t, d, "-S", "/x/tmux-shim/default", "-L", "default", "-f", "/dev/null", "display-message", "-p", "#{pane_id}")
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
	// No -t: the session's current pane, as the daemon sees it from ours.
	if split["cwd"] != "/repo" || split["target"] != "~%1" {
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

// Typed at a stopped program: the text went in, its Ctrl+C did not, and the caller is told.
func TestSendKeysSaysWhichKeysAStoppedProgramDidNotGet(t *testing.T) {
	d := newFakeDaemon()
	d.dropped = true
	code, _, _, errOut := runTmux(t, d, "send-keys", "-t", "%2", "x", "C-c")
	if code != 0 || !strings.Contains(errOut, "the program is stopped") {
		t.Fatalf("code=%d err=%q", code, errOut)
	}
	d.dropped = false
	if _, _, _, errOut = runTmux(t, d, "send-keys", "-t", "%2", "x"); errOut != "" {
		t.Errorf("err=%q", errOut)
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

// The daemon decides who may type into a pane (its own session's panes pass whoever holds them); a
// refusal is the shim's answer, never retried with the holder id the refusal printed.
func TestSendKeysNeverForcesPastAHolder(t *testing.T) {
	d := newFakeDaemon()
	d.holder = "agent-client"
	code, _, _, errOut := runTmux(t, d, "send-keys", "-t", "%1", "ls", "Enter")
	if code == 0 || !strings.Contains(errOut, "Refused") {
		t.Fatalf("code=%d err=%q", code, errOut)
	}
	var inputs []map[string]any
	for _, c := range d.calls {
		if c.Method == "process.input" {
			inputs = append(inputs, c.Params)
		}
	}
	if len(inputs) != 1 || inputs[0]["force"] != nil {
		t.Fatalf("input calls %v", inputs)
	}
	// Any other refusal is reported the same way.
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
	// The caller's pane goes with it: the daemon decides what this pane may end.
	if p := d.last("pane.kill"); p["target"] != "%2" || p["caller"] != "%1" || p["others"] != nil {
		t.Errorf("kill %v", p)
	}
	// -a: ONE call; the daemon picks the rest of the target's window and says what it kept.
	d = newFakeDaemon()
	d.panes = append(d.panes, paneRow{PaneID: "%3", Index: 2, ProcessID: "p3"})
	code, _, _, errOut := runTmux(t, d, "killp", "-a", "-t", "%2")
	if code != 0 {
		t.Fatalf("code=%d err=%q", code, errOut)
	}
	if got := d.methods(); strings.Join(got, ",") != "pane.kill" {
		t.Errorf("calls %v", got)
	}
	if p := d.last("pane.kill"); p["target"] != "%2" || p["others"] != true {
		t.Errorf("kill -a %v", p)
	}
	if !strings.Contains(errOut, "kept %1 (the window's leader)") {
		t.Errorf("err=%q", errOut)
	}
}

func TestKillAndRespawnWithNoTarget_MeanTheSessionsCurrentPane(t *testing.T) {
	// The daemon resolves "~%1" (the current pane as seen from %1), as for split-window: after a
	// split, a bare kill-pane ends the new pane, not the caller.
	d := newFakeDaemon()
	runTmux(t, d, "kill-pane")
	if p := d.last("pane.kill"); p["target"] != "~%1" {
		t.Errorf("bare kill %v", p)
	}
	d = newFakeDaemon()
	runTmux(t, d, "respawn-pane", "-k")
	if p := d.last("pane.respawn"); p["target"] != "~%1" {
		t.Errorf("bare respawn %v", p)
	}
	d = newFakeDaemon()
	runTmux(t, d, "split-window", ";", "kill-pane")
	if p := d.last("pane.kill"); p["target"] != "%3" {
		t.Errorf("split; kill-pane killed %v, want the new pane", p)
	}
}

func TestKillPaneRefusal_SaysWhy(t *testing.T) {
	d := newFakeDaemon()
	d.fail["pane.kill"] = &RPCError{Code: -32602, Message: "Refused: that pane is in another session",
		Data: json.RawMessage(`{"reason":"other-session","target":"%7","holderClientId":"c9"}`)}
	code, _, _, errOut := runTmux(t, d, "kill-pane", "-t", "%7")
	if code == 0 || !strings.Contains(errOut, "refused: pane %7: it is in another session") {
		t.Errorf("code=%d err=%q", code, errOut)
	}
}

func TestANamedServer_IsNeverBeagleTerms(t *testing.T) {
	// `tmux -L test kill-pane -t %1` is meant for the script's own tmux server, never BeagleTerm's %1.
	for _, args := range [][]string{
		{"-L", "test", "kill-pane", "-t", "%1"}, {"-Ltest", "kill-pane"}, {"-S", "/work/s", "send-keys", "x"},
	} {
		d := newFakeDaemon()
		_, passthrough, _, _ := runTmux(t, d, args...)
		if !passthrough || len(d.calls) != 0 {
			t.Errorf("%v: passthrough=%v calls=%v", args, passthrough, d.methods())
		}
	}
}

func TestSelectPaneTitleAndShowOptions(t *testing.T) {
	d := newFakeDaemon()
	runTmux(t, d, "select-pane", "-t", "%2", "-T", "tester")
	if p := d.last("pane.setTitle"); p["target"] != "%2" || p["title"] != "tester" {
		t.Errorf("setTitle %v", p)
	}
	// Focus is relayed to the window, which moves the keyboard there.
	q := newFakeDaemon()
	runTmux(t, q, "select-pane", "-t", "%2")
	if p := q.last("pane.layout"); p["target"] != "%2" || p["op"] != "focus" {
		t.Errorf("focus %v (calls %v)", p, q.methods())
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
		{"select-layout", "-t", "@1"},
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

// ---- layout and windows (tmux_layout.go) --------------------------------------------------------

func TestSplitWindowPlacement(t *testing.T) {
	cases := []struct {
		args []string
		want map[string]any
	}{
		{[]string{"split-window", "-t", "%1"}, map[string]any{"dir": "v"}},
		{[]string{"split-window", "-h", "-t", "%1", "-p", "30"}, map[string]any{"dir": "h", "percent": float64(30)}},
		{[]string{"split-window", "-v", "-b", "-f", "-t", "%1", "-l", "25%"}, map[string]any{"dir": "v", "before": true, "full": true, "percent": float64(25)}},
		// -l in cells is a share of the target: 30 of %1's 120 columns.
		{[]string{"split-window", "-h", "-t", "%1", "-l", "30"}, map[string]any{"dir": "h", "percent": float64(25)}},
		{[]string{"split-window", "-d", "-t", "%1"}, map[string]any{"detached": true}},
	}
	for _, c := range cases {
		d := newFakeDaemon()
		if code, _, _, errOut := runTmux(t, d, c.args...); code != 0 {
			t.Fatalf("%v: code=%d err=%q", c.args, code, errOut)
		}
		got := d.last("pane.split")
		for k, v := range c.want {
			if got[k] != v {
				t.Errorf("%v: %s=%v want %v (%v)", c.args, k, got[k], v, got)
			}
		}
	}
	for _, bad := range [][]string{
		{"split-window", "-p", "150"}, {"split-window", "-l", "x"}, {"split-window", "-I"},
	} {
		d := newFakeDaemon()
		if code, _, _, errOut := runTmux(t, d, bad...); code == 0 || errOut == "" {
			t.Errorf("%v: code=%d err=%q", bad, code, errOut)
		}
		if d.last("pane.split") != nil {
			t.Errorf("%v: split anyway", bad)
		}
	}
}

func TestTheFleetScript(t *testing.T) {
	// new-window -n fleet htop; split-window -t fleet …; select-pane -T web; select-layout -t fleet tiled
	d := newFakeDaemon()
	code, _, _, errOut := runTmux(t, d, "new-window", "-n", "fleet", "htop", ";",
		"split-window", "-t", "fleet", "ssh -tt web htop", ";", "select-pane", "-T", "web", ";",
		"select-layout", "-t", "fleet", "tiled")
	if code != 0 {
		t.Fatalf("code=%d err=%q", code, errOut)
	}
	nw := d.last("pane.newWindow")
	if nw["name"] != "fleet" || nw["target"] != "~%1" || nw["detached"] != false {
		t.Errorf("newWindow %v", nw)
	}
	if argv, _ := nw["argv"].([]any); len(argv) != 1 || argv[0] != "htop" {
		t.Errorf("argv %v", nw["argv"])
	}
	if p := d.last("pane.split"); p["target"] != "fleet" {
		t.Errorf("split %v", p)
	}
	// The title lands on the pane the split opened, not on the caller.
	if p := d.last("pane.setTitle"); p["target"] != "%3" || p["title"] != "web" {
		t.Errorf("setTitle %v", p)
	}
	if p := d.last("pane.layout"); p["target"] != "fleet" || p["op"] != "select-layout" || p["layout"] != "tiled" {
		t.Errorf("layout %v", p)
	}
}

func TestSelectPaneWithNoTargetInANewInvocation_AsksForTheCurrentPane(t *testing.T) {
	d := newFakeDaemon()
	runTmux(t, d, "select-pane", "-T", "db")
	if p := d.last("pane.setTitle"); p["target"] != "~%1" {
		t.Errorf("setTitle %v", p)
	}
	if d.last("pane.layout") != nil {
		t.Errorf("a title alone moved focus: %v", d.methods())
	}
}

func TestNewSessionDetached_IsANewWindow_AndAttachedIsTheRealTmux(t *testing.T) {
	d := newFakeDaemon()
	code, pass, out, _ := runTmux(t, d, "new-session", "-d", "-s", "work", "-P", "-F", "#{pane_id}")
	if code != 0 || pass {
		t.Fatalf("code=%d passthrough=%v", code, pass)
	}
	if p := d.last("pane.newWindow"); p["name"] != "work" || p["detached"] != true {
		t.Errorf("newWindow %v", p)
	}
	// -P reads the format from the new pane.
	if out == "" || d.last("pane.list")["target"] != "%5" {
		t.Errorf("out=%q list=%v", out, d.last("pane.list"))
	}
	if _, pass, _, _ := runTmux(t, newFakeDaemon(), "new-session", "-s", "x"); !pass {
		t.Errorf("attached new-session should go to the real tmux")
	}
}

func TestLayoutCommands(t *testing.T) {
	cases := []struct {
		args []string
		want map[string]any
	}{
		{[]string{"select-layout", "-t", "@1", "even-h"}, map[string]any{"op": "select-layout", "layout": "even-horizontal", "target": "@1"}},
		{[]string{"select-layout", "main-v"}, map[string]any{"op": "select-layout", "layout": "main-vertical", "target": "~%1"}},
		{[]string{"select-pane", "-L"}, map[string]any{"op": "select-dir", "direction": "L"}},
		{[]string{"select-pane", "-t", "%2", "-D"}, map[string]any{"op": "select-dir", "direction": "D", "target": "%2"}},
		{[]string{"resize-pane", "-Z", "-t", "%2"}, map[string]any{"op": "zoom", "target": "%2"}},
		{[]string{"resize-pane", "-t", "%2", "-x", "30%"}, map[string]any{"op": "resize-to", "axis": "x", "percent": float64(30)}},
		{[]string{"resize-pane", "-t", "%2", "-y", "12"}, map[string]any{"op": "resize-to", "axis": "y", "cells": float64(12)}},
		{[]string{"resize-pane", "-t", "%2", "-R", "5"}, map[string]any{"op": "resize", "direction": "R", "cells": float64(5)}},
		{[]string{"resize-pane", "-U"}, map[string]any{"op": "resize", "direction": "U", "cells": float64(1)}},
		{[]string{"swap-pane", "-s", "%1", "-t", "%2"}, map[string]any{"op": "swap", "target": "%1", "other": "%2"}},
		{[]string{"swap-pane", "-D", "-t", "%1"}, map[string]any{"op": "swap", "target": "%1", "other": "%2"}},
		{[]string{"swap-pane", "-U", "-t", "%1"}, map[string]any{"op": "swap", "target": "%1", "other": "%2"}},
	}
	for _, c := range cases {
		d := newFakeDaemon()
		if code, _, _, errOut := runTmux(t, d, c.args...); code != 0 {
			t.Fatalf("%v: code=%d err=%q", c.args, code, errOut)
		}
		got := d.last("pane.layout")
		for k, v := range c.want {
			if got[k] != v {
				t.Errorf("%v: %s=%v want %v (%v)", c.args, k, got[k], v, got)
			}
		}
	}
}

func TestLayoutCommandsTmuxWouldRefuse(t *testing.T) {
	for args, want := range map[string]string{
		"select-layout spiral":        "invalid layout: spiral",
		"select-layout main":          "ambiguous layout: main",
		"select-layout -E":            "select-layout -E: not supported by BeagleTerm's tmux",
		"select-pane -m":              "select-pane -m: not supported by BeagleTerm's tmux",
		"resize-pane -M":              "resize-pane -M: not supported by BeagleTerm's tmux",
		"resize-pane -x wide":         "width is invalid: wide",
		"resize-pane -L x":            "adjustment is invalid: x",
		"swap-pane -t %1":             "swap-pane: no source pane (give -s, -D or -U)",
		"join-pane -t %1":             "join-pane: no source pane (give -s; BeagleTerm's tmux has no marked pane)",
		"break-pane -a":               "break-pane -a: not supported by BeagleTerm's tmux",
		"rename-window":               "rename-window: a name is required",
		"select-layout bb62,159x48,0": "invalid layout: bb62,159x48,0 (BeagleTerm's tmux takes the preset layouts, not a layout string)",
	} {
		d := newFakeDaemon()
		code, _, _, errOut := runTmux(t, d, strings.Fields(args)...)
		if code == 0 || strings.TrimSpace(errOut) != want {
			t.Errorf("%s: code=%d err=%q want %q", args, code, errOut, want)
		}
		if d.last("pane.layout") != nil || d.last("pane.join") != nil || d.last("pane.break") != nil {
			t.Errorf("%s: relayed anyway: %v", args, d.methods())
		}
	}
}

func TestBreakAndJoinPane(t *testing.T) {
	d := newFakeDaemon()
	code, _, out, errOut := runTmux(t, d, "break-pane", "-d", "-s", "%2", "-n", "solo", "-P", "-F", "#{pane_id}")
	if code != 0 || out != "%2\n" {
		t.Fatalf("code=%d out=%q err=%q", code, out, errOut)
	}
	if p := d.last("pane.break"); p["target"] != "%2" || p["name"] != "solo" || p["detached"] != true {
		t.Errorf("break %v", p)
	}
	d.fail["pane.break"] = &RPCError{Code: -32602, Message: "can't break with only one pane", Data: json.RawMessage(`{"reason":"one-pane"}`)}
	if code, _, _, errOut := runTmux(t, d, "break-pane", "-t", "%1"); code == 0 || strings.TrimSpace(errOut) != "can't break with only one pane" {
		t.Errorf("code=%d err=%q", code, errOut)
	}

	d = newFakeDaemon()
	if code, _, _, errOut := runTmux(t, d, "join-pane", "-h", "-s", "%2", "-t", "%1", "-l", "40%"); code != 0 {
		t.Fatalf("code=%d err=%q", code, errOut)
	}
	if p := d.last("pane.join"); p["source"] != "%2" || p["target"] != "%1" || p["dir"] != "h" || p["percent"] != float64(40) {
		t.Errorf("join %v", p)
	}
	if code, _, _, _ := runTmux(t, newFakeDaemon(), "move-pane", "-s", "%2"); code != 0 {
		t.Errorf("move-pane code=%d", code)
	}
}

func TestListWindowsAndWindowNames(t *testing.T) {
	d := newFakeDaemon()
	code, _, out, _ := runTmux(t, d, "list-windows")
	want := "1: Main* (2 panes) @1\n5: fleet (6 panes) @5\n"
	if code != 0 || out != want {
		t.Errorf("code=%d out=%q want %q", code, out, want)
	}
	_, _, out, _ = runTmux(t, d, "list-windows", "-F", "#{window_name}:#{pane_id}:#{window_active}")
	if out != "Main:%1:1\nfleet:%5:0\n" {
		t.Errorf("out=%q", out)
	}
	// A window answers to its name as a target.
	r := &tmuxRun{conn: d, env: func(string) string { return "%1" }}
	if got, err := r.paneTarget("fleet"); err != nil || got != "fleet" {
		t.Errorf("paneTarget(fleet) = %q, %v", got, err)
	}
	if got, err := r.paneTarget("beagle:fleet"); err != nil || got != "fleet" {
		t.Errorf("paneTarget(beagle:fleet) = %q, %v", got, err)
	}
	if code, _, _, _ := runTmux(t, d, "rename-window", "-t", "%1", "work"); code != 0 {
		t.Errorf("rename code=%d", code)
	}
	if p := d.last("pane.renameWindow"); p["target"] != "%1" || p["name"] != "work" {
		t.Errorf("rename %v", p)
	}
}
