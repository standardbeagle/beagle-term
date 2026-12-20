package main

import (
	"bytes"
	"encoding/json"
	"strings"
	"testing"
)

func runTmuxMsg(t *testing.T, f *msgFake, args ...string) (int, string, string) {
	t.Helper()
	var o, e bytes.Buffer
	env := map[string]string{"TMUX_PANE": "%1", "TMUX": "/x/tmux-shim/default,1,0"}
	r := &tmuxRun{
		daemon: func() (tmuxCaller, error) { return f, nil },
		env:    func(k string) string { return env[k] },
		cwd:    func() (string, error) { return "/work", nil },
		out:    &o,
		errOut: &e,
	}
	code, passthrough := r.run(args)
	if passthrough {
		t.Fatalf("%v passed through to a real tmux", args)
	}
	return code, o.String(), e.String()
}

func TestListPanesAllMergesTheBeagleVariables(t *testing.T) {
	f := newMsgFake()
	code, out, errOut := runTmuxMsg(t, f, "list-panes", "-a", "-F",
		"#{pane_id} #{beagle_process_id} #{beagle_state} #{beagle_accepts_typed} #{beagle_unread} #{beagle_desktop}|#{pane_title}")
	if code != 0 {
		t.Fatalf("code %d err %q", code, errOut)
	}
	want := "%1 p1 working 0 0 |bash\n%2 p2 idle 1 2 Main|researcher\n"
	if out != want {
		t.Fatalf("got\n%q\nwant\n%q", out, want)
	}
	if strings.Join(f.methods(), ",") != "msg.directory,pane.list" {
		t.Fatalf("calls %v", f.methods())
	}
	if f.last("pane.list")["target"] != "@1" {
		t.Fatalf("walked %v", f.last("pane.list"))
	}
}

func TestListPanesWithoutAllOrBeagleVarsIsTheOriginalCommand(t *testing.T) {
	f := newMsgFake()
	code, _, _ := runTmuxMsg(t, f, "list-panes", "-F", "#{pane_id}")
	if code != 0 || strings.Contains(strings.Join(f.methods(), ","), "msg.directory") {
		t.Fatalf("code %d calls %v", code, f.methods())
	}
}

func TestListPanesOfOneWindowCanAskForBeagleVars(t *testing.T) {
	f := newMsgFake()
	_, out, _ := runTmuxMsg(t, f, "list-panes", "-F", "#{pane_id}=#{beagle_address}")
	if out != "%1=%1\n%2=%2\n" {
		t.Fatalf("got %q", out)
	}
}

func TestSendMessageToAWindowIsTheTeam(t *testing.T) {
	f := newMsgFake()
	code, out, _ := runTmuxMsg(t, f, "send-message", "-t", "@1", "build", "is", "green")
	if code != 0 || !strings.Contains(out, "m1 -> %2") {
		t.Fatalf("code %d out %q", code, out)
	}
	p := f.sends[0]
	if p["to"] != "@1" || p["from"] != nil || p["text"] != "build is green" || p["mode"] != nil {
		t.Fatalf("params %v", p)
	}
}

func TestSendMessageResolvesATmuxTargetToItsPane(t *testing.T) {
	f := newMsgFake()
	runTmuxMsg(t, f, "send-message", "-t", "0.1", "-T", "-I", "hi")
	p := f.sends[0]
	if p["to"] != "%2" || p["mode"] != "typed" || p["interrupt"] != true {
		t.Fatalf("params %v", p)
	}
}

func TestSendMessageReplyNeedsNoTarget(t *testing.T) {
	f := newMsgFake()
	if code, _, _ := runTmuxMsg(t, f, "send-message", "-r", "m4", "ok"); code != 0 || f.sends[0]["replyTo"] != "m4" {
		t.Fatalf("code %d params %v", code, f.sends)
	}
	if code, _, errOut := runTmuxMsg(t, newMsgFake(), "send-message", "hello"); code != 1 || !strings.Contains(errOut, "-t target") {
		t.Fatalf("code %d err %q", code, errOut)
	}
}

func TestReadMessagesFormatsEachMessage(t *testing.T) {
	f := newMsgFake()
	f.recv = msgRecvReply{Messages: []msgMessage{
		{MessageID: "m2", Thread: "m2", From: msgSender{Address: "%2", Name: strp("researcher")}, Text: "found it"},
	}}
	code, out, _ := runTmuxMsg(t, f, "read-messages", "-p", "-w", "2", "-n", "5", "-F", "#{message_id} #{message_from} #{message_from_name}: #{message_text}")
	if code != 0 || out != "m2 %2 researcher: found it\n" {
		t.Fatalf("code %d out %q", code, out)
	}
	p := f.last("msg.recv")
	if p["as"] != nil || p["peek"] != true || p["waitMs"] != float64(2000) || p["max"] != float64(5) {
		t.Fatalf("params %v", p)
	}
}

func TestReadMessagesAcksWhatItPrinted(t *testing.T) {
	f := newMsgFake()
	f.recv = msgRecvReply{Messages: []msgMessage{{MessageID: "m2", Text: "found it"}}}
	code, _, _ := runTmuxMsg(t, f, "read-messages")
	if ids, _ := json.Marshal(f.last("msg.ack")["ids"]); code != 0 || f.last("msg.recv")["willAck"] != true || string(ids) != `["m2"]` {
		t.Fatalf("code %d recv %v ack %v", code, f.last("msg.recv"), f.last("msg.ack"))
	}
}

func TestWaitForMapsTmuxFlagsAndReissuesAPastTheCapWait(t *testing.T) {
	for flag, method := range map[string]string{"-S": "msg.signal", "-L": "msg.lock", "-U": "msg.unlock"} {
		f := newMsgFake()
		if code, _, _ := runTmuxMsg(t, f, "wait-for", flag, "done"); code != 0 || f.last(method)["channel"] != "done" {
			t.Fatalf("%s: code %d calls %v", flag, code, f.methods())
		}
	}
	// A plain wait the daemon ends at its ten-minute cap is asked again, as tmux would keep waiting.
	waits := 0
	wf := &countingWait{msgFake: newMsgFake(), then: map[string]any{"channel": "done", "ok": true}, waits: &waits}
	var o, e bytes.Buffer
	r := &tmuxRun{daemon: func() (tmuxCaller, error) { return wf, nil }, env: func(k string) string { return map[string]string{"TMUX_PANE": "%1"}[k] },
		cwd: func() (string, error) { return "/", nil }, out: &o, errOut: &e}
	if code, _ := r.run([]string{"wait-for", "done"}); code != 0 || waits != 3 {
		t.Fatalf("code %d waits %d", code, waits)
	}
}

// countingWait times out msg.waitFor twice before answering.
type countingWait struct {
	*msgFake
	then  map[string]any
	waits *int
}

func (c *countingWait) Call(method string, params any) (json.RawMessage, error) {
	if method != "msg.waitFor" {
		return c.msgFake.Call(method, params)
	}
	*c.waits++
	if *c.waits < 3 {
		return json.RawMessage(`{"channel":"done","ok":false,"timedOut":true}`), nil
	}
	return json.Marshal(c.then)
}

func TestWaitForIsNoLongerANoOp(t *testing.T) {
	f := newMsgFake()
	runTmuxMsg(t, f, "wait-for", "x")
	if f.last("msg.waitFor") == nil {
		t.Fatalf("calls %v", f.methods())
	}
}
