package main

import (
	"bytes"
	"encoding/json"
	"strings"
	"testing"
	"time"
)

// fakeEvents answers events.* calls and plays back notifications, then times out like a quiet daemon.
type fakeEvents struct {
	calls  []string
	params []map[string]any
	reply  map[string]string
	notes  []Notification
}

func (f *fakeEvents) Call(method string, params any) (json.RawMessage, error) {
	f.calls = append(f.calls, method)
	raw, _ := json.Marshal(params)
	var p map[string]any
	_ = json.Unmarshal(raw, &p)
	f.params = append(f.params, p)
	if r, ok := f.reply[method]; ok {
		return json.RawMessage(r), nil
	}
	return json.RawMessage(`{}`), nil
}

func (f *fakeEvents) NextNotification(time.Duration) (Notification, error) {
	if len(f.notes) == 0 {
		return Notification{}, ErrWaitTimeout
	}
	n := f.notes[0]
	f.notes = f.notes[1:]
	return n, nil
}

func ev(sub, id, typ string) Notification {
	return Notification{Method: "events.event", Params: json.RawMessage(
		`{"subscriptionId":"` + sub + `","event":{"v":1,"id":"` + id + `","at":1764400000000,"type":"` + typ +
			`","subject":{"processId":"p1","paneId":"%3"},"data":{"exitCode":0}}}`)}
}

func TestEventsWatch_PrintsItsSubscriptionsEvents_AndStopsAtCount(t *testing.T) {
	f := &fakeEvents{
		reply: map[string]string{"events.subscribe": `{"subscriptionId":"s1","gap":false}`},
		notes: []Notification{
			ev("other", "e-x-1", "custom"), // someone else's subscription on this connection
			{Method: "surface.event", Params: json.RawMessage(`{}`)},
			ev("s1", "e-x-2", "process.started"),
			ev("s1", "e-x-3", "process.exited"),
			ev("s1", "e-x-4", "process.exited"),
		},
	}
	var out, errOut bytes.Buffer
	code := runEvents(f, "watch", []string{"--select", "pane:%3", "--type", "process.*", "--count", "2", "--json"}, &out, &errOut)
	if code != 0 {
		t.Fatalf("exit %d: %s", code, errOut.String())
	}
	lines := strings.Split(strings.TrimSpace(out.String()), "\n")
	if len(lines) != 2 || !strings.Contains(lines[0], "e-x-2") || !strings.Contains(lines[1], "e-x-3") {
		t.Fatalf("got %q", lines)
	}
	sel := f.params[0]["selectors"].([]any)
	if sel[0] != "pane:%3" || f.params[0]["types"].([]any)[0] != "process.*" {
		t.Fatalf("subscribe params %v", f.params[0])
	}
}

func TestEventsWatch_TimesOutWith124_AndSaysAGap(t *testing.T) {
	f := &fakeEvents{reply: map[string]string{"events.subscribe": `{"subscriptionId":"s1","gap":true}`}}
	var out, errOut bytes.Buffer
	if code := runEvents(f, "watch", []string{"--since", "e-old-1", "--timeout", "1"}, &out, &errOut); code != exitTimedOut {
		t.Fatalf("exit %d", code)
	}
	if !strings.Contains(errOut.String(), "no longer held") {
		t.Fatalf("no gap notice: %q", errOut.String())
	}
	if f.params[0]["sinceId"] != "e-old-1" {
		t.Fatalf("sinceId not sent: %v", f.params[0])
	}
}

func TestCollectEvents_ReturnsTheBatch_WithTheLastIdToResumeFrom(t *testing.T) {
	f := &fakeEvents{
		reply: map[string]string{"events.subscribe": `{"subscriptionId":"s1"}`},
		notes: []Notification{
			ev("s1", "e-x-5", "process.state"),
			{Method: "events.gap", Params: json.RawMessage(`{"subscriptionId":"s1","fromId":"e-x-6","lost":3,"reason":"overflow"}`)},
			ev("s1", "e-x-9", "process.exited"),
		},
	}
	b, err := collectEvents(f, nil, nil, "e-x-4", time.Second, 10*time.Millisecond, 50)
	if err != nil {
		t.Fatal(err)
	}
	if len(b.Events) != 2 || b.LastID != "e-x-9" || b.TimedOut {
		t.Fatalf("batch %+v", b)
	}
	if len(b.Gaps) != 1 || b.Gaps[0].Lost != 3 {
		t.Fatalf("gaps %+v", b.Gaps)
	}
}

func TestCollectEvents_NothingHappening_IsATimeout_KeepingTheResumePoint(t *testing.T) {
	f := &fakeEvents{reply: map[string]string{"events.subscribe": `{"subscriptionId":"s1"}`}}
	b, err := collectEvents(f, nil, nil, "e-x-4", time.Millisecond, time.Millisecond, 50)
	if err != nil {
		t.Fatal(err)
	}
	if !b.TimedOut || b.LastID != "e-x-4" || len(b.Events) != 0 {
		t.Fatalf("batch %+v", b)
	}
}

func TestEventsEmit_SendsNameAndPayload_AndRefusesANonObject(t *testing.T) {
	f := &fakeEvents{reply: map[string]string{"events.emit": `{"id":"e-x-1","emitted":true}`}}
	var out, errOut bytes.Buffer
	if code := runEvents(f, "emit", []string{"build.done", "--payload", `{"ok":true}`}, &out, &errOut); code != 0 {
		t.Fatalf("exit %d: %s", code, errOut.String())
	}
	if strings.TrimSpace(out.String()) != "e-x-1" || f.params[0]["name"] != "build.done" {
		t.Fatalf("out %q params %v", out.String(), f.params[0])
	}
	if code := runEvents(f, "emit", []string{"x", "--payload", `[1]`}, &out, &errOut); code != 1 {
		t.Fatalf("a non-object payload was sent")
	}
}

func TestParseWhen(t *testing.T) {
	now := time.UnixMilli(1_000_000_000)
	for in, want := range map[string]int64{
		"10m":           1_000_000_000 - 600_000,
		"1d":            1_000_000_000 - 86_400_000,
		"1764400000000": 1764400000000,
	} {
		got, err := parseWhen(in, now)
		if err != nil || got != want {
			t.Errorf("%s: %d %v, want %d", in, got, err, want)
		}
	}
	if _, err := parseWhen("yesterday", now); err == nil {
		t.Error("nonsense accepted")
	}
}

func TestEventLine_NamesTimeTypeAndWho(t *testing.T) {
	line := eventLine(json.RawMessage(`{"id":"e","at":0,"type":"process.exited","subject":{"processId":"p1","paneId":"%3"},"data":{"exitCode":0}}`))
	if !strings.Contains(line, "process.exited") || !strings.Contains(line, "%3 p1") || !strings.Contains(line, `{"exitCode":0}`) {
		t.Fatalf("line %q", line)
	}
}

func TestClient_HoldsNotificationsThatArriveBeforeAReply(t *testing.T) {
	c, req, far := pipeClient(t, 5*time.Second)
	go func() {
		line, _ := req.ReadBytes('\n')
		var r struct {
			ID int64 `json:"id"`
		}
		_ = json.Unmarshal(line, &r)
		_, _ = far.Write([]byte(`{"jsonrpc":"2.0","method":"$/progress","params":{}}` + "\n"))
		_, _ = far.Write([]byte(`{"jsonrpc":"2.0","method":"events.event","params":{"subscriptionId":"s1","event":{"id":"e-1"}}}` + "\n"))
		b, _ := json.Marshal(map[string]any{"jsonrpc": "2.0", "id": r.ID, "result": map[string]any{"subscriptionId": "s1"}})
		_, _ = far.Write(append(b, '\n'))
	}()
	if _, err := c.Call("events.subscribe", map[string]any{}); err != nil {
		t.Fatal(err)
	}
	n, err := c.NextNotification(time.Second)
	if err != nil || n.Method != "events.event" || !strings.Contains(string(n.Params), "e-1") {
		t.Fatalf("held %+v %v", n, err)
	}
}

// A cut-off operation has no exit code; the line says why, so it is not read as a failed command.
func TestEventLineSaysAnOperationWasCutOff(t *testing.T) {
	const words = "not run again"
	cut := eventLine(json.RawMessage(`{"id":"e","at":0,"type":"operation.finished","subject":{},"data":{"operationId":"op-1","state":"cut-off","exitCode":null}}`))
	if !strings.Contains(cut, words) || !strings.Contains(cut, "op-1") {
		t.Fatalf("line: %s", cut)
	}
	failed := eventLine(json.RawMessage(`{"id":"e","at":0,"type":"operation.finished","subject":{},"data":{"operationId":"op-1","state":"exited","exitCode":2}}`))
	if strings.Contains(failed, words) {
		t.Fatalf("a command that ended by itself was not cut off: %s", failed)
	}
}
