package main

import (
	"encoding/json"
	"strings"
	"testing"
	"time"
)

func fullAnswer() (json.RawMessage, error) {
	return nil, &RPCError{Code: -32603, Message: "The session server is full: 64 programs are already waiting on it, the most it takes.",
		Data: json.RawMessage(`{"reason":"server-full","kind":"wait","limit":64}`)}
}

func quietPlaceNote(t *testing.T) *int {
	t.Helper()
	was, n := saysWaitingForPlace, 0
	saysWaitingForPlace = func(error) { n++ }
	t.Cleanup(func() { saysWaitingForPlace = was })
	return &n
}

// More refusals than a wait follows replaces: a full server is not one of those, and the run's result still comes.
func TestWait_AsksAFullServerAgainUntilThereIsAPlace(t *testing.T) {
	said := quietPlaceNote(t)
	calls, refusals := 0, maxReplaceFollows+3
	var made []*fakeOpCaller
	next := func() *fakeOpCaller {
		f := &fakeOpCaller{calls: &calls, answers: []func() (json.RawMessage, error){func() (json.RawMessage, error) {
			if calls <= refusals {
				return fullAnswer()
			}
			return json.RawMessage(`{"done":true,"state":"exited","exitCode":0}`), nil
		}}}
		made = append(made, f)
		return f
	}
	res, last, err := waitAcrossReplace(next(), func() (opCaller, error) { return next(), nil },
		map[string]any{"operationId": "op-1"}, func(time.Duration) {})
	if err != nil || opExitStatus("wait", res) != 0 {
		t.Fatalf("res = %s, err = %v", res, err)
	}
	if calls != refusals+1 || *said != 1 {
		t.Fatalf("calls = %d, said = %d", calls, *said)
	}
	for _, f := range made[:len(made)-1] {
		if !f.closed {
			t.Fatal("a refused wait must give up its connection while it waits for a place")
		}
	}
	if last != opCaller(made[len(made)-1]) {
		t.Fatal("ended on another client")
	}
}

// A wait whose own time is over ends with the refusal, which is not the run's failure.
func TestWait_OnAFullServerEndsWithItsOwnExitStatus(t *testing.T) {
	quietPlaceNote(t)
	calls := 0
	next := func() *fakeOpCaller {
		return &fakeOpCaller{calls: &calls, answers: []func() (json.RawMessage, error){fullAnswer}}
	}
	_, _, err := waitAcrossReplace(next(), func() (opCaller, error) { return next(), nil },
		map[string]any{"operationId": "op-1", "timeoutMs": 0}, func(time.Duration) {})
	if !serverFull(err) {
		t.Fatalf("err = %v", err)
	}
	if text, code := refusalText(err, "", nil); code != exitServerFull || !strings.Contains(text, serverFullText) {
		t.Fatalf("text = %q, code = %d", text, code)
	}
}

func TestExitStatusFor(t *testing.T) {
	_, full := fullAnswer()
	for msg, want := range map[string]int{full.Error(): exitServerFull, "auth failed: " + full.Error(): exitServerFull, "no such thing": 1} {
		if got := exitStatusFor(msg); got != want {
			t.Errorf("%q: %d, want %d", msg, got, want)
		}
	}
}

// A session server from before the kinds of place says so in a notification and closes the connection.
func TestCall_ReadsTheOldServersRefusal(t *testing.T) {
	socketPath, cleanup := mockServer(t, func(map[string]any) map[string]any {
		return map[string]any{"jsonrpc": "2.0", "method": clientLimitNotice,
			"params": map[string]any{"message": "session server client limit reached", "maxClients": 16}}
	})
	defer cleanup()
	client, err := Connect(socketPath)
	if err != nil {
		t.Fatal(err)
	}
	defer client.Close()
	err = client.Authenticate("key")
	if !serverFull(err) || !strings.Contains(err.Error(), "16 programs") || exitStatusFor(err.Error()) != exitServerFull {
		t.Fatalf("err = %v", err)
	}
}

// An ordinary call asks again for a moment, on a new connection.
func TestCall_AsksAFullServerAgain(t *testing.T) {
	answer := func(result map[string]any) string {
		path, cleanup := mockServer(t, func(req map[string]any) map[string]any {
			reply := map[string]any{"jsonrpc": "2.0", "id": req["id"]}
			for k, v := range result {
				reply[k] = v
			}
			return reply
		})
		t.Cleanup(cleanup)
		return path
	}
	full := answer(map[string]any{"error": map[string]any{"code": -32603, "message": "The session server is full.", "data": map[string]any{"reason": "server-full"}}})
	free := answer(map[string]any{"result": map[string]any{"ok": true}})

	client, err := Connect(full)
	if err != nil {
		t.Fatal(err)
	}
	client.redial = func() (*Client, error) { return Connect(free) }
	defer func() { client.Close() }()
	res, err := client.Call("operation.list", nil)
	if err != nil || !strings.Contains(string(res), "ok") {
		t.Fatalf("res = %s, err = %v", res, err)
	}
}
