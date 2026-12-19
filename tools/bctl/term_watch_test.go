package main

import (
	"bytes"
	"encoding/json"
	"strings"
	"testing"
	"time"
)

// fakeWatch answers process.watch (or refuses it) and plays back notifications, then times out.
type fakeWatch struct {
	params map[string]any
	reply  string
	err    error
	notes  []Notification
}

func (f *fakeWatch) Call(method string, params any) (json.RawMessage, error) {
	raw, _ := json.Marshal(params)
	_ = json.Unmarshal(raw, &f.params)
	if method != "process.watch" {
		return json.RawMessage(`{}`), nil
	}
	if f.err != nil {
		return nil, f.err
	}
	return json.RawMessage(f.reply), nil
}

func (f *fakeWatch) NextNotification(time.Duration) (Notification, error) {
	if len(f.notes) == 0 {
		return Notification{}, ErrWaitTimeout
	}
	n := f.notes[0]
	f.notes = f.notes[1:]
	return n, nil
}

func wl(watchID, event string) Notification {
	return Notification{Method: "process.watchEvent", Params: json.RawMessage(`{"watchId":"` + watchID + `","event":` + event + `}`)}
}

const (
	watchReply = `{"watchId":"w-1","processId":"p1","daemonInstanceId":"inst","intervalMs":50}`
	snapLine   = `{"type":"snapshot","seq":1,"at":1,"processId":"p1","reason":"start","rev":10,"cols":20,"rows":3,"alt":false,"cursor":{"row":0,"col":2,"visible":true},"lines":["$ ","",""],"state":"idle"}`
	deltaLine  = `{"type":"delta","seq":2,"at":2,"rev":12,"changes":[{"row":1,"text":"hello"}],"cursor":{"row":2,"col":0,"visible":true}}`
	stateLine  = `{"type":"state","seq":3,"at":3,"state":"working","from":"idle"}`
	exitLine   = `{"type":"exit","seq":4,"at":4,"exitCode":0}`
)

func TestTermWatchJSON_PrintsItsOwnLinesAsSent_AndEndsAtTheExit(t *testing.T) {
	f := &fakeWatch{reply: watchReply, notes: []Notification{
		{Method: "events.event", Params: json.RawMessage(`{}`)},
		wl("someone-else", deltaLine),
		wl("w-1", snapLine), wl("w-1", deltaLine), wl("w-1", stateLine), wl("w-1", exitLine),
		wl("w-1", deltaLine), // never read: the exit is the end
	}}
	var out, errOut bytes.Buffer
	code := runTermWatch(f, []string{"p1", "--json", "--styles"}, &out, &errOut)
	if code != 0 {
		t.Fatalf("exit %d: %s", code, errOut.String())
	}
	if f.params["processId"] != "p1" || f.params["styles"] != true {
		t.Fatalf("params %v", f.params)
	}
	lines := strings.Split(strings.TrimSpace(out.String()), "\n")
	want := []string{snapLine, deltaLine, stateLine, exitLine}
	if len(lines) != len(want) {
		t.Fatalf("got %d lines:\n%s", len(lines), out.String())
	}
	for i := range want {
		if lines[i] != want[i] {
			t.Errorf("line %d:\n got %s\nwant %s", i, lines[i], want[i])
		}
	}
}

func TestTermWatchHuman_ShowsTheScreenThenTheRowsThatChanged(t *testing.T) {
	f := &fakeWatch{reply: watchReply, notes: []Notification{wl("w-1", snapLine), wl("w-1", deltaLine), wl("w-1", stateLine), wl("w-1", exitLine)}}
	var out, errOut bytes.Buffer
	if code := runTermWatch(f, []string{"p1"}, &out, &errOut); code != 0 {
		t.Fatalf("exit %d: %s", code, errOut.String())
	}
	got := out.String()
	for _, want := range []string{"== snapshot 20x3 (start) state=idle", "$", "  1| hello", "-- state idle -> working", "-- exit 0"} {
		if !strings.Contains(got, want) {
			t.Errorf("missing %q in:\n%s", want, got)
		}
	}
}

func TestTermWatch_CountTimeoutAndRefusals(t *testing.T) {
	var out, errOut bytes.Buffer
	f := &fakeWatch{reply: watchReply, notes: []Notification{wl("w-1", snapLine), wl("w-1", deltaLine)}}
	if code := runTermWatch(f, []string{"p1", "--json", "--count", "1"}, &out, &errOut); code != 0 {
		t.Fatalf("--count 1: exit %d", code)
	}
	if n := strings.Count(strings.TrimSpace(out.String()), "\n") + 1; n != 1 {
		t.Fatalf("--count 1 printed %d lines", n)
	}

	f = &fakeWatch{reply: watchReply, notes: []Notification{wl("w-1", snapLine)}}
	if code := runTermWatch(f, []string{"p1", "--timeout", "0.05"}, &out, &errOut); code != exitTimedOut {
		t.Fatalf("a quiet terminal must time out with %d, got %d", exitTimedOut, code)
	}

	f = &fakeWatch{err: &RPCError{Code: -32602, Message: "No live terminal p9", Data: json.RawMessage(`{"reason":"not-found"}`)}}
	errOut.Reset()
	if code := runTermWatch(f, []string{"p9"}, &out, &errOut); code != exitNotFound {
		t.Fatalf("not-found must exit %d, got %d", exitNotFound, code)
	}
	f = &fakeWatch{err: &RPCError{Code: -32602, Message: "Refused: a terminal cannot watch itself", Data: json.RawMessage(`{"reason":"self"}`)}}
	errOut.Reset()
	if code := runTermWatch(f, []string{"p1"}, &out, &errOut); code != 1 || !strings.Contains(errOut.String(), "cannot watch itself") {
		t.Fatalf("self: exit %d, %q", code, errOut.String())
	}
	if code := runTermWatch(&fakeWatch{reply: watchReply}, nil, &out, &errOut); code != 1 {
		t.Fatalf("no id must be a usage error, got %d", code)
	}
}

func TestCollectWatch_ScreenAtOnce_ThenWhatChangedSinceIt(t *testing.T) {
	// No since: the whole screen at once, and where to continue from.
	f := &fakeWatch{reply: watchReply, notes: []Notification{wl("w-1", snapLine), wl("w-1", deltaLine)}}
	r, err := collectWatch(f, "p1", "", time.Second, 10*time.Millisecond)
	if err != nil {
		t.Fatal(err)
	}
	if !r.Full || r.Since != "inst:10" || r.Screen != "$" || r.State != "idle" || r.Cols != 20 {
		t.Fatalf("first call: %+v", r)
	}

	// The since it returned: wait for the change, fold it in, say which rows moved.
	f = &fakeWatch{reply: watchReply, notes: []Notification{wl("w-1", snapLine), wl("w-1", deltaLine), wl("w-1", stateLine)}}
	r, err = collectWatch(f, "p1", "inst:10", time.Second, 10*time.Millisecond)
	if err != nil {
		t.Fatal(err)
	}
	if r.Full || r.Since != "inst:12" || r.Screen != "$\nhello" || r.State != "working" || r.StateFrom != "idle" ||
		len(r.ChangedRows) != 1 || r.ChangedRows[0] != 1 || r.Cursor.Row != 2 {
		t.Fatalf("second call: %+v", r)
	}

	// Nothing happens: timedOut, the same screen.
	f = &fakeWatch{reply: watchReply, notes: []Notification{wl("w-1", snapLine)}}
	r, err = collectWatch(f, "p1", "inst:10", 10*time.Millisecond, 10*time.Millisecond)
	if err != nil || !r.TimedOut || r.Since != "inst:10" {
		t.Fatalf("quiet: %+v %v", r, err)
	}

	// Another daemon's since (a restart) is a whole screen, never a diff against the wrong one.
	f = &fakeWatch{reply: watchReply, notes: []Notification{wl("w-1", snapLine)}}
	r, _ = collectWatch(f, "p1", "other:10", time.Second, 10*time.Millisecond)
	if !r.Full {
		t.Fatalf("a stale since must return the full screen: %+v", r)
	}

	// The exit ends the wait.
	f = &fakeWatch{reply: watchReply, notes: []Notification{wl("w-1", snapLine), wl("w-1", exitLine)}}
	r, _ = collectWatch(f, "p1", "inst:10", time.Second, time.Second)
	if r.Exited == nil || r.Exited.ExitCode == nil || *r.Exited.ExitCode != 0 {
		t.Fatalf("exit: %+v", r)
	}
}

func TestTerminalWatchIsAnMCPTool(t *testing.T) {
	for _, tool := range mcpTools() {
		if tool.Name == "terminal_watch" {
			return
		}
	}
	t.Fatal("terminal_watch is not listed")
}
