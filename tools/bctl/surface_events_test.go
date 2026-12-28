package main

import (
	"encoding/json"
	"errors"
	"reflect"
	"strings"
	"testing"
	"time"
)

func resetHeard(t *testing.T) {
	t.Helper()
	clear := func() { heardEvents.Lock(); heardEvents.ids = nil; heardEvents.Unlock() }
	clear()
	t.Cleanup(clear)
}

// keeper is a daemon that keeps an event until it is acknowledged. lose drops that many surface.waitEvent replies
// after handling the request; loseAck does the same to surface.ack before handling it.
type keeper struct {
	events        []map[string]any
	lose, loseAck int
	posts         int
	onPost        func(k *keeper)
}

func (k *keeper) Close() error { return nil }

func (k *keeper) heard(ids any) {
	l, _ := ids.([]string)
	for _, id := range l {
		for i, e := range k.events {
			if e["eventId"] == id {
				k.events = append(k.events[:i:i], k.events[i+1:]...)
				break
			}
		}
	}
}

func (k *keeper) Call(method string, params any) (json.RawMessage, error) {
	p, _ := params.(map[string]any)
	switch method {
	case "surface.waitEvent":
		if p["ack"] == nil {
			return nil, errors.New("this bctl must acknowledge")
		}
		k.heard(p["ack"])
		if k.lose > 0 {
			k.lose--
			return nil, errors.New("broken pipe")
		}
		ev := k.events
		if ev == nil {
			ev = []map[string]any{}
		}
		return json.Marshal(map[string]any{"events": ev, "needsAck": true})
	case "surface.ack":
		if k.loseAck > 0 {
			k.loseAck--
			return nil, errors.New("broken pipe")
		}
		k.heard(p["ids"])
		return json.RawMessage(`{}`), nil
	case "surface.post", "surface.update":
		k.posts++
		if k.onPost != nil {
			k.onPost(k)
		}
		return json.RawMessage(`{"surface":{}}`), nil
	}
	return json.RawMessage(`{"surfaces":[]}`), nil
}

func press(id, action string, values map[string]any) map[string]any {
	return map[string]any{"eventId": id, "surfaceId": "plan", "type": "action", "actionId": action, "values": values, "at": "2026-12-19T09:00:00Z"}
}

func following(k *keeper) *followingCaller {
	return &followingCaller{c: k, first: k, sleep: func(time.Duration) {}, connect: func() (opCaller, error) { return k, nil }}
}

func TestSurfaceAsk_ALostReplyIsAskedForAgain_AndAcknowledgedOnce(t *testing.T) {
	resetHeard(t)
	k := &keeper{}
	k.onPost = func(k *keeper) { k.events, k.lose = append(k.events, press("e-1", "approve", nil)), 1 }
	got, err := askSurface(following(k), "", "plan", map[string]any{"id": "plan"}, 30)
	if err != nil || got != `{"answer":"approve"}` {
		t.Fatalf("%s %v", got, err)
	}
	if len(k.events) != 0 {
		t.Fatalf("the answer was not acknowledged: %v", k.events)
	}
}

func TestSurfaceAsk_AnOldAnswerNobodyReadIsHandedOver_NeverAsTheNewOne(t *testing.T) {
	resetHeard(t)
	k := &keeper{events: []map[string]any{press("e-old", "approve", map[string]any{"comment": "go"})}}
	k.onPost = func(k *keeper) { k.events = append(k.events, press("e-new", "reject", nil)) }
	got, err := askSurface(k, "", "plan", map[string]any{"id": "plan"}, 30)
	if err != nil {
		t.Fatal(err)
	}
	var r struct {
		Answer  string
		Earlier []struct {
			Answer string
			Values map[string]any
		}
	}
	if err := json.Unmarshal([]byte(got), &r); err != nil {
		t.Fatal(err)
	}
	if r.Answer != "reject" || len(r.Earlier) != 1 || r.Earlier[0].Answer != "approve" || r.Earlier[0].Values["comment"] != "go" {
		t.Fatalf("%s", got)
	}
	if len(k.events) != 0 {
		t.Fatalf("left %v", k.events)
	}
}

func TestWaitSurfaceEvents_AnAcknowledgementThatDidNotArriveGoesWithTheNextWait(t *testing.T) {
	resetHeard(t)
	k := &keeper{events: []map[string]any{press("e-1", "approve", nil)}, loseAck: 1}
	first, err := waitSurfaceEvents(k, map[string]any{"as": ""})
	if err != nil || strings.Contains(string(first.raw), "needsAck") {
		t.Fatalf("%v %s", err, first.raw)
	}
	first.ackAll()
	if len(k.events) != 1 {
		t.Fatal("the fake should still hold the event")
	}
	again, err := waitSurfaceEvents(k, map[string]any{"as": ""})
	if err != nil || len(again.ids) != 0 || len(heardEvents.ids) != 0 {
		t.Fatalf("the same event was handed over twice: %v %v", again, err)
	}
}

// A daemon from before acknowledgement ignores `ack`, and is never sent surface.ack.
func TestWaitSurfaceEvents_AnOlderDaemonIsNotAcknowledged(t *testing.T) {
	resetHeard(t)
	reply := `{"events":[{"eventId":"e7","type":"action","actionId":"approve"}]}`
	c := &fakeCaller{answers: map[string][]string{"surface.waitEvent": {reply}}}
	got, err := waitSurfaceEvents(c, map[string]any{"as": ""})
	if err != nil || string(got.raw) != reply {
		t.Fatalf("%s %v", got.raw, err)
	}
	got.ackAll()
	got.ackLater(1)
	if c.last("surface.ack") != nil || len(heardEvents.ids) != 0 {
		t.Fatal("acknowledged to a daemon that did not ask for it")
	}
}

func TestInterview_PartsAndTheAnswerAreAcknowledged_AndALostReplyIsReadAgain(t *testing.T) {
	resetHeard(t)
	asked := false
	k := &keeper{}
	k.onPost = func(k *keeper) {
		if asked {
			return
		}
		asked, k.lose = true, 1
		k.events = append(k.events,
			press("e-stale", "answer", map[string]any{"round": 0.0}),
			press("e-1", "answer", map[string]any{"round": 1.0, "answers": map[string]any{"store": map[string]any{"choice": "sqlite"}}}))
	}
	out, err := runInterview(following(k), interviewRequest{Questions: mustJSON(t, twoQuestions), Wait: 30})
	if err != nil || out["status"] != "answered" {
		t.Fatalf("%v %v", out, err)
	}
	if len(k.events) != 0 {
		t.Fatalf("not acknowledged: %v", k.events)
	}
}

func TestInterview_AnAnswerLeftByARestartedDaemonIsReturned_AndUnreadRoundsComeWithTheNext(t *testing.T) {
	resetHeard(t)
	values := map[string]any{"round": 2.0, "answers": map[string]any{"store": map[string]any{"choice": "sqlite"}}}
	k := &keeper{events: []map[string]any{press("e-1", "answer", values)}}
	out, err := runInterview(k, interviewRequest{Wait: 30})
	if err != nil || out["status"] != "answered" {
		t.Fatalf("%v %v", out, err)
	}
	e := out["earlier"].([]any)[0].(map[string]any)
	if e["round"] != 2 || !reflect.DeepEqual(e["values"], values) || len(k.events) != 0 {
		t.Fatalf("%v, left %v", e, k.events)
	}

	k = &keeper{events: []map[string]any{press("e-2", "answer", values)}}
	k.onPost = func(k *keeper) {
		if k.posts == 1 {
			k.events = append(k.events, press("e-3", "dismissed", map[string]any{"round": 1.0}))
			k.events[1]["type"] = "dismissed"
		}
	}
	out, err = runInterview(k, interviewRequest{Questions: mustJSON(t, twoQuestions), Wait: 30})
	if err != nil || out["status"] != "dismissed" || len(out["earlier"].([]any)) != 1 {
		t.Fatalf("%v %v", out, err)
	}
}

func TestInterview_AnUnreadRoundKeepsTheUsersOwnWords(t *testing.T) {
	raw := []byte(`{"events":[{"type":"action","actionId":"answer","values":{"round":1,"answers":{},"note":"it needs no log"}}]}`)
	asked := map[string]any{"round": 1.0, "questions": []any{map[string]any{"id": "store", "title": "Where?", "kind": "text"}}}
	e := earlierRounds(&surfaceEvents{raw: raw}, asked)[0].(map[string]any)
	if e["note"] != "it needs no log" {
		t.Fatalf("%v", e)
	}
}
