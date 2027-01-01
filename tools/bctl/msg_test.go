package main

import (
	"bytes"
	"encoding/json"
	"errors"
	"strings"
	"testing"
	"time"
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
		{ProcessID: "p1", You: true, Address: "%1", PaneID: strp("%1"), WindowID: &win, Kind: "pty", Name: "bash", State: "working"},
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

func runMsgT(t *testing.T, f *msgFake, sub string, args ...string) (int, string, string) {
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
	code := runMsg(f, sub, rest, asJSON, func() (string, error) { return "from stdin", nil }, &o, &e)
	return code, o.String(), e.String()
}

// The CLI decides nothing about who it is: it sends no identity of its own (the token in client.go
// is the daemon's evidence), and passes a --from/--as claim through for the daemon to check.
func TestMsgSendsNoIdentityOfItsOwn_AndPassesAClaimThrough(t *testing.T) {
	f := newMsgFake()
	runMsgT(t, f, "send", "%2", "hi")
	runMsgT(t, f, "recv")
	runMsgT(t, f, "ack", "--all")
	if _, has := f.sends[0]["from"]; has {
		t.Fatalf("send carried an identity the daemon did not ask for: %v", f.sends[0])
	}
	if _, has := f.last("msg.recv")["as"]; has {
		t.Fatalf("recv: %v", f.last("msg.recv"))
	}
	if _, has := f.last("msg.ack")["as"]; has {
		t.Fatalf("ack: %v", f.last("msg.ack"))
	}
	runMsgT(t, f, "send", "%2", "hi", "--from", "%7")
	runMsgT(t, f, "recv", "--as", "%7")
	if f.sends[1]["from"] != "%7" || f.last("msg.recv")["as"] != "%7" {
		t.Fatalf("claims not passed through: %v %v", f.sends[1], f.last("msg.recv"))
	}
}

// The daemon's refusal of a claim is printed as it said it, and fails the command.
func TestMsgPrintsTheDaemonsIdentityRefusal(t *testing.T) {
	f := newMsgFake()
	f.fail["msg.recv"] = &RPCError{Code: -32602, Message: "This client is not a BeagleTerm terminal: run it inside the terminal you mean",
		Data: json.RawMessage(`{"reason":"no-identity"}`)}
	code, _, errOut := runMsgT(t, f, "recv")
	if code != 1 || !strings.Contains(errOut, "not a BeagleTerm terminal") {
		t.Fatalf("code %d err %q", code, errOut)
	}
}

func TestMsgListTableMarksYouAndShowsDesktopAndUnread(t *testing.T) {
	f := newMsgFake()
	code, out, _ := runMsgT(t, f, "list")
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
	_, out, _ := runMsgT(t, newMsgFake(), "list", "--json")
	var dir msgDirectory
	if err := json.Unmarshal([]byte(out), &dir); err != nil || len(dir.Processes) != 3 {
		t.Fatalf("%v %q", err, out)
	}
}

func TestMsgSendSaysItHeldForTheUsersDraft(t *testing.T) {
	var out, errOut bytes.Buffer
	ok := printDeliveries(&out, &errOut, &msgSendReply{MessageID: "m3", Results: []msgDelivery{
		{Address: "%1", Delivered: true, Mode: "typed", WaitedForDraftMs: 4200},
		{Address: "%2", Delivered: true, Mode: "typed", WaitedForDraftMs: 60000, DraftExpired: true},
		{Address: "%3", Delivered: true, Mode: "typed"},
		{Address: "%4", Mode: "typed", Reason: "busy", State: "working", WaitedForDraftMs: 1500},
	}})
	if ok {
		t.Fatal("a refused recipient must fail the send")
	}
	got := out.String()
	for _, want := range []string{
		"m3 -> %1 (typed) [held 4.2s for the user's unfinished line]\n",
		"m3 -> %2 (typed) [held 60.0s for the user's unfinished line; they left it unsent, so the message was typed after their text]\n",
		"m3 -> %3 (typed)\n",
	} {
		if !strings.Contains(got, want) {
			t.Errorf("missing %q in:\n%s", want, got)
		}
	}
	if !strings.Contains(errOut.String(), "refused: busy (working)") || !strings.Contains(errOut.String(), "[held 1.5s") {
		t.Errorf("refusal after a draft wait: %s", errOut.String())
	}
}

func TestMsgSendCarriesTheTerminalsIdentityAndTheTypedOptions(t *testing.T) {
	f := newMsgFake()
	code, out, _ := runMsgT(t, f, "send", "%2", "please", "review", "--typed", "--no-enter", "--thread", "t7")
	if code != 0 || !strings.Contains(out, "m1 -> %2 (mailbox)") {
		t.Fatalf("code %d out %q", code, out)
	}
	p := f.sends[0]
	if p["from"] != nil || p["to"] != "%2" || p["text"] != "please review" || p["mode"] != "typed" ||
		p["submit"] != false || p["thread"] != "t7" || p["interrupt"] != nil {
		t.Fatalf("params %v", p)
	}
}

func TestMsgSendReadsStdinForADash(t *testing.T) {
	f := newMsgFake()
	runMsgT(t, f, "send", "%2", "-")
	if f.sends[0]["text"] != "from stdin" || f.sends[0]["mode"] != nil {
		t.Fatalf("params %v", f.sends[0])
	}
}

func TestMsgReplySendsReplyToWithoutATarget(t *testing.T) {
	f := newMsgFake()
	runMsgT(t, f, "reply", "m5", "done")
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
	code, out, errOut := runMsgT(t, f, "send", "@1", "x", "--typed")
	if code != 1 || !strings.Contains(out, "m3 -> %2 (typed)") ||
		!strings.Contains(errOut, "p9 refused: has no terminal") || !strings.Contains(errOut, "busy (working)") {
		t.Fatalf("code %d out %q err %q", code, out, errOut)
	}
}

func TestMsgSendNamesTheCandidatesOfAnAmbiguousName(t *testing.T) {
	f := newMsgFake()
	f.fail["msg.send"] = &RPCError{Code: -32602, Message: "More than one process has that name",
		Data: json.RawMessage(`{"reason":"ambiguous","candidates":["%2","%5"]}`)}
	code, _, errOut := runMsgT(t, f, "send", "reviewer", "x")
	if code != 1 || !strings.Contains(errOut, "%2, %5") {
		t.Fatalf("code %d err %q", code, errOut)
	}
}

// A held typed delivery is reported, never retried with the holder id the refusal printed: forcing
// past another agent's hold is a decision (--force), and the daemon already lets a teammate in.
func TestMsgSendNeverRetriesAHeldRecipient_AndSaysHowToForceOnPurpose(t *testing.T) {
	f := newMsgFake()
	f.send = func(int, map[string]any) (any, error) {
		return msgSendReply{MessageID: "m8", Thread: "m8", Results: []msgDelivery{
			{Address: "%2", Delivered: true, Mode: "typed"},
			{Address: "%3", Reason: "held", HolderClientID: "c-agent", Mode: "typed"},
			{Address: "%4", Reason: "user-held", Mode: "typed"},
		}}, nil
	}
	code, _, errOut := runMsgT(t, f, "send", "@1", "x", "--typed")
	if code != 1 || len(f.sends) != 1 {
		t.Fatalf("code %d sends %d", code, len(f.sends))
	}
	if !strings.Contains(errOut, "--force c-agent") || !strings.Contains(errOut, "%4 refused: the user's window") {
		t.Fatalf("err %q", errOut)
	}
	// A window's hold is the user's to lift: no client id to paste for it.
	for _, line := range strings.Split(errOut, "\n") {
		if strings.Contains(line, "%4") && strings.Contains(line, "--force") {
			t.Fatalf("user-held line offers a bypass: %q", line)
		}
	}

	runMsgT(t, f, "send", "%3", "x", "--typed", "--force", "c-agent")
	if f.sends[1]["force"] != "c-agent" {
		t.Fatalf("--force not sent: %v", f.sends[1])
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

func TestSendMessageAsksAgainWhileTheDaemonTakesOverItsTerminals(t *testing.T) {
	wait, every := startingWait, startingEvery
	defer func() { startingWait, startingEvery = wait, every }()
	startingEvery = time.Millisecond
	refusal := func(reason string) error {
		return &RPCError{Code: -32602, Message: "No", Data: json.RawMessage(`{"reason":"` + reason + `"}`)}
	}
	// The last refusal is the answer once the time is over; any other is final at once.
	for _, c := range []struct {
		reason   string
		refusals int
		wait     time.Duration
		ok       bool
		sends    int
	}{{"starting", 2, time.Minute, true, 3}, {"starting", 1 << 30, 0, false, 1}, {"no-recipient", 1, time.Minute, false, 1}} {
		startingWait = c.wait
		f := newMsgFake()
		f.send = func(n int, _ map[string]any) (any, error) {
			if n < c.refusals {
				return nil, refusal(c.reason)
			}
			return msgSendReply{MessageID: "m1", Results: []msgDelivery{{Address: "%2", Delivered: true}}}, nil
		}
		if _, err := sendMessage(f, map[string]any{"to": "builder", "text": "x"}); (err == nil) != c.ok || len(f.sends) != c.sends {
			t.Errorf("%+v: err %v after %d sends", c, err, len(f.sends))
		}
	}
}

func TestMsgRecvPrintsMessagesAndPassesWaitAndMax(t *testing.T) {
	f := newMsgFake()
	f.recv = msgRecvReply{Address: "%2", Messages: []msgMessage{
		{MessageID: "m4", Thread: "m2", ReplyTo: strp("m2"), From: msgSender{Address: "%1", Name: strp("lead")}, Text: "line one\nline two"},
	}}
	code, out, _ := runMsgT(t, f, "recv", "--wait", "1.5", "--max", "3")
	if code != 0 {
		t.Fatalf("code %d", code)
	}
	if !strings.Contains(out, "m4 from %1 (lead) thread m2 re m2:") || !strings.Contains(out, "  line two") {
		t.Fatalf("out %q", out)
	}
	p := f.last("msg.recv")
	if p["as"] != nil || p["peek"] != false || p["waitMs"] != float64(1500) || p["max"] != float64(3) {
		t.Fatalf("params %v", p)
	}
}

func TestMsgRecvThatWaitsAndGetsNothingExits124(t *testing.T) {
	f := newMsgFake()
	if code, _, _ := runMsgT(t, f, "recv", "--wait", "1"); code != exitTimedOut {
		t.Fatalf("code %d", code)
	}
	if code, _, errOut := runMsgT(t, f, "recv"); code != 0 || !strings.Contains(errOut, "no messages") {
		t.Fatalf("an empty read without a wait is not a timeout: %d %q", code, errOut)
	}
}

// recv says it will ack and does, once the messages are printed; a lost ack is said, not hidden.
func TestMsgRecvAcksWhatItPrinted(t *testing.T) {
	f := newMsgFake()
	f.recv = msgRecvReply{Messages: []msgMessage{{MessageID: "m1", Text: "a"}, {MessageID: "m2", Text: "b"}}}
	code, _, errOut := runMsgT(t, f, "recv", "--as", "%7")
	ack := f.last("msg.ack")
	if ids, _ := json.Marshal(ack["ids"]); code != 0 || errOut != "" || f.last("msg.recv")["willAck"] != true ||
		string(ids) != `["m1","m2"]` || ack["via"] != "recv" || ack["as"] != "%7" {
		t.Fatalf("code %d recv %v ack %v err %q", code, f.last("msg.recv"), ack, errOut)
	}
	f.fail["msg.ack"] = &RPCError{Code: -32000, Message: "gone"}
	if code, out, errOut := runMsgT(t, f, "recv"); code != 0 || !strings.Contains(out, "a") || !strings.Contains(errOut, "may be shown again") {
		t.Fatalf("code %d out %q err %q", code, out, errOut)
	}
	p := newMsgFake()
	p.recv = f.recv
	runMsgT(t, p, "peek")
	if p.last("msg.ack") != nil || p.last("msg.recv")["willAck"] != nil {
		t.Fatal("a peek acks nothing")
	}
}

func TestMsgPeekAndWaitDoNotConsume(t *testing.T) {
	f := newMsgFake()
	runMsgT(t, f, "peek")
	if f.last("msg.recv")["peek"] != true {
		t.Fatal("peek must not consume")
	}
	f.recv = msgRecvReply{Messages: []msgMessage{{MessageID: "m1"}}, Remaining: 2}
	code, out, _ := runMsgT(t, f, "wait", "--timeout", "5")
	p := f.last("msg.recv")
	if code != 0 || p["peek"] != true || p["waitMs"] != float64(5000) || !strings.Contains(out, "2 message(s)") {
		t.Fatalf("code %d params %v out %q", code, p, out)
	}
}

func TestMsgAckIdsOrAll(t *testing.T) {
	f := newMsgFake()
	code, out, _ := runMsgT(t, f, "ack", "m1", "m2")
	if ids, _ := json.Marshal(f.last("msg.ack")["ids"]); code != 0 || string(ids) != `["m1","m2"]` || !strings.Contains(out, "acked 1") {
		t.Fatalf("code %d ids %s out %q", code, ids, out)
	}
	runMsgT(t, f, "ack", "--all")
	if f.last("msg.ack")["all"] != true {
		t.Fatal("--all")
	}
	if code, _, _ := runMsgT(t, f, "ack"); code != 1 {
		t.Fatal("ack with nothing named must fail")
	}
}

func TestMsgChannelActionsMapToTheirMethods(t *testing.T) {
	f := newMsgFake()
	for action, method := range map[string]string{"signal": "msg.signal", "wait": "msg.waitFor", "lock": "msg.lock", "unlock": "msg.unlock"} {
		if code, _, _ := runMsgT(t, f, "channel", action, "build"); code != 0 || f.last(method)["channel"] != "build" {
			t.Fatalf("%s: code %d", action, code)
		}
	}
	f.channel = map[string]any{"ok": false, "timedOut": true}
	if code, _, _ := runMsgT(t, f, "channel", "wait", "build", "--timeout", "1"); code != exitTimedOut {
		t.Fatalf("timed-out wait: code %d", code)
	}
	if f.last("msg.waitFor")["waitMs"] != float64(1000) {
		t.Fatalf("params %v", f.last("msg.waitFor"))
	}
}

func TestMsgUnknownSubcommand(t *testing.T) {
	if code, _, errOut := runMsgT(t, newMsgFake(), "frobnicate"); code != 1 || !strings.Contains(errOut, "unknown msg command") {
		t.Fatalf("code %d err %q", code, errOut)
	}
}

func TestMsgRefusalTextWithoutRPCError(t *testing.T) {
	if got := msgRefusalText(errors.New("dial failed")); got != "dial failed" {
		t.Fatal(got)
	}
}

func TestMsgSendNoPingAsksTheDaemonNotToAnnounceIt(t *testing.T) {
	f := newMsgFake()
	if code, _, _ := runMsgT(t, f, "send", "%2", "fyi", "--no-ping"); code != 0 {
		t.Fatalf("code %d", code)
	}
	if p := f.sends[0]; p["noPing"] != true || p["text"] != "fyi" || p["mode"] != nil {
		t.Fatalf("params %v", p)
	}
}

// --when-ready asks the daemon to hold a typed line until the target is ready; it implies --typed and
// carries --timeout as milliseconds. A queued answer is success, not a refusal.
func TestMsgSendWhenReadyIsTypedWithATimeout_AndQueuedIsSuccess(t *testing.T) {
	f := newMsgFake()
	f.send = func(int, map[string]any) (any, error) {
		return msgSendReply{MessageID: "m4", Results: []msgDelivery{
			{Address: "%2", Mode: "typed", Reason: "queued", State: "working", Queued: true, TimeoutMs: 600000},
		}}, nil
	}
	code, out, errOut := runMsgT(t, f, "send", "%2", "next", "task", "--when-ready", "--timeout", "10m")
	if code != 0 || !strings.Contains(out, "m4 -> %2 queued: typed when it is idle or waiting on input (up to 10m0s)") {
		t.Fatalf("code %d out %q err %q", code, out, errOut)
	}
	if strings.Contains(out, "asked") {
		t.Fatalf("nobody is asked for a target the user does not hold: %q", out)
	}
	if p := f.sends[0]; p["mode"] != "typed" || p["whenReady"] != true || p["timeoutMs"] != float64(600000) || p["text"] != "next task" {
		t.Fatalf("params %v", p)
	}
	if code, _, _ := runMsgT(t, f, "send", "%2", "x", "--when-ready", "--json"); code != 0 {
		t.Fatalf("json: a queued delivery must exit 0, got %d", code)
	}
	if p := f.sends[1]; p["timeoutMs"] != nil {
		t.Fatalf("no --timeout: the daemon's default, got %v", p)
	}
	if code, _, _ := runMsgT(t, f, "send", "%2", "x", "--when-ready", "--timeout", "90"); code != 0 || f.sends[2]["timeoutMs"] != float64(90000) {
		t.Fatalf("plain seconds: %v", f.sends[2])
	}
}

func TestMsgSendWhenReadyRefusesInterruptAndAStrayTimeout(t *testing.T) {
	f := newMsgFake()
	for _, args := range [][]string{
		{"%2", "x", "--when-ready", "--interrupt"},
		{"%2", "x", "--typed", "--timeout", "5m"},
		{"%2", "x", "--when-ready", "--timeout", "soon"},
		{"%2", "x", "--when-ready", "--timeout", "0"},
	} {
		if code, _, errOut := runMsgT(t, f, "send", args...); code != 1 || errOut == "" {
			t.Errorf("%v: code %d err %q", args, code, errOut)
		}
	}
	if len(f.sends) != 0 {
		t.Fatalf("nothing should have been sent: %v", f.sends)
	}
}

func TestMsgSendWordsEachWhenReadyOutcome(t *testing.T) {
	yes, no := true, false
	var out, errOut bytes.Buffer
	ok := printDeliveries(&out, &errOut, &msgSendReply{MessageID: "m5", Results: []msgDelivery{
		{Address: "%1", Delivered: true, Mode: "typed", EnterPresses: 2, Submitted: &yes},
		{Address: "%2", Delivered: true, Mode: "typed", EnterPresses: 1},
		{Address: "%3", Mode: "typed", Reason: "not-submitted", EnterPresses: 4},
		{Address: "%4", Mode: "typed", Reason: "timed-out", State: "working"},
		{Address: "%5", Mode: "typed", Reason: "queue-full"},
		{Address: "%6", Delivered: true, Mode: "typed", Reason: "not-submitted", EnterPresses: 4, Submitted: &no},
	}})
	if ok {
		t.Fatal("refused recipients must fail the send")
	}
	for _, want := range []string{"m5 -> %1 (typed) [submitted after 2 Enter presses]", "m5 -> %2 (typed) [submitted unconfirmed",
		"m5 -> %6 (typed) [typed, but NOT submitted: still in its input box after 4 Enter presses; do not resend it"} {
		if !strings.Contains(out.String(), want) {
			t.Errorf("missing %q in:\n%s", want, out.String())
		}
	}
	for _, want := range []string{"still in its input box after 4 Enter presses", "not idle or waiting on input in time (last working)", "too many messages already waiting"} {
		if !strings.Contains(errOut.String(), want) {
			t.Errorf("missing %q in:\n%s", want, errOut.String())
		}
	}
}

// A dialog in the way: the message is kept, and the daemon's words name what stands there. No Enter pressed is no confirmed submit.
func TestMsgSendSaysWhatStandsInTheWay(t *testing.T) {
	asks, no := "This session belongs to another account", false
	var out, errOut bytes.Buffer
	ok := printDeliveries(&out, &errOut, &msgSendReply{MessageID: "m6", Results: []msgDelivery{
		{Address: "%1", Mode: "typed", Reason: "queued", Queued: true, InTheWay: &asks, Note: "queued: %1 shows \"" + asks + "\". The message is in its mailbox"},
		{Address: "%2", Delivered: true, Mode: "typed", Reason: "not-submitted", Submitted: &no, Note: "a question came up before its Enter"},
	}})
	if !ok || errOut.Len() != 0 {
		t.Fatalf("kept is not refused: ok %v err %q", ok, errOut.String())
	}
	for _, want := range []string{"m6 -> %1 queued: %1 shows \"" + asks + "\". The message is in its mailbox\n",
		"m6 -> %2 (typed) [typed, but NOT submitted] [a question came up before its Enter]"} {
		if !strings.Contains(out.String(), want) {
			t.Errorf("missing %q in:\n%s", want, out.String())
		}
	}
}

// A queued message for a terminal the user's window holds says the user is asked only once it is ready:
// the question cannot appear before then, and a sender that expects it now tells the user to look for it.
func TestMsgSendQueuedForAUserHeldTargetSaysTheUserIsAskedThen(t *testing.T) {
	var out, errOut bytes.Buffer
	ok := printDeliveries(&out, &errOut, &msgSendReply{MessageID: "m2", Results: []msgDelivery{
		{Address: "%1", Mode: "typed", Reason: "queued", State: "working", Queued: true, TimeoutMs: 1800000, AsksUser: true},
	}})
	if !ok || !strings.Contains(out.String(), "m2 -> %1 queued:") ||
		!strings.Contains(out.String(), "the user will be asked to allow it then (not now)") {
		t.Fatalf("ok %v out %q err %q", ok, out.String(), errOut.String())
	}
}

// A message for a host that is away: success, and the daemon's words that it has not arrived. --now is the sender's say.
func TestMsgSendToAHostThatIsAway_SaysItHasNotArrived(t *testing.T) {
	f := newMsgFake()
	f.send = func(int, map[string]any) (any, error) {
		return msgSendReply{MessageID: "d-1", Results: []msgDelivery{
			{Address: "buildhost3/%3", Mode: "mailbox", Reason: "host-away", Queued: true, Status: "queued", Note: "not delivered yet: it waits"},
		}}, nil
	}
	code, out, errOut := runMsgT(t, f, "send", "buildhost3/%3", "hi")
	if code != 0 || out != "d-1 -> buildhost3/%3 queued: not delivered yet: it waits\n" {
		t.Fatalf("code %d out %q err %q", code, out, errOut)
	}
	if p := f.sends[0]; p["now"] != nil {
		t.Fatalf("params %v", p)
	}
	runMsgT(t, f, "send", "buildhost3/%3", "hi", "--now")
	if p := f.sends[1]; p["now"] != true || p["text"] != "hi" {
		t.Fatalf("params %v", p)
	}
}

// The recipient is idle: the sender hears that, and what happens now.
func TestMsgSendSaysThatTheAgentIsIdle(t *testing.T) {
	f := newMsgFake()
	f.send = func(int, map[string]any) (any, error) {
		return msgSendReply{MessageID: "m1", Results: []msgDelivery{
			{Address: "%3", Mode: "mailbox", Delivered: true, State: "idle", Status: "queued", Note: "it is idle: told now"},
		}}, nil
	}
	if code, out, _ := runMsgT(t, f, "send", "%3", "hi"); code != 0 || out != "m1 -> %3 (mailbox) [it is idle: told now]\n" {
		t.Fatalf("code %d out %q", code, out)
	}
}

// The recipient got less than was written: said for a message that arrived too, in the daemon's words.
func TestMsgSendSaysThatASecretWasRemoved(t *testing.T) {
	f := newMsgFake()
	f.send = func(int, map[string]any) (any, error) {
		return msgSendReply{MessageID: "d-1", Results: []msgDelivery{
			{Address: "buildhost3/%3", Mode: "mailbox", Delivered: true, Redacted: true, Status: "queued", Note: "a secret was removed"},
		}}, nil
	}
	if code, out, _ := runMsgT(t, f, "send", "buildhost3/%3", "hi"); code != 0 || out != "d-1 -> buildhost3/%3 (mailbox) [a secret was removed]\n" {
		t.Fatalf("code %d out %q", code, out)
	}
}
