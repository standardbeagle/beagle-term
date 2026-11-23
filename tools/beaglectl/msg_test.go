package main

import (
	"bytes"
	"encoding/json"
	"errors"
	"strings"
	"testing"
)

// msgFake answers msg.* the way MessageRpcHandler does, and hands pane.* / process.* to the tmux
// fakeDaemon (which refuses process.input that is not base64, like ManagedProcess.WriteInput).
type msgFake struct {
	*fakeDaemon
	dir     msgDirectory
	sends   []map[string]any
	send    func(n int, p map[string]any) (any, error) // reply to the n-th msg.send (0-based)
	recv    msgRecvReply
	channel map[string]any // reply to msg.signal / waitFor / lock / unlock
}

func newMsgFake() *msgFake {
	f := &msgFake{fakeDaemon: newFakeDaemon(), channel: map[string]any{"ok": true}}
	win := "@1"
	f.dir = msgDirectory{Processes: []msgDirRow{
		{ProcessID: "p1", Address: "%1", PaneID: strp("%1"), WindowID: &win, Kind: "pty", Name: "bash", State: "working"},
		{ProcessID: "p2", Address: "%2", PaneID: strp("%2"), WindowID: &win, Kind: "pty", Name: "cat", Title: strp("researcher"), State: "idle", Unread: 2},
		{ProcessID: "p9", Address: "p9", Kind: "pipes", Name: "claude", State: "unknown"},
	}}
	f.dir.Processes[1].Accepts.Typed = true
	for i := range f.dir.Processes {
		f.dir.Processes[i].Accepts.Mailbox = true
	}
	f.dir.Processes[1].Desktop = &struct {
		ID   string `json:"id"`
		Name string `json:"name"`
	}{"d1", "Main"}
	return f
}

func (f *msgFake) Call(method string, params any) (json.RawMessage, error) {
	if !strings.HasPrefix(method, "msg.") {
		return f.fakeDaemon.Call(method, params)
	}
	raw, _ := json.Marshal(params)
	var p map[string]any
	_ = json.Unmarshal(raw, &p)
	f.calls = append(f.calls, fakeCall{method, p})
	if err := f.fail[method]; err != nil {
		return nil, err
	}
	var result any = map[string]any{}
	switch method {
	case "msg.directory":
		result = f.dir
	case "msg.send":
		n := len(f.sends)
		f.sends = append(f.sends, p)
		if f.send != nil {
			r, err := f.send(n, p)
			if err != nil {
				return nil, err
			}
			result = r
		} else {
			result = msgSendReply{MessageID: "m1", Thread: "m1", From: msgSender{Address: "%1"},
				Results: []msgDelivery{{Address: "%2", ProcessID: "p2", Delivered: true, Mode: "mailbox"}}}
		}
	case "msg.recv":
		result = f.recv
	case "msg.ack":
		result = map[string]any{"acked": 1, "remaining": 0}
	default:
		result = f.channel
	}
	out, _ := json.Marshal(result)
	return out, nil
}

func envOf(kv ...string) func(string) string {
	m := map[string]string{}
	for i := 0; i+1 < len(kv); i += 2 {
		m[kv[i]] = kv[i+1]
	}
	return func(k string) string { return m[k] }
}

func runMsgT(t *testing.T, f *msgFake, env func(string) string, sub string, args ...string) (int, string, string) {
	t.Helper()
	var o, e bytes.Buffer
	asJSON := false
	var rest []string
	for _, a := range args {
		if a == "--json" {
			asJSON = true
		} else {
			rest = append(rest, a)
		}
	}
	code := runMsg(f, sub, rest, asJSON, false, env, func() (string, error) { return "from stdin", nil }, &o, &e)
	return code, o.String(), e.String()
}

func TestMsgIdentityPrefersTheProcessIdOverThePane(t *testing.T) {
	if got := msgIdentity(envOf("BEAGLE_PROCESS_ID", "p1", "TMUX_PANE", "%1")); got != "p1" {
		t.Fatalf("got %q", got)
	}
	if got := msgIdentity(envOf("TMUX_PANE", "%4")); got != "%4" {
		t.Fatalf("got %q", got)
	}
	if got := msgIdentity(envOf()); got != "" {
		t.Fatalf("got %q", got)
	}
}

func TestResolveSelfRefusesNamingSomeoneElseFromInsideATerminal(t *testing.T) {
	in := envOf("BEAGLE_PROCESS_ID", "p1")
	if s, err := resolveSelf(in, "", false); err != nil || s != "p1" {
		t.Fatalf("own identity: %q %v", s, err)
	}
	if s, err := resolveSelf(in, "p1", false); err != nil || s != "p1" {
		t.Fatalf("naming yourself is fine: %q %v", s, err)
	}
	if _, err := resolveSelf(in, "p2", false); err == nil {
		t.Fatal("impersonating p2 from inside p1 must be refused")
	}
	if s, err := resolveSelf(envOf(), "p2", false); err != nil || s != "p2" {
		t.Fatalf("outside a terminal --from names the sender: %q %v", s, err)
	}
	// An explicit --host is another daemon: this terminal's identity means nothing there.
	if s, err := resolveSelf(in, "%3", true); err != nil || s != "%3" {
		t.Fatalf("remote: %q %v", s, err)
	}
}

func TestMsgListTableMarksYouAndShowsDesktopAndUnread(t *testing.T) {
	f := newMsgFake()
	code, out, _ := runMsgT(t, f, envOf("BEAGLE_PROCESS_ID", "p1"), "list")
	if code != 0 {
		t.Fatalf("code %d", code)
	}
	lines := strings.Split(strings.TrimSpace(out), "\n")
	if len(lines) != 4 || !strings.HasPrefix(lines[0], "ADDRESS") {
		t.Fatalf("table:\n%s", out)
	}
	if !strings.Contains(lines[1], "%1 (you)") {
		t.Errorf("own row not marked: %q", lines[1])
	}
	for _, want := range []string{"%2", "@1", "idle", "yes", "2", "researcher", "Main"} {
		if !strings.Contains(lines[2], want) {
			t.Errorf("row %q lacks %q", lines[2], want)
		}
	}
	if !strings.Contains(lines[3], "pipes") || !strings.Contains(lines[3], "p9") {
		t.Errorf("pipes row: %q", lines[3])
	}
}

func TestMsgListJSONIsTheDaemonsReply(t *testing.T) {
	_, out, _ := runMsgT(t, newMsgFake(), envOf(), "list", "--json")
	var dir msgDirectory
	if err := json.Unmarshal([]byte(out), &dir); err != nil || len(dir.Processes) != 3 {
		t.Fatalf("%v %q", err, out)
	}
}

func TestMsgSendCarriesTheTerminalsIdentityAndTheTypedOptions(t *testing.T) {
	f := newMsgFake()
	code, out, _ := runMsgT(t, f, envOf("BEAGLE_PROCESS_ID", "p1"), "send", "%2", "please", "review", "--typed", "--no-enter", "--thread", "t7")
	if code != 0 || !strings.Contains(out, "m1 -> %2 (mailbox)") {
		t.Fatalf("code %d out %q", code, out)
	}
	p := f.sends[0]
	if p["from"] != "p1" || p["to"] != "%2" || p["text"] != "please review" || p["mode"] != "typed" ||
		p["submit"] != false || p["thread"] != "t7" || p["interrupt"] != nil {
		t.Fatalf("params %v", p)
	}
}

func TestMsgSendReadsStdinForADash(t *testing.T) {
	f := newMsgFake()
	runMsgT(t, f, envOf("TMUX_PANE", "%1"), "send", "%2", "-")
	if f.sends[0]["text"] != "from stdin" || f.sends[0]["mode"] != nil {
		t.Fatalf("params %v", f.sends[0])
	}
}

func TestMsgSendRefusesImpersonationBeforeCallingTheDaemon(t *testing.T) {
	f := newMsgFake()
	code, _, errOut := runMsgT(t, f, envOf("BEAGLE_PROCESS_ID", "p1"), "send", "%2", "hi", "--from", "%2")
	if code == 0 || len(f.sends) != 0 || !strings.Contains(errOut, "you are p1") {
		t.Fatalf("code %d sends %d err %q", code, len(f.sends), errOut)
	}
}

func TestMsgReplySendsReplyToWithoutATarget(t *testing.T) {
	f := newMsgFake()
	runMsgT(t, f, envOf("BEAGLE_PROCESS_ID", "p2"), "reply", "m5", "done")
	if p := f.sends[0]; p["replyTo"] != "m5" || p["to"] != nil || p["text"] != "done" {
		t.Fatalf("params %v", p)
	}
}

func TestMsgSendReportsEachRefusalAndExitsNonzero(t *testing.T) {
	f := newMsgFake()
	f.send = func(int, map[string]any) (any, error) {
		return msgSendReply{MessageID: "m3", Results: []msgDelivery{
			{Address: "%2", Delivered: true, Mode: "typed"},
			{Address: "p9", Reason: "no-terminal", Mode: "typed"},
			{Address: "%4", Reason: "busy", State: "working", Mode: "typed"},
		}}, nil
	}
	code, out, errOut := runMsgT(t, f, envOf("TMUX_PANE", "%1"), "send", "@1", "x", "--typed")
	if code != 1 || !strings.Contains(out, "m3 -> %2 (typed)") ||
		!strings.Contains(errOut, "p9 refused: has no terminal") || !strings.Contains(errOut, "busy (working)") {
		t.Fatalf("code %d out %q err %q", code, out, errOut)
	}
}

func TestMsgSendNamesTheCandidatesOfAnAmbiguousName(t *testing.T) {
	f := newMsgFake()
	f.fail["msg.send"] = &RPCError{Code: -32602, Message: "More than one process has that name",
		Data: json.RawMessage(`{"reason":"ambiguous","candidates":["%2","%5"]}`)}
	code, _, errOut := runMsgT(t, f, envOf("TMUX_PANE", "%1"), "send", "reviewer", "x")
	if code != 1 || !strings.Contains(errOut, "%2, %5") {
		t.Fatalf("code %d err %q", code, errOut)
	}
}

// A typed delivery another window holds is retried once, naming the holder and keeping the id.
func TestSendMessageRetriesHeldRecipientsNamingTheirHolders(t *testing.T) {
	f := newMsgFake()
	f.send = func(n int, p map[string]any) (any, error) {
		if n == 0 {
			return msgSendReply{MessageID: "m8", Thread: "m8", Results: []msgDelivery{
				{Address: "%2", Delivered: true, Mode: "typed"},
				{Address: "%3", Reason: "held", HolderClientID: "c-win", Mode: "typed"},
				{Address: "%4", Reason: "held", HolderClientID: "c-win", Mode: "typed"},
			}}, nil
		}
		return msgSendReply{MessageID: "m8", Results: []msgDelivery{
			{Address: "%3", Delivered: true, Mode: "typed"}, {Address: "%4", Delivered: true, Mode: "typed"},
		}}, nil
	}
	reply, err := sendMessage(f, map[string]any{"to": "@1", "text": "x", "mode": "typed", "from": "%1"})
	if err != nil {
		t.Fatal(err)
	}
	if len(f.sends) != 2 {
		t.Fatalf("sends %d", len(f.sends))
	}
	retry := f.sends[1]
	if retry["retryOf"] != "m8" || retry["from"] != "%1" {
		t.Fatalf("retry %v", retry)
	}
	if to, _ := json.Marshal(retry["to"]); string(to) != `["%3","%4"]` {
		t.Fatalf("retry to %s", to)
	}
	if force, _ := json.Marshal(retry["force"]); string(force) != `["c-win"]` {
		t.Fatalf("retry force %s", force)
	}
	for _, d := range reply.Results {
		if !d.Delivered {
			t.Fatalf("merged results %+v", reply.Results)
		}
	}
}

func TestSendMessageDoesNotRetryWhatIsNotHeld(t *testing.T) {
	f := newMsgFake()
	f.send = func(int, map[string]any) (any, error) {
		return msgSendReply{MessageID: "m1", Results: []msgDelivery{{Address: "%2", Reason: "busy"}}}, nil
	}
	if _, err := sendMessage(f, map[string]any{"to": "%2", "text": "x"}); err != nil || len(f.sends) != 1 {
		t.Fatalf("err %v sends %d", err, len(f.sends))
	}
}

func TestMsgRecvPrintsMessagesAndPassesWaitAndMax(t *testing.T) {
	f := newMsgFake()
	f.recv = msgRecvReply{Address: "%2", Messages: []msgMessage{
		{MessageID: "m4", Thread: "m2", ReplyTo: strp("m2"), From: msgSender{Address: "%1", Name: strp("lead")}, Text: "line one\nline two"},
	}}
	code, out, _ := runMsgT(t, f, envOf("TMUX_PANE", "%2"), "recv", "--wait", "1.5", "--max", "3")
	if code != 0 {
		t.Fatalf("code %d", code)
	}
	if !strings.Contains(out, "m4 from %1 (lead) thread m2 re m2:") || !strings.Contains(out, "  line two") {
		t.Fatalf("out %q", out)
	}
	p := f.last("msg.recv")
	if p["as"] != "%2" || p["peek"] != false || p["waitMs"] != float64(1500) || p["max"] != float64(3) {
		t.Fatalf("params %v", p)
	}
}

func TestMsgRecvThatWaitsAndGetsNothingExits124(t *testing.T) {
	f := newMsgFake()
	if code, _, _ := runMsgT(t, f, envOf("TMUX_PANE", "%2"), "recv", "--wait", "1"); code != exitTimedOut {
		t.Fatalf("code %d", code)
	}
	if code, _, errOut := runMsgT(t, f, envOf("TMUX_PANE", "%2"), "recv"); code != 0 || !strings.Contains(errOut, "no messages") {
		t.Fatalf("an empty read without a wait is not a timeout: %d %q", code, errOut)
	}
}

func TestMsgPeekAndWaitDoNotConsume(t *testing.T) {
	f := newMsgFake()
	runMsgT(t, f, envOf("TMUX_PANE", "%2"), "peek")
	if f.last("msg.recv")["peek"] != true {
		t.Fatal("peek must not consume")
	}
	f.recv = msgRecvReply{Messages: []msgMessage{{MessageID: "m1"}}, Remaining: 2}
	code, out, _ := runMsgT(t, f, envOf("TMUX_PANE", "%2"), "wait", "--timeout", "5")
	p := f.last("msg.recv")
	if code != 0 || p["peek"] != true || p["waitMs"] != float64(5000) || !strings.Contains(out, "2 message(s)") {
		t.Fatalf("code %d params %v out %q", code, p, out)
	}
}

func TestMsgRecvOutsideATerminalNeedsAs(t *testing.T) {
	f := newMsgFake()
	if code, _, errOut := runMsgT(t, f, envOf(), "recv"); code != 1 || !strings.Contains(errOut, "--as") {
		t.Fatalf("code %d err %q", code, errOut)
	}
	if code, _, _ := runMsgT(t, f, envOf(), "recv", "--as", "%2"); code != 0 || f.last("msg.recv")["as"] != "%2" {
		t.Fatalf("code %d", code)
	}
}

func TestMsgAckIdsOrAll(t *testing.T) {
	f := newMsgFake()
	code, out, _ := runMsgT(t, f, envOf("TMUX_PANE", "%2"), "ack", "m1", "m2")
	if ids, _ := json.Marshal(f.last("msg.ack")["ids"]); code != 0 || string(ids) != `["m1","m2"]` || !strings.Contains(out, "acked 1") {
		t.Fatalf("code %d ids %s out %q", code, ids, out)
	}
	runMsgT(t, f, envOf("TMUX_PANE", "%2"), "ack", "--all")
	if f.last("msg.ack")["all"] != true {
		t.Fatal("--all")
	}
	if code, _, _ := runMsgT(t, f, envOf("TMUX_PANE", "%2"), "ack"); code != 1 {
		t.Fatal("ack with nothing named must fail")
	}
}

func TestMsgChannelActionsMapToTheirMethods(t *testing.T) {
	f := newMsgFake()
	for action, method := range map[string]string{"signal": "msg.signal", "wait": "msg.waitFor", "lock": "msg.lock", "unlock": "msg.unlock"} {
		if code, _, _ := runMsgT(t, f, envOf(), "channel", action, "build"); code != 0 || f.last(method)["channel"] != "build" {
			t.Fatalf("%s: code %d", action, code)
		}
	}
	f.channel = map[string]any{"ok": false, "timedOut": true}
	if code, _, _ := runMsgT(t, f, envOf(), "channel", "wait", "build", "--timeout", "1"); code != exitTimedOut {
		t.Fatalf("timed-out wait: code %d", code)
	}
	if f.last("msg.waitFor")["waitMs"] != float64(1000) {
		t.Fatalf("params %v", f.last("msg.waitFor"))
	}
}

func TestMsgUnknownSubcommand(t *testing.T) {
	if code, _, errOut := runMsgT(t, newMsgFake(), envOf(), "frobnicate"); code != 1 || !strings.Contains(errOut, "unknown msg command") {
		t.Fatalf("code %d err %q", code, errOut)
	}
}

func TestMsgRefusalTextWithoutRPCError(t *testing.T) {
	if got := msgRefusalText(errors.New("dial failed")); got != "dial failed" {
		t.Fatal(got)
	}
}
