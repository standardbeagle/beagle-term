package main

import (
	"encoding/json"
	"testing"
)

// heldSession is a daemon whose shared session one client after another holds; a claim that names the holder gets it.
type heldSession struct {
	holders []string // who holds it at each claim; past the end nobody does
	data    string   // the refusal's data in place of the holder's id
	forced  []any
}

func (h *heldSession) Call(_ string, params any) (json.RawMessage, error) {
	force := params.(map[string]any)["force"]
	h.forced = append(h.forced, force)
	n := len(h.forced) - 1
	if n < len(h.holders) && force != h.holders[n] {
		data := h.data
		if data == "" {
			data = `{"holderClientId":"` + h.holders[n] + `"}`
		}
		return nil, &RPCError{Code: -32602, Message: "Refused: another client holds this session", Data: json.RawMessage(data)}
	}
	return json.RawMessage(`{"sessionManagerId":"sm-1"}`), nil
}

func TestCliSessionIsTakenFromACommandThatWaits(t *testing.T) {
	// c-1 waits for its command; before the second claim c-2 took the session, so that one names a holder of before.
	d := &heldSession{holders: []string{"c-1", "c-2", "c-2"}}
	if sm, err := cliSessionManager(d); err != nil || sm != "sm-1" {
		t.Fatalf("got %q, %v", sm, err)
	}
	if len(d.forced) != 3 || d.forced[0] != nil || d.forced[1] != "c-1" || d.forced[2] != "c-2" {
		t.Fatalf("claims named %v", d.forced)
	}
}

func TestCliSessionTheUsersWindowHoldsIsLeftAlone(t *testing.T) {
	d := &heldSession{holders: []string{"w"}, data: `{"holderClientId":null,"heldBy":"user"}`}
	if _, err := cliSessionManager(d); err == nil || len(d.forced) != 1 {
		t.Fatalf("err %v after %d claims", err, len(d.forced))
	}
}

func TestCliSessionGivesUpAtLast(t *testing.T) {
	d := &heldSession{}
	for i := 0; i < 99; i++ {
		d.holders = append(d.holders, "c-"+string(rune('0'+i)))
	}
	if _, err := cliSessionManager(d); err == nil || len(d.forced) != cliSessionTries {
		t.Fatalf("err %v after %d claims", err, len(d.forced))
	}
}
