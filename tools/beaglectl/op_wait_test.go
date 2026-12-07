package main

import (
	"encoding/json"
	"errors"
	"testing"
	"time"
)

type fakeOpCaller struct {
	answers []func() (json.RawMessage, error)
	calls   *int
	closed  bool
	asked   []map[string]any
}

func (f *fakeOpCaller) Call(method string, params any) (json.RawMessage, error) {
	*f.calls++
	p, _ := params.(map[string]any)
	cp := map[string]any{}
	for k, v := range p {
		cp[k] = v
	}
	f.asked = append(f.asked, cp)
	a := f.answers[0]
	f.answers = f.answers[1:]
	return a()
}

func (f *fakeOpCaller) Close() error { f.closed = true; return nil }

// A wait whose daemon is replaced follows it: the next daemon answers for the same id with the re-run's result.
func TestWaitAcrossReplace_FollowsTheDaemonToTheReRun(t *testing.T) {
	calls := 0
	first := &fakeOpCaller{calls: &calls, answers: []func() (json.RawMessage, error){
		func() (json.RawMessage, error) { return nil, errors.New("read: connection reset by peer") },
	}}
	second := &fakeOpCaller{calls: &calls, answers: []func() (json.RawMessage, error){
		func() (json.RawMessage, error) {
			return json.RawMessage(`{"operationId":"op-new","state":"exited","done":true,"exitCode":0,"attempt":2,"restartedFrom":"op-old"}`), nil
		},
	}}
	connects := 0
	res, last, err := waitAcrossReplace(first, func() (opCaller, error) {
		connects++
		if connects < 2 {
			return nil, errors.New("no daemon yet")
		}
		return second, nil
	}, map[string]any{"operationId": "op-old", "timeoutMs": 60_000}, func(time.Duration) {})
	if err != nil {
		t.Fatalf("err = %v", err)
	}
	if last != opCaller(second) || !first.closed {
		t.Fatalf("expected to end on the new daemon's client and close the dead one")
	}
	var op struct {
		Attempt int    `json:"attempt"`
		From    string `json:"restartedFrom"`
	}
	_ = json.Unmarshal(res, &op)
	if op.Attempt != 2 || op.From != "op-old" {
		t.Fatalf("res = %s", res)
	}
	if second.asked[0]["operationId"] != "op-old" {
		t.Fatalf("the next daemon must be asked under the same id: %v", second.asked[0])
	}
	if ms, _ := second.asked[0]["timeoutMs"].(int); ms <= 0 || ms > 60_000 {
		t.Fatalf("the remaining time should carry over, got %v", second.asked[0]["timeoutMs"])
	}
}

// The daemon's own answer ends the wait: not-found after a replace is a verdict, not a dropped connection.
func TestWaitAcrossReplace_ADaemonAnswerIsFinal(t *testing.T) {
	calls := 0
	only := &fakeOpCaller{calls: &calls, answers: []func() (json.RawMessage, error){
		func() (json.RawMessage, error) {
			return nil, &RPCError{Code: -32602, Message: "Operation 'op-x' not found", Data: json.RawMessage(`{"reason":"not-found"}`)}
		},
	}}
	_, _, err := waitAcrossReplace(only, func() (opCaller, error) {
		t.Fatal("must not reconnect on a daemon's answer")
		return nil, nil
	}, map[string]any{"operationId": "op-x"}, func(time.Duration) {})
	var rpc *RPCError
	if !errors.As(err, &rpc) || rpc.Reason() != "not-found" || calls != 1 {
		t.Fatalf("err = %v, calls = %d", err, calls)
	}
}
