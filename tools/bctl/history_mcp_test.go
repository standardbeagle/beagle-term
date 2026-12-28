package main

import (
	"bytes"
	"encoding/json"
	"io"
	"reflect"
	"strings"
	"testing"
	"time"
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

func TestHistoryTestSendsTheCommandsAsGiven_AndIsAskedOnItsTerminal(t *testing.T) {
	got, err := historyTestPlan(map[string]any{"path": "/repo", "command": "npm test", "first": "npm ci", "steps": "x"})
	if want := map[string]any{"cwd": "/repo", "command": "npm test", "first": "npm ci"}; err != nil || !reflect.DeepEqual(got, want) {
		t.Fatalf("got %v, %v", got, err)
	}
	if got, _ := historyTestPlan(map[string]any{"path": "/repo", "command": "npm test"}); got["first"] != nil {
		t.Fatalf("got %v", got)
	}
	if !wantsCallerToken("git.history.requesttest") || wantsCallerToken("git.history.test") || wantsCallerToken("git.history.testresults") {
		t.Fatal("only the question is asked on the agent's terminal")
	}
}

type phases struct {
	left  []string
	calls int
}

func (p *phases) Call(string, any) (json.RawMessage, error) {
	now := p.left[min(p.calls, len(p.left)-1)]
	p.calls++
	return json.RawMessage(now), nil
}

func TestHistoryTestResultsWaitsForTheEndOfTheRun(t *testing.T) {
	running, done := `{"run":{"phase":"running"},"results":[]}`, `{"run":{"phase":"done"},"results":[]}`
	never := make(chan struct{})
	host := &phases{left: []string{running, running, done}}
	if out, err := historyTestResults(host, nil, time.Hour, time.Millisecond, never); err != nil || out != done || host.calls != 3 {
		t.Fatalf("got %v, %v after %d calls", out, err, host.calls)
	}
	for name, first := range map[string]string{"not asked to wait": running, "no run": `{"results":[]}`} {
		host = &phases{left: []string{first}}
		if out, err := historyTestResults(host, nil, 0, time.Millisecond, never); err != nil || out != first || host.calls != 1 {
			t.Fatalf("%s: got %v, %v after %d calls", name, out, err, host.calls)
		}
	}
	gone := make(chan struct{})
	close(gone)
	host = &phases{left: []string{running}}
	if out, err := historyTestResults(host, nil, 2*time.Hour, time.Hour, gone); err != nil || out != running || host.calls != 1 {
		t.Fatalf("an agent that leaves: got %v, %v after %d calls", out, err, host.calls)
	}
}

// A cancelled call, or an agent that leaves, must close the connection: that is what takes the question back.
func TestHistoryApplyStopsWaitingWhenTheAgentDoes(t *testing.T) {
	for name, last := range map[string]string{
		"cancelled": `{"jsonrpc":"2.0","method":"notifications/cancelled","params":{"requestId":7}}`,
		"left":      "",
	} {
		t.Run(name, func(t *testing.T) {
			asked := make(chan struct{})
			sock := serve(t, func(req map[string]any) []string {
				if req["method"] == "git.history.requestapply" {
					close(asked)
				}
				return nil
			})
			var out bytes.Buffer
			s := newMCPServer(func(string) (*Client, error) { return Connect(sock) }, &out)
			in, agent := io.Pipe()
			served := make(chan struct{})
			go func() { s.serve(in); close(served) }()
			io.WriteString(agent, `{"jsonrpc":"2.0","id":7,"method":"tools/call","params":{"name":"history_apply","arguments":{"path":"/r","proposal":"p"}}}`+"\n")
			<-asked
			if last != "" {
				io.WriteString(agent, last+"\n")
				s.wg.Wait() // before the agent leaves
			}
			agent.Close()
			<-served
			if !strings.Contains(out.String(), `"isError":true`) {
				t.Fatalf("the call did not end: %s", out.String())
			}
		})
	}
}
