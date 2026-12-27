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

type recordingHost struct {
	method string
	params any
}

func (h *recordingHost) Call(method string, params any) (json.RawMessage, error) {
	h.method, h.params = method, params
	return json.RawMessage(`{"proposal":"p1"}`), nil
}

func TestHistoryProposeSendsTitleAndReasons_AndProvesItsTerminal(t *testing.T) {
	reasons := []any{map[string]any{"hash": "a", "text": "why"}}
	params, err := historyPlan(map[string]any{"path": "/repo", "reasons": reasons, "by": "someone"}, "reasons")
	if err != nil || !reflect.DeepEqual(params, map[string]any{"cwd": "/repo", "reasons": reasons}) {
		t.Fatalf("got %v, %v", params, err)
	}
	host := &recordingHost{}
	if out, err := historyCall(host, "git.history.propose", "history_propose", params); err != nil || out != `{"proposal":"p1"}` {
		t.Fatalf("got %v, %v", out, err)
	}
	if !wantsCallerToken(host.method) || wantsCallerToken("git.history.try") {
		t.Fatal("only a proposal says which terminal it is from")
	}
	if _, err := historyCall(oldHost{}, "git.history.propose", "history_propose", params); err == nil || !strings.Contains(err.Error(), "too old for history_propose") {
		t.Fatalf("got %v", err)
	}
}

func TestHistoryProposeTakesTheWholePlan(t *testing.T) {
	tools := map[string]any{}
	for _, tool := range historyMCPTools() {
		tools[tool.Name] = tool.InputSchema["properties"].(map[string]any)["steps"]
	}
	if tools["history_draft"] == nil || !reflect.DeepEqual(tools["history_draft"], tools["history_propose"]) {
		t.Fatalf("got %v", tools)
	}
}

func TestHistoryApplyIsAskedOnTheTerminalItComesFrom(t *testing.T) {
	if !wantsCallerToken("git.history.requestapply") || wantsCallerToken("git.history.apply") {
		t.Fatal("the user is asked on the agent's terminal, which the token names")
	}
	for _, tool := range historyMCPTools() {
		if tool.Name == "history_apply" {
			if got := tool.InputSchema["required"]; !reflect.DeepEqual(got, []string{"path", "proposal"}) {
				t.Fatalf("required: %v", got)
			}
			return
		}
	}
	t.Fatal("no history_apply")
}
