package main

import (
	"bytes"
	"encoding/json"
	"net"
	"path/filepath"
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

// The old server can be gone before the request is written: the reason is still there to be read.
func TestCall_ReadsTheOldServersRefusalWhenItHasAlreadyClosed(t *testing.T) {
	socketPath := filepath.Join(shortTempDir(t), "control.sock")
	listener, err := net.Listen("unix", socketPath)
	if err != nil {
		t.Fatal(err)
	}
	defer listener.Close()
	closed := make(chan struct{})
	go func() {
		defer close(closed)
		conn, err := listener.Accept()
		if err != nil {
			return
		}
		_, _ = conn.Write([]byte(`{"jsonrpc":"2.0","method":"` + clientLimitNotice + `","params":{"maxClients":16}}` + "\n"))
		_ = conn.Close()
	}()
	client, err := Connect(socketPath)
	if err != nil {
		t.Fatal(err)
	}
	defer client.Close()
	<-closed
	if _, err := client.Call("operation.list", nil); !serverFull(err) {
		t.Fatalf("err = %v", err)
	}
}

// Asking for a place counts as part of the wait: one of 50 ms is over before the second try.
func TestCall_AsksForAPlaceNoLongerThanTheWaitItself(t *testing.T) {
	calls := 0
	socketPath, cleanup := mockServer(t, func(req map[string]any) map[string]any {
		calls++
		return map[string]any{"jsonrpc": "2.0", "id": req["id"], "error": map[string]any{"code": -32603,
			"message": "The session server is full.", "data": map[string]any{"reason": serverFullReason}}}
	})
	client, err := Connect(socketPath)
	if err != nil {
		t.Fatal(err)
	}
	client.redial = func() (*Client, error) { t.Fatal("asked again"); return nil, nil }
	_, err = client.Call("operation.wait", map[string]any{"timeoutMs": 50})
	client.Close()
	cleanup()
	if !serverFull(err) || calls != 1 {
		t.Fatalf("err = %v, calls = %d", err, calls)
	}
	less, inTime := withLessWait(map[string]any{"waitMs": 5000, "as": "me"}, 2*time.Second)
	if p := less.(map[string]any); !inTime || p["waitMs"] != 3000 || p["as"] != "me" {
		t.Fatalf("less = %v, inTime = %v", less, inTime)
	}
}

// Every command that prints its own failures says a full server with the same exit status.
func TestCommands_OnAFullServerExitWithItsStatus(t *testing.T) {
	calls := 0
	full := func() caller {
		return &fakeOpCaller{calls: &calls, answers: []func() (json.RawMessage, error){fullAnswer, fullAnswer, fullAnswer}}
	}
	var out, errOut bytes.Buffer
	noStdin := func() (string, error) { return "", nil }
	for name, code := range map[string]int{
		"msg":        runMsg(full(), "recv", nil, false, noStdin, &out, &errOut),
		"notice":     runNotice(full(), "wait", []string{"n-1"}, false, noticeEnv{getwd: noStdin, now: time.Now}, &out, &errOut),
		"shutdown":   runShutdown(full(), "status", nil, false, &out, &errOut),
		"procs":      runProcs(full(), "leftover", nil, false, &out, &errOut),
		"containers": runContainers(full(), "list", nil, false, &out, &errOut),
		"secret":     runSecret(full(), "run", []string{"A_KEY", "--", "true"}, nil, &out, &errOut),
	} {
		if code != exitServerFull {
			t.Errorf("%s: exit status %d, want %d", name, code, exitServerFull)
		}
	}
	if t.Failed() {
		t.Log(errOut.String())
	}
}

// The waits on a person or another program ask a full server again, like op wait. A look at the mailbox does not wait.
func TestFollowingCaller_AsksAFullServerAgain(t *testing.T) {
	quietPlaceNote(t)
	for method, params := range map[string]map[string]any{
		"notice.waitAction": {"timeoutMs": int64(600000)}, "msg.recv": {"waitMs": 600000}, "msg.waitFor": {},
	} {
		calls := 0
		answer := func(a func() (json.RawMessage, error)) *fakeOpCaller {
			return &fakeOpCaller{calls: &calls, answers: []func() (json.RawMessage, error){a}}
		}
		f := &followingCaller{c: answer(fullAnswer), sleep: func(time.Duration) {}, connect: func() (opCaller, error) {
			return answer(func() (json.RawMessage, error) { return json.RawMessage(`{}`), nil }), nil
		}}
		if _, err := f.Call(method, params); err != nil || calls != 2 {
			t.Errorf("%s: err = %v, calls = %d", method, err, calls)
		}
	}
	calls := 0
	look := &followingCaller{c: &fakeOpCaller{calls: &calls, answers: []func() (json.RawMessage, error){fullAnswer}}}
	if _, err := look.Call("msg.recv", map[string]any{}); !serverFull(err) {
		t.Errorf("a look: err = %v", err)
	}
}

// The last try carries a millisecond, never 0: a daemon that reads 0 as "not given" waits ten minutes on it.
func TestFollowingCaller_TheLastTryNeverSaysZero(t *testing.T) {
	quietPlaceNote(t)
	calls := 0
	last := &fakeOpCaller{calls: &calls, answers: []func() (json.RawMessage, error){func() (json.RawMessage, error) { return json.RawMessage(`{}`), nil }}}
	f := &followingCaller{c: &fakeOpCaller{calls: &calls, answers: []func() (json.RawMessage, error){fullAnswer}},
		sleep: time.Sleep, connect: func() (opCaller, error) { return last, nil }}
	if _, err := f.Call("notice.waitAction", map[string]any{"id": "n-1", "timeoutMs": int64(20)}); err != nil {
		t.Fatal(err)
	}
	if got := last.asked[0]["timeoutMs"]; got != 1 {
		t.Fatalf("timeoutMs = %v, want 1", got)
	}
}

// A busy server did nothing either, and says so with the same exit status.
func TestServerBusy_IsNotTheRunsFailure(t *testing.T) {
	err := &RPCError{Code: -32603, Message: serverBusyText, Data: json.RawMessage(`{"reason":"` + serverBusyReason + `"}`)}
	if !serverFull(err) || exitStatusFor(err.Error()) != exitServerFull {
		t.Fatalf("err = %v", err)
	}
}

// "Only look" asks once: it does not spend serverFullWindow on a full server.
func TestWithLessWait_OnlyLookingAsksOnce(t *testing.T) {
	if _, inTime := withLessWait(map[string]any{"timeoutMs": 0}, time.Second); inTime {
		t.Fatal("a wait of 0 was asked again")
	}
}

func TestWithLessWait_ItsLastMillisecondIsNotZero(t *testing.T) {
	less, inTime := withLessWait(map[string]any{"timeoutMs": 1000}, time.Second-time.Microsecond)
	if !inTime || less.(map[string]any)["timeoutMs"] != 1 {
		t.Fatalf("less = %v, inTime = %v", less, inTime)
	}
}
