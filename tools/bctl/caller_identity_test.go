package main

import (
	"encoding/json"
	"strings"
	"sync"
	"testing"
)

// The terminal's token is its credential: it goes only to the daemon that started the terminal.
func TestProcessTokenGoesOnlyToTheDaemonThatStartedTheTerminal(t *testing.T) {
	env := func(m map[string]string) func(string) string { return func(k string) string { return m[k] } }
	if got := processTokenFor("/run/a.sock", env(map[string]string{})); got != "" {
		t.Fatalf("no token in the environment must send none, got %q", got)
	}
	if got := processTokenFor("/run/a.sock", env(map[string]string{ProcessTokenEnv: "tok"})); got != "tok" {
		t.Fatalf("with no daemon named, the discovered one gets it, got %q", got)
	}
	if got := processTokenFor("/run/a.sock", env(map[string]string{ProcessTokenEnv: "tok", "BEAGLE_DAEMON_SOCKET": "/run/a.sock"})); got != "tok" {
		t.Fatalf("the terminal's own daemon gets it, got %q", got)
	}
	if got := processTokenFor("/run/b.sock", env(map[string]string{ProcessTokenEnv: "tok", "BEAGLE_DAEMON_SOCKET": "/run/a.sock"})); got != "" {
		t.Fatalf("another daemon must never see the token, got %q", got)
	}
}

func TestWithCallerTokenAddsTheTokenToAnObjectOnly(t *testing.T) {
	got, _ := json.Marshal(withCallerToken(map[string]any{"as": "p1"}, "tok"))
	var m map[string]any
	_ = json.Unmarshal(got, &m)
	if m["callerToken"] != "tok" || m["as"] != "p1" {
		t.Fatalf("got %s", got)
	}
	type typed struct {
		ID string `json:"id"`
	}
	got, _ = json.Marshal(withCallerToken(typed{ID: "x"}, "tok"))
	if !strings.Contains(string(got), `"callerToken":"tok"`) || !strings.Contains(string(got), `"id":"x"`) {
		t.Fatalf("a struct must keep its fields and gain the token: %s", got)
	}
	if arr := withCallerToken([]string{"a"}, "tok"); len(arr.([]string)) != 1 {
		t.Fatal("a non-object must come back unchanged")
	}
}

// Call sends the token on the methods whose handlers derive the caller from it, and on nothing else.
func TestCallSendsTheTokenOnlyWhereTheDaemonAsksWhoIsCalling(t *testing.T) {
	var mu sync.Mutex
	seen := map[string]any{}
	sock := serveMany(t, func(req map[string]any) []string {
		p, _ := req["params"].(map[string]any)
		mu.Lock()
		seen[req["method"].(string)] = p["callerToken"]
		mu.Unlock()
		return reply(req, `{}`)
	})
	c, err := Connect(sock)
	if err != nil {
		t.Fatal(err)
	}
	defer c.Close()
	c.token = "secret-tok"
	for _, m := range []string{"msg.send", "surface.post", "process.input", "pane.kill", "operation.cancel",
		"secret.store", "secret.setDelivery", "secret.backup.hook.set", "secret.status", "health", "desktop.list"} {
		if _, err := c.Call(m, map[string]any{"x": 1}); err != nil {
			t.Fatalf("%s: %v", m, err)
		}
	}
	mu.Lock()
	defer mu.Unlock()
	for _, m := range []string{"msg.send", "surface.post", "process.input", "pane.kill", "operation.cancel",
		"secret.store", "secret.setDelivery", "secret.backup.hook.set", "secret.status"} {
		if seen[m] != "secret-tok" {
			t.Errorf("%s must carry the token, got %v", m, seen[m])
		}
	}
	for _, m := range []string{"health", "desktop.list"} {
		if seen[m] != nil {
			t.Errorf("%s must not carry the token", m)
		}
	}
}

// A user-held refusal names no holder, and the text never hands an agent a command that gets past the user.
func TestUserHeldRefusalPrintsNoBypass(t *testing.T) {
	err := &RPCError{Code: -32001, Message: "The user's window holds this terminal",
		Data: json.RawMessage(`{"heldBy":"user","reason":"held"}`)}
	if !heldByUser(err) || holderOf(err) != "" {
		t.Fatal("a user-held refusal must read as user-held and name no holder")
	}
	text := describeErr(err)
	if strings.Contains(text, "force=") || strings.Contains(text, "--force ") {
		t.Fatalf("the refusal must not print a ready-made override: %q", text)
	}
	if !strings.Contains(text, "Ask the user") {
		t.Fatalf("the refusal must send the agent to the user: %q", text)
	}
	declined := &RPCError{Message: "Refused", Data: json.RawMessage(`{"heldBy":"user","reason":"user-declined"}`)}
	if !strings.Contains(userHeldText(declined, "user"), "said no") {
		t.Fatal("a declined ask must say the user said no")
	}
	agent := &RPCError{Message: "Refused", Data: json.RawMessage(`{"holderClientId":"c-1"}`)}
	if heldByUser(agent) {
		t.Fatal("an agent-held refusal is not user-held")
	}
}

func TestMCPUserHeldTerminalNamesNoHolder(t *testing.T) {
	sock := serveMany(t, func(req map[string]any) []string {
		b, _ := json.Marshal(req["id"])
		return []string{`{"jsonrpc":"2.0","id":` + string(b) + `,"error":{"code":-32001,"message":"The user's window holds this terminal","data":{"heldBy":"user","reason":"held"}}}`}
	})
	r := runMCP(t, sock, call(1, "terminal_send", `{"id":"p1","text":"x"}`))
	text, isErr := toolText(t, r["1"])
	if !isErr || strings.Contains(text, "force=") || !strings.Contains(text, "Ask the user") {
		t.Fatalf("got %q (isError=%v)", text, isErr)
	}
}

// surface_close with owner closes a gone terminal's surface without claiming to be anyone.
func TestMCPSurfaceCloseWithOwnerSendsNoIdentityClaim(t *testing.T) {
	var mu sync.Mutex
	var got map[string]any
	sock := serveMany(t, func(req map[string]any) []string {
		mu.Lock()
		got, _ = req["params"].(map[string]any)
		mu.Unlock()
		return reply(req, `{"ok":true}`)
	})
	r := runMCP(t, sock, call(1, "surface_close", `{"id":"note","owner":"p-gone"}`))
	if _, isErr := toolText(t, r["1"]); isErr {
		t.Fatalf("close failed: %v", r["1"])
	}
	mu.Lock()
	defer mu.Unlock()
	if got["ownerProcessId"] != "p-gone" || got["id"] != "note" {
		t.Fatalf("got %v", got)
	}
	if _, claimed := got["as"]; claimed {
		t.Fatal("closing a gone owner's surface must not claim an identity")
	}
}
