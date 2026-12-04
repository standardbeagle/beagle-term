package main

import (
	"encoding/json"
	"strings"
	"sync"
	"testing"
)

// msgDaemon is a socket daemon answering msg.* and recording each request's params.
func msgDaemon(t *testing.T) (string, func(method string) map[string]any) {
	t.Helper()
	var mu sync.Mutex
	seen := map[string]map[string]any{}
	sock := serveMany(t, func(req map[string]any) []string {
		method, _ := req["method"].(string)
		params, _ := req["params"].(map[string]any)
		mu.Lock()
		seen[method] = params
		mu.Unlock()
		id, _ := json.Marshal(req["id"])
		var result string
		switch method {
		case "msg.directory":
			result = `{"processes":[{"processId":"p2","address":"%2","kind":"pty","state":"idle","accepts":{"mailbox":true,"typed":true},"unread":0}]}`
		case "msg.send":
			result = `{"messageId":"m1","thread":"m1","from":{"address":"%1"},"results":[{"address":"%2","processId":"p2","delivered":true,"mode":"typed"}]}`
		case "msg.recv":
			result = `{"address":"%1","messages":[{"messageId":"m9","text":"hi","from":{"address":"%2"}}],"remaining":0}`
		case "msg.ack":
			result = `{"acked":1,"remaining":0}`
		default:
			return []string{`{"jsonrpc":"2.0","id":` + string(id) + `,"error":{"code":-32601,"message":"Method not found"}}`}
		}
		return []string{`{"jsonrpc":"2.0","id":` + string(id) + `,"result":` + result + `}`}
	})
	return sock, func(method string) map[string]any {
		mu.Lock()
		defer mu.Unlock()
		return seen[method]
	}
}

func TestMessagingToolsAreListed(t *testing.T) {
	names := map[string]bool{}
	for _, tool := range mcpTools() {
		names[tool.Name] = true
	}
	for _, want := range []string{"process_list", "message_send", "message_read", "message_ack"} {
		if !names[want] {
			t.Errorf("missing tool %s", want)
		}
	}
}

func TestMessageSendTellsTypedFromMailboxInItsDescription(t *testing.T) {
	for _, tool := range messagingMCPTools() {
		if tool.Name == "message_send" {
			for _, want := range []string{"mailbox", "typed", "idle", "needs-input", "interrupt"} {
				if !strings.Contains(tool.Description, want) {
					t.Errorf("description does not mention %q", want)
				}
			}
			return
		}
	}
	t.Fatal("no message_send")
}

func TestProcessListToolReturnsTheDirectory(t *testing.T) {
	sock, _ := msgDaemon(t)
	r := runMCP(t, sock, call(1, "process_list", `{}`))
	text, isErr := toolText(t, r["1"])
	if isErr || !strings.Contains(text, `"address":"%2"`) {
		t.Fatalf("%q err=%v", text, isErr)
	}
}

// The tool sends no identity of its own: the daemon knows the terminal from the token.
func TestMessageSendToolSendsNoIdentityOfItsOwn(t *testing.T) {
	sock, seen := msgDaemon(t)
	r := runMCP(t, sock, call(1, "message_send", `{"to":"%2","text":"check your mailbox","mode":"typed","submit":false,"reply_to":"m0"}`))
	text, isErr := toolText(t, r["1"])
	if isErr || !strings.Contains(text, `"delivered":true`) {
		t.Fatalf("%q err=%v", text, isErr)
	}
	p := seen("msg.send")
	if _, has := p["from"]; has || p["to"] != "%2" || p["mode"] != "typed" || p["submit"] != false || p["replyTo"] != "m0" {
		t.Fatalf("params %v", p)
	}
}

// An `as` is a claim for the daemon to check against the token, and force is passed on as named.
func TestMessageSendToolPassesTheClaimAndForceThrough(t *testing.T) {
	sock, seen := msgDaemon(t)
	runMCP(t, sock, call(1, "message_send", `{"to":"%3","text":"x","as":"%2","mode":"typed","force":"c-9"}`))
	if p := seen("msg.send"); p["from"] != "%2" || p["force"] != "c-9" {
		t.Fatalf("params %v", p)
	}
}

func TestMessageReadAndAckTools(t *testing.T) {
	sock, seen := msgDaemon(t)
	r := runMCP(t, sock,
		call(1, "message_read", `{"wait_seconds":30,"peek":true,"max":5}`),
		call(2, "message_ack", `{"ids":["m9"]}`),
		call(3, "message_ack", `{}`),
	)
	if text, isErr := toolText(t, r["1"]); isErr || !strings.Contains(text, `"m9"`) {
		t.Fatalf("%q err=%v", text, isErr)
	}
	p := seen("msg.recv")
	if p["as"] != nil || p["peek"] != true || p["waitMs"] != float64(30000) || p["max"] != float64(5) {
		t.Fatalf("recv params %v", p)
	}
	if text, isErr := toolText(t, r["2"]); isErr || !strings.Contains(text, `"acked":1`) {
		t.Fatalf("%q err=%v", text, isErr)
	}
	if _, isErr := toolText(t, r["3"]); !isErr {
		t.Fatal("ack naming nothing must be an error")
	}
}

func TestMessageReadPassesAnAsClaimThrough(t *testing.T) {
	sock, seen := msgDaemon(t)
	r := runMCP(t, sock, call(2, "message_read", `{"as":"%4"}`))
	if _, isErr := toolText(t, r["2"]); isErr || seen("msg.recv")["as"] != "%4" {
		t.Fatalf("as: %v", seen("msg.recv"))
	}
}

// no_ping is the sender's say on the daemon's idle ping; it is not sent at all unless asked for.
func TestMessageSendToolPassesNoPing(t *testing.T) {
	sock, seen := msgDaemon(t)
	runMCP(t, sock, call(1, "message_send", `{"to":"%3","text":"fyi","no_ping":true}`))
	if p := seen("msg.send"); p["noPing"] != true || p["mode"] != nil {
		t.Fatalf("params %v", p)
	}
	runMCP(t, sock, call(2, "message_send", `{"to":"%3","text":"fyi"}`))
	if p := seen("msg.send"); p["noPing"] != nil {
		t.Fatalf("params %v", p)
	}
}

// when_ready makes it a typed message the daemon holds until the target is ready; timeout_seconds bounds it.
func TestMessageSendToolPassesWhenReady(t *testing.T) {
	sock, seen := msgDaemon(t)
	runMCP(t, sock, call(1, "message_send", `{"to":"%3","text":"next","when_ready":true,"timeout_seconds":120}`))
	if p := seen("msg.send"); p["mode"] != "typed" || p["whenReady"] != true || p["timeoutMs"] != float64(120000) {
		t.Fatalf("params %v", p)
	}
	r := runMCP(t, sock, call(2, "message_send", `{"to":"%3","text":"x","when_ready":true,"interrupt":true}`))
	if _, isErr := toolText(t, r["2"]); !isErr {
		t.Fatal("when_ready with interrupt must be refused")
	}
	r = runMCP(t, sock, call(3, "message_send", `{"to":"%3","text":"x","timeout_seconds":5}`))
	if _, isErr := toolText(t, r["3"]); !isErr {
		t.Fatal("timeout_seconds without when_ready must be refused")
	}
}
