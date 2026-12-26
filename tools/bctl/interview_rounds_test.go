package main

import (
	"encoding/json"
	"fmt"
	"strings"
	"testing"
)

// rounds is the daemon as two askers of one interview see it: the page's data, the acts not yet acknowledged, and what
// is archived. onWait is what happens while a wait is parked in the daemon.
type rounds struct {
	t        *testing.T
	data     map[string]any
	events   []map[string]any
	archive  []map[string]any
	waits    int
	onWait   func(r *rounds)
	answered bool
}

func (r *rounds) Call(method string, params any) (json.RawMessage, error) {
	p, _ := params.(map[string]any)
	switch method {
	case "surface.list":
		if r.data == nil {
			return json.RawMessage(`{"surfaces":[]}`), nil
		}
		return json.Marshal(map[string]any{"surfaces": []any{map[string]any{
			"id": "bifrost-split", "ownerProcessId": "p1", "kind": "frame", "state": "fresh", "data": r.data,
		}}})
	case "surface.post", "surface.update":
		b, _ := json.Marshal(p["data"])
		r.data = map[string]any{}
		_ = json.Unmarshal(b, &r.data)
		if r.data["status"] == "asking" {
			r.answered = false
		}
		return json.RawMessage(`{"surface":{}}`), nil
	case "surface.waitEvent":
		r.ack(p["ack"])
		reply := map[string]any{"needsAck": true}
		if p["waitMs"] != nil {
			r.waits++
			if r.waits > 5 {
				r.t.Fatal("the wait never ends")
			}
			if hook := r.onWait; hook != nil {
				r.onWait = nil
				hook(r)
			}
			if len(r.events) == 0 && r.answered {
				if p["tellAnswered"] != true {
					r.t.Fatal("parked on an interview that has its answer, and nothing would tell")
				}
				reply["answered"] = true
			}
		}
		ev := r.events
		if ev == nil {
			ev = []map[string]any{}
		}
		reply["events"] = ev
		return json.Marshal(reply)
	case "surface.ack":
		r.ack(p["ids"])
		return json.RawMessage(`{}`), nil
	case "surface.archiveList":
		return json.Marshal(map[string]any{"entries": r.archive})
	}
	return nil, fmt.Errorf("unexpected %s", method)
}

func (r *rounds) ack(ids any) {
	l, _ := ids.([]string)
	for _, id := range l {
		for i, e := range r.events {
			if e["eventId"] == id {
				r.events = append(r.events[:i:i], r.events[i+1:]...)
				break
			}
		}
	}
}

func roundData(round int, status string) map[string]any {
	return map[string]any{"app": interviewApp, "round": float64(round), "status": status, "questions": []any{
		map[string]any{"id": "split", "title": "Split it?", "kind": "text"},
	}}
}

// The second asker's round goes up, and the user answers it.
func (r *rounds) askAgainAndAnswer(text string) {
	r.data = roundData(2, "asking")
	r.events = append(r.events, press("e-2", "answer", map[string]any{"round": 2.0,
		"answers": map[string]any{"split": map[string]any{"text": text}}}))
	r.archive = []map[string]any{{"archiveId": "post-9", "id": "bifrost-split", "ownerProcessId": "p1", "outcome": "submitted"}}
}

func waitReq() interviewRequest { return interviewRequest{Self: "p1", ID: "bifrost-split", Wait: 600} }

func TestInterviewWait_AskWaitAskAgainAnswer_TheWaitGetsTheAnswerWithItsRound(t *testing.T) {
	resetHeard(t)
	r := &rounds{t: t, data: roundData(1, "asking")}
	r.onWait = func(r *rounds) { r.askAgainAndAnswer("yes") }
	out, err := runInterview(r, waitReq())
	if err != nil || out["status"] != "answered" || out["round"] != 2 || !strings.Contains(out["text"].(string), "yes") {
		t.Fatalf("%v %v", out, err)
	}
	if len(r.events) != 0 || r.data["status"] != "thinking" || r.data["round"] != 2.0 || r.waits != 1 {
		t.Fatalf("left %v, page %v, %d waits", r.events, r.data, r.waits)
	}
}

func TestInterviewWait_AnAnswerToAnEarlierRoundIsHandedOver_NotDropped(t *testing.T) {
	resetHeard(t)
	r := &rounds{t: t, data: roundData(2, "asking")}
	r.onWait = func(r *rounds) {
		r.events = append(r.events,
			press("e-1", "answer", map[string]any{"round": 1.0, "note": "from before"}),
			press("e-2", "answer", map[string]any{"round": 2.0}))
	}
	out, err := runInterview(r, waitReq())
	earlier, _ := out["earlier"].([]any)
	if err != nil || out["round"] != 2 || len(earlier) != 1 || earlier[0].(map[string]any)["round"] != 1 {
		t.Fatalf("%v %v", out, err)
	}
}

func TestInterviewWait_ADismissalSaysTheRoundThatWasUp(t *testing.T) {
	resetHeard(t)
	r := &rounds{t: t, data: roundData(1, "asking")}
	r.onWait = func(r *rounds) {
		r.data = nil
		e := press("e-3", "", map[string]any{"round": 2.0})
		e["type"], e["actionId"] = "dismissed", nil
		r.events = append(r.events, e)
	}
	out, err := runInterview(r, waitReq())
	if err != nil || out["status"] != "dismissed" || out["round"] != 2 {
		t.Fatalf("%v %v", out, err)
	}
}

// Another waiter had the answer: whether it says so while this one is parked, or before it asks, or after the page left.
func TestInterviewWait_AnAnswerAlreadyTakenIsSaid_AndWhereToReadIt(t *testing.T) {
	for name, set := range map[string]func(r *rounds){
		"while waiting": func(r *rounds) {
			r.data = roundData(1, "asking")
			r.onWait = func(r *rounds) {
				r.askAgainAndAnswer("yes")
				r.events, r.answered, r.data = nil, true, roundData(2, "thinking")
			}
		},
		"before it asked": func(r *rounds) {
			r.askAgainAndAnswer("yes")
			r.events, r.answered, r.data = nil, true, roundData(2, "thinking")
		},
		"after the page left": func(r *rounds) {
			r.askAgainAndAnswer("yes")
			r.events, r.data = nil, nil
		},
	} {
		t.Run(name, func(t *testing.T) {
			resetHeard(t)
			r := &rounds{t: t}
			set(r)
			out, err := runInterview(r, waitReq())
			hint, _ := out["hint"].(string)
			if err != nil || out["status"] != "taken" || !strings.Contains(hint, "bctl surface archived post-9") {
				t.Fatalf("%v %v", out, err)
			}
			if r.data != nil && r.data["status"] != "thinking" {
				t.Fatalf("the answered page was put up again: %v", r.data)
			}
		})
	}
}
