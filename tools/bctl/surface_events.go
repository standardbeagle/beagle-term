package main

import (
	"encoding/json"
	"errors"
	"fmt"
	"sync"
)

// The user's acts on this terminal's surfaces, read without losing one. The daemon keeps an act until it is
// acknowledged (surface.waitEvent's `ack`, surface.ack), and gives it again to a wait that comes back after a dropped
// connection, a restart or an upgrade. An older daemon ignores `ack` and does not say needsAck: an act it returned is
// gone from it, so there is nothing to acknowledge.

// heardEvents are acts this process has whose acknowledgement has not reached the daemon: they go with its next wait,
// so an act it already handled is not handed to it again.
var heardEvents struct {
	sync.Mutex
	ids []string
}

// The daemon takes at most this many ids at once (the most acts it queues for one terminal).
const maxAckIDs = 64

func rememberHeard(ids []string) {
	heardEvents.Lock()
	defer heardEvents.Unlock()
	heardEvents.ids = append(heardEvents.ids, ids...)
	if over := len(heardEvents.ids) - maxAckIDs; over > 0 {
		heardEvents.ids = append([]string(nil), heardEvents.ids[over:]...)
	}
}

// surfaceEvents is one wait's reply. Ack says this process has the acts named by ids; call it once they are handled.
type surfaceEvents struct {
	raw      json.RawMessage // {"events": [...]}, as the daemon always replied
	ids      []string
	needsAck bool
	c        caller
	self     any
}

// waitSurfaceEvents is surface.waitEvent for a client that acknowledges. The error is the daemon's, in words.
func waitSurfaceEvents(c caller, params map[string]any) (*surfaceEvents, error) {
	heardEvents.Lock()
	sent := append([]string{}, heardEvents.ids...)
	heardEvents.Unlock()
	params["ack"] = sent
	raw, err := c.Call("surface.waitEvent", params)
	if err != nil {
		return nil, errors.New(msgRefusalText(err))
	}
	heardEvents.Lock()
	heardEvents.ids = withoutIDs(heardEvents.ids, sent)
	heardEvents.Unlock()

	got := &surfaceEvents{raw: raw, c: c, self: params["as"]}
	var reply struct {
		Events   []json.RawMessage `json:"events"`
		NeedsAck bool              `json:"needsAck"`
		Snoozed  string            `json:"snoozedUntil"`
		Answered bool              `json:"answered"`
	}
	if json.Unmarshal(raw, &reply) != nil || !reply.NeedsAck {
		return got, nil
	}
	got.needsAck = true
	for _, e := range reply.Events {
		var id struct {
			EventID string `json:"eventId"`
		}
		_ = json.Unmarshal(e, &id)
		got.ids = append(got.ids, id.EventID)
	}
	if reply.Events == nil {
		reply.Events = []json.RawMessage{}
	}
	// The acknowledging is bctl's business: what an agent reads stays as it was.
	out := map[string]any{"events": reply.Events}
	if reply.Snoozed != "" {
		out["snoozedUntil"] = reply.Snoozed
	}
	if reply.Answered {
		out["answered"] = true
	}
	got.raw, err = json.Marshal(out)
	return got, err
}

// ackLater acknowledges the first n acts with this process's next wait.
func (s *surfaceEvents) ackLater(n int) {
	if s.needsAck {
		rememberHeard(s.ids[:min(n, len(s.ids))])
	}
}

// ack acknowledges the first n acts now. One that does not arrive goes with the next wait; until then the daemon may
// give the act once more, which is the safe side.
func (s *surfaceEvents) ack(n int) {
	ids := s.ids[:min(n, len(s.ids))]
	if !s.needsAck || len(ids) == 0 {
		return
	}
	if _, err := s.c.Call("surface.ack", map[string]any{"as": s.self, "ids": ids}); err != nil {
		rememberHeard(ids)
	}
}

func (s *surfaceEvents) ackAll() { s.ack(len(s.ids)) }

// attachedFilesKey is where the session server puts the files the user attached to an answer, inside its values:
// a list of {path, name, size, type, question}, the paths on this host.
const attachedFilesKey = "attachedFiles"

// attachedFiles is that list as it stands, or nil.
func attachedFiles(values json.RawMessage) json.RawMessage {
	var v map[string]json.RawMessage
	if json.Unmarshal(values, &v) != nil {
		return nil
	}
	return v[attachedFilesKey]
}

func withoutIDs(ids, gone []string) []string {
	drop := map[string]bool{}
	for _, id := range gone {
		drop[id] = true
	}
	var left []string
	for _, id := range ids {
		if !drop[id] {
			left = append(left, id)
		}
	}
	return left
}

// earlierAnswers are the answers in a reply read before a new question goes up: the user gave them to an earlier
// question under the same id and nobody had read them. They never answer the new one, but they are not dropped either.
func (s *surfaceEvents) earlierAnswers() []any {
	var reply struct {
		Events []struct {
			Type     string          `json:"type"`
			ActionID *string         `json:"actionId"`
			Values   json.RawMessage `json:"values"`
			At       string          `json:"at"`
		} `json:"events"`
	}
	_ = json.Unmarshal(s.raw, &reply)
	var out []any
	for _, e := range reply.Events {
		if e.Type != "action" || e.ActionID == nil {
			continue
		}
		a := map[string]any{"answer": *e.ActionID, "at": e.At}
		if len(e.Values) > 0 && string(e.Values) != "null" {
			a["values"] = e.Values
			if files := attachedFiles(e.Values); files != nil {
				a["files"] = files
			}
		}
		out = append(out, a)
	}
	return out
}

// withEarlier is a failed wait's error, with the earlier answers it would have returned: they may be acknowledged by
// now, so this is the last place that has them.
func withEarlier(err error, earlier []any) error {
	if len(earlier) == 0 {
		return err
	}
	b, _ := json.Marshal(earlier)
	return fmt.Errorf("%w (answers to an earlier question nobody had read: %s)", err, b)
}
