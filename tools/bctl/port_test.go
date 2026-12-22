package main

import (
	"encoding/json"
	"errors"
	"fmt"
	"reflect"
	"testing"
	"time"
)

type portCaller struct {
	calls []string
	fail  int
}

func (p *portCaller) Call(method string, params any) (json.RawMessage, error) {
	m := params.(map[string]any)
	p.calls = append(p.calls, fmt.Sprint(m["domain"], " ", m["cmd"], " ", m["args"].(map[string]any)["port"]))
	if p.fail == len(p.calls) {
		return nil, errors.New("refused")
	}
	return json.RawMessage(`{}`), nil
}

func TestHoldPort_TakesRenewsAndGivesBack(t *testing.T) {
	c, done, renew, up := &portCaller{}, make(chan struct{}), make(chan time.Time), 0
	go func() { renew <- time.Time{}; close(done) }()
	if err := holdPort(c, 4000, "a", func() { up++ }, done, renew); err != nil || up != 1 {
		t.Fatalf("err %v, up %d", err, up)
	}
	want := []string{"window forwardPort 4000", "window forwardPort 4000", "window releasePort 4000"}
	if !reflect.DeepEqual(c.calls, want) {
		t.Errorf("calls %v, want %v", c.calls, want)
	}
}

func TestHoldPort_ARefusalIsNeverSaidToBeUp(t *testing.T) {
	c := &portCaller{fail: 1}
	if err := holdPort(c, 4000, "a", func() { t.Error("said it was up") }, nil, nil); err == nil || len(c.calls) != 1 {
		t.Errorf("err %v, calls %v", err, c.calls)
	}
}

func TestParsePort(t *testing.T) {
	if p, j, err := parsePort([]string{"forward", "--json", "4000"}); p != 4000 || !j || err != nil {
		t.Errorf("got %d %v %v", p, j, err)
	}
	for _, bad := range [][]string{{}, {"stop", "1"}, {"forward"}, {"forward", "0"}, {"forward", "70000"}, {"forward", "x"}, {"forward", "1", "2"}} {
		if _, _, err := parsePort(bad); err == nil {
			t.Errorf("%v was accepted", bad)
		}
	}
}
