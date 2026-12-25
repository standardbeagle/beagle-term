package main

import (
	"bytes"
	"encoding/json"
	"errors"
	"strings"
	"sync"
	"testing"
	"time"
)

// pickDaemon answers surface.* as the session server does, across connections: the n-th waitPick gets the n-th
// answer, "" drops the connection, "block" stands until the test ends.
type pickDaemon struct {
	mu      sync.Mutex
	publish string
	waits   []string
	calls   []string
	params  []map[string]any
	dead    bool
	stop    chan struct{}
}

type pickConn struct{ d *pickDaemon }

func (c pickConn) Close() error { return nil }

func (c pickConn) Call(method string, params any) (json.RawMessage, error) {
	d := c.d
	b, _ := json.Marshal(params)
	var p map[string]any
	_ = json.Unmarshal(b, &p)
	d.mu.Lock()
	d.calls, d.params = append(d.calls, method), append(d.params, p)
	answer := `{}`
	switch method {
	case "surface.publish":
		answer = d.publish
	case "surface.waitPick":
		if len(d.waits) == 0 { // the test is over: only a wait nobody reads any more still asks
			answer = ""
			break
		}
		answer, d.waits = d.waits[0], d.waits[1:]
	}
	d.mu.Unlock()
	switch {
	case answer == "":
		return nil, errors.New("read response: EOF")
	case answer == "block":
		<-d.stop
		return nil, errors.New("closed")
	case strings.HasPrefix(answer, "ERR:"):
		msg, data, _ := strings.Cut(answer[4:], "|")
		return nil, &RPCError{Code: -32602, Message: msg, Data: json.RawMessage(data)}
	}
	return json.RawMessage(answer), nil
}

const publishedPick = `{"surface":{"id":"tbl","pick":{"id":"pick-1","state":"waiting"}},"window":true}`

func runPick(t *testing.T, d *pickDaemon, cancel chan struct{}) (int, []string) {
	t.Helper()
	if d.publish == "" {
		d.publish = publishedPick
	}
	d.stop = make(chan struct{})
	defer close(d.stop)
	var out bytes.Buffer
	p := &picker{cancel: cancel, out: &out, redial: 200 * time.Millisecond, pause: time.Millisecond, dial: func() (callCloser, error) {
		d.mu.Lock()
		defer d.mu.Unlock()
		if d.dead && len(d.calls) > 0 {
			return nil, errors.New("no session server")
		}
		return pickConn{d}, nil
	}}
	code := p.run("tbl", []byte(incidentsDoc))
	return code, strings.Split(strings.TrimSpace(out.String()), "\n")
}

func expectLines(t *testing.T, got []string, want ...string) {
	t.Helper()
	if strings.Join(got, "\n") != strings.Join(want, "\n") {
		t.Fatalf("got\n%s\nwant\n%s", strings.Join(got, "\n"), strings.Join(want, "\n"))
	}
}

func TestPickPrintsEveryStep_AndTheRowsLast(t *testing.T) {
	d := &pickDaemon{waits: []string{
		`{"state":"waiting","window":true}`,  // a poll that ran out: nothing to say
		`{"state":"waiting","window":false}`, // the window went away
		`{"state":"waiting","window":true}`,
		`{"state":"returned","rows":["1","3"],"window":true}`,
	}}
	code, lines := runPick(t, d, nil)
	expectLines(t, lines, `{"state":"waiting","window":true}`, `{"state":"waiting","window":false}`,
		`{"state":"waiting","window":true}`, `{"state":"returned","rows":["1","3"]}`)
	if code != 0 || d.params[0]["pick"] != true || d.params[0]["carrier"] != "prompt" || d.params[2]["window"] != true || d.params[3]["window"] != false {
		t.Fatalf("exit %d, params %v", code, d.params)
	}
}

func TestPickAsksAgainAfterALostConnection(t *testing.T) {
	d := &pickDaemon{waits: []string{"", "", `{"state":"closed","reason":"dismissed","window":true}`}}
	_, lines := runPick(t, d, nil)
	expectLines(t, lines, `{"state":"waiting","window":true}`, `{"state":"closed","reason":"dismissed"}`)
}

func TestPickAsksAgainWhenTheSessionServerIsFullOrBusy(t *testing.T) {
	for _, reason := range []string{serverFullReason, serverBusyReason, "upgrading"} {
		d := &pickDaemon{waits: []string{`ERR:nothing was done|{"reason":"` + reason + `"}`, `{"state":"returned","rows":["2"],"window":true}`}}
		_, lines := runPick(t, d, nil)
		expectLines(t, lines, `{"state":"waiting","window":true}`, `{"state":"returned","rows":["2"]}`)
	}
}

func TestPickThatGivesUpOnTheDaemon_WithdrawsItsButton(t *testing.T) {
	d := &pickDaemon{waits: []string{"not json"}}
	_, lines := runPick(t, d, nil)
	if last := lines[len(lines)-1]; !strings.HasPrefix(last, `{"state":"gone","reason":"bad-reply"`) {
		t.Fatal(last)
	}
	if last := d.calls[len(d.calls)-1]; last != "surface.cancelPick" {
		t.Fatalf("calls %v", d.calls)
	}
}

func TestPickSaysThatTheSessionServerIsGone(t *testing.T) {
	for name, d := range map[string]*pickDaemon{
		"restarted":   {waits: []string{`{"state":"unknown","window":false}`}},
		"abandoned":   {waits: []string{"", `{"state":"cancelled","reason":"abandoned","window":true}`}},
		"no-identity": {waits: []string{`ERR:not a terminal of mine|{"reason":"no-identity"}`}},
		"no-daemon":   {waits: []string{""}, dead: true},
	} {
		_, lines := runPick(t, d, nil)
		if last := lines[len(lines)-1]; !strings.HasPrefix(last, `{"state":"gone","reason":"`+name+`"`) {
			t.Errorf("%s: %s", name, last)
		}
	}
}

func TestPickGivesUpAtOnce_AndTellsTheDaemon(t *testing.T) {
	cancel := make(chan struct{})
	close(cancel)
	d := &pickDaemon{waits: []string{"block"}}
	code, lines := runPick(t, d, cancel)
	expectLines(t, lines, `{"state":"waiting","window":true}`, `{"state":"cancelled","reason":"cancelled"}`)
	d.mu.Lock()
	defer d.mu.Unlock()
	told := false
	for i, m := range d.calls {
		told = told || m == "surface.cancelPick" && d.params[i]["pickId"] == "pick-1"
	}
	if code != 0 || !told {
		t.Fatalf("exit %d, calls %v", code, d.calls)
	}
}

func TestPickSaysWhyItWasRefused(t *testing.T) {
	d := &pickDaemon{publish: `ERR:No BeagleTerm window is open for ticking rows; open BeagleTerm and run the command again|{"reason":"no-window"}`}
	code, lines := runPick(t, d, nil)
	expectLines(t, lines, `{"state":"refused","reason":"no-window","message":"No BeagleTerm window is open for ticking rows; open BeagleTerm and run the command again"}`)
	if code != 1 {
		t.Fatalf("exit %d", code)
	}
	// A session server that ignores `pick` drew a plain table.
	_, lines = runPick(t, &pickDaemon{publish: `{"surface":{"id":"tbl"}}`}, nil)
	if !strings.Contains(lines[0], `"reason":"old-daemon"`) {
		t.Fatal(lines)
	}
}
