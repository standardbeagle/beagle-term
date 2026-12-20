package main

import (
	"encoding/json"
	"errors"
	"sync"
)

// seenMail remembers the ids of messages message_read wrote to its agent, so one whose ack was lost, and which the
// daemon therefore hands over again, is acked and not shown twice. Bounded: the oldest ids go first.
type seenMail struct {
	mu    sync.Mutex
	ids   map[string]bool
	order []string
}

const maxSeenMail = 1024

func (m *seenMail) add(messages []msgMessage) {
	m.mu.Lock()
	defer m.mu.Unlock()
	if m.ids == nil {
		m.ids = map[string]bool{}
	}
	for _, msg := range messages {
		if m.ids[msg.MessageID] {
			continue
		}
		m.ids[msg.MessageID] = true
		m.order = append(m.order, msg.MessageID)
	}
	for len(m.order) > maxSeenMail {
		delete(m.ids, m.order[0])
		m.order = m.order[1:]
	}
}

func (m *seenMail) split(messages []msgMessage) (fresh, shown []msgMessage) {
	m.mu.Lock()
	defer m.mu.Unlock()
	for _, msg := range messages {
		if m.ids[msg.MessageID] {
			shown = append(shown, msg)
		} else {
			fresh = append(fresh, msg)
		}
	}
	return fresh, shown
}

// readMail is message_read. A read that takes keeps its connection open until the answer was written to the agent and
// only then acks: the daemon holds the messages for this connection until then, and takes them back if it ends first.
func (s *mcpServer) readMail(a, params map[string]any) (string, func(), error) {
	c, err := s.dial(strArg(a, "host"))
	if err != nil {
		return "", nil, err
	}
	take := !boolArg(a, "peek")
	if take {
		params["willAck"] = true
	}
	for {
		raw, err := c.Call("msg.recv", params)
		if err != nil {
			c.Close()
			return "", nil, errors.New(msgRefusalText(err))
		}
		if !take {
			c.Close()
			return string(raw), nil, nil
		}
		var reply msgRecvReply
		if err := json.Unmarshal(raw, &reply); err != nil {
			c.Close()
			return "", nil, err
		}
		fresh, shown := s.mail.split(reply.Messages)
		if len(shown) > 0 {
			if err := ackRead(c.Call, shown, strArg(a, "as")); err != nil {
				c.Close()
				return "", nil, errors.New(msgRefusalText(err))
			}
			if len(fresh) == 0 {
				continue // nothing new in this batch: read on, waiting as asked
			}
			if raw, err = withoutShown(raw, fresh); err != nil {
				c.Close()
				return "", nil, err
			}
		}
		return string(raw), func() {
			defer c.Close()
			s.mail.add(fresh)
			_ = ackRead(c.Call, fresh, strArg(a, "as")) // lost: handed over again, and dropped above
		}, nil
	}
}

// withoutShown is the reply with only the fresh messages in it, every other field as the daemon sent it.
func withoutShown(raw json.RawMessage, fresh []msgMessage) (json.RawMessage, error) {
	keep := map[string]bool{}
	for _, m := range fresh {
		keep[m.MessageID] = true
	}
	var reply map[string]any
	if err := json.Unmarshal(raw, &reply); err != nil {
		return nil, err
	}
	all, _ := reply["messages"].([]any)
	kept := []any{}
	for _, m := range all {
		if fields, ok := m.(map[string]any); ok {
			if id, _ := fields["messageId"].(string); keep[id] {
				kept = append(kept, m)
			}
		}
	}
	reply["messages"] = kept
	return json.Marshal(reply)
}
