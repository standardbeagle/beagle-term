package main

import (
	"encoding/json"
	"errors"
	"strings"
	"sync"
	"testing"
)

// mailDaemon holds mail until it is acked; with loseAcks it answers an ack with an error and keeps the mail.
type mailDaemon struct {
	mu       sync.Mutex
	queue    []string
	acks     [][]string
	loseAcks bool
	onAck    func()
}

func (d *mailDaemon) serve(t *testing.T) string {
	return serveMany(t, func(req map[string]any) []string {
		d.mu.Lock()
		defer d.mu.Unlock()
		params, _ := req["params"].(map[string]any)
		id, _ := json.Marshal(req["id"])
		switch req["method"] {
		case "msg.recv":
			if params["willAck"] != true {
				return []string{`{"jsonrpc":"2.0","id":` + string(id) + `,"error":{"code":1,"message":"no willAck"}}`}
			}
			messages := []map[string]any{}
			for _, m := range d.queue {
				messages = append(messages, map[string]any{"messageId": m, "text": "text of " + m, "extra": 1, "from": map[string]any{"address": "%2"}})
			}
			b, _ := json.Marshal(map[string]any{"address": "%1", "messages": messages, "remaining": 0})
			return []string{`{"jsonrpc":"2.0","id":` + string(id) + `,"result":` + string(b) + `}`}
		case "msg.ack":
			if d.onAck != nil {
				d.onAck()
			}
			if d.loseAcks {
				return []string{`{"jsonrpc":"2.0","id":` + string(id) + `,"error":{"code":1,"message":"lost"}}`}
			}
			var ids []string
			for _, v := range params["ids"].([]any) {
				ids = append(ids, v.(string))
			}
			d.acks = append(d.acks, ids)
			left := d.queue[:0:0]
			for _, m := range d.queue {
				if !strings.Contains(strings.Join(ids, " ")+" ", m+" ") {
					left = append(left, m)
				}
			}
			d.queue = left
			return []string{`{"jsonrpc":"2.0","id":` + string(id) + `,"result":{"acked":1,"remaining":0}}`}
		}
		return []string{`{"jsonrpc":"2.0","id":` + string(id) + `,"error":{"code":-32601,"message":"Method not found"}}`}
	})
}

type lockedOut struct {
	mu sync.Mutex
	b  strings.Builder
}

func (o *lockedOut) Write(p []byte) (int, error) {
	o.mu.Lock()
	defer o.mu.Unlock()
	return o.b.Write(p)
}

func (o *lockedOut) String() string {
	o.mu.Lock()
	defer o.mu.Unlock()
	return o.b.String()
}

// The ack goes out only after the answer was written to the agent.
func TestMessageReadAcksAfterItsAnswerWasWritten(t *testing.T) {
	d := &mailDaemon{queue: []string{"m1"}}
	out := &lockedOut{}
	writtenFirst := false
	d.onAck = func() { writtenFirst = strings.Contains(out.String(), "text of m1") }
	sock := d.serve(t)
	s := newMCPServer(func(string) (*Client, error) { return Connect(sock) }, out)
	s.serve(strings.NewReader(call(1, "message_read", `{}`) + "\n"))
	if !writtenFirst || len(d.acks) != 1 || len(d.queue) != 0 {
		t.Fatalf("written first %v acks %v left %v", writtenFirst, d.acks, d.queue)
	}
}

// A lost ack makes the daemon hand the message over again: the agent does not see it twice.
func TestMessageReadDropsWhatItAlreadyShowed(t *testing.T) {
	d := &mailDaemon{queue: []string{"m1"}, loseAcks: true}
	sock := d.serve(t)
	s := newMCPServer(func(string) (*Client, error) { return Connect(sock) }, &lockedOut{})
	read := func() string {
		b, _ := json.Marshal(s.callTool(json.RawMessage(`{"name":"message_read","arguments":{}}`)))
		return string(b)
	}
	if first := read(); !strings.Contains(first, "text of m1") {
		t.Fatal(first)
	}
	d.mu.Lock()
	d.loseAcks = false
	d.queue = append(d.queue, "m2")
	d.mu.Unlock()
	second := read()
	if strings.Contains(second, "text of m1") || !strings.Contains(second, "text of m2") || !strings.Contains(second, "extra") {
		t.Fatal(second)
	}
	if third := read(); strings.Contains(third, "text of") || len(d.queue) != 0 {
		t.Fatalf("%s left %v", third, d.queue)
	}
}

func TestMessageReadThatCannotConnectIsAnError(t *testing.T) {
	s := newMCPServer(func(string) (*Client, error) { return nil, errors.New("no daemon") }, &lockedOut{})
	if r := s.callTool(json.RawMessage(`{"name":"message_read","arguments":{}}`)); r["isError"] != true {
		t.Fatalf("%v", r)
	}
}
