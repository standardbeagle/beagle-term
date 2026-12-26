package main

import (
	"encoding/json"
	"reflect"
	"strings"
	"testing"
)

func TestHistoryDraftSendsWhatWasGiven_AndNothingElse(t *testing.T) {
	steps := []any{[]any{"a", "b"}}
	got, err := historyPlan(map[string]any{"path": "/repo", "onto": "main", "steps": steps, "dropped": `["c"]`, "callerToken": "x"})
	want := map[string]any{"cwd": "/repo", "onto": "main", "steps": steps, "dropped": []any{"c"}}
	if err != nil || !reflect.DeepEqual(got, want) {
		t.Fatalf("got %v, %v; want %v", got, err, want)
	}
	if only, err := historyPlan(map[string]any{"path": "/repo"}); err != nil || !reflect.DeepEqual(only, map[string]any{"cwd": "/repo"}) {
		t.Fatalf("only the path: %v, %v", only, err)
	}
	for _, bad := range []map[string]any{{}, {"path": "repo"}, {"path": "/repo", "steps": "[["}} {
		if p, err := historyPlan(bad); err == nil {
			t.Fatalf("%v gave %v", bad, p)
		}
	}
}

type oldHost struct{}

func (oldHost) Call(method string, _ any) (json.RawMessage, error) {
	return nil, &RPCError{Code: -32601, Message: "Method '" + method + "' not found"}
}

func TestHistoryDraftSaysWhenTheHostIsTooOld(t *testing.T) {
	if _, err := historyDraft(oldHost{}, map[string]any{"cwd": "/repo"}); err == nil || !strings.Contains(err.Error(), "update BeagleTerm") {
		t.Fatalf("got %v", err)
	}
}
