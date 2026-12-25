package main

import (
	"bytes"
	"encoding/json"
	"reflect"
	"strings"
	"testing"
)

func deliveryDaemon(status, reply string) *fakeSecretDaemon {
	return &fakeSecretDaemon{replies: map[string]string{"secret.status": status, "secret.setDelivery": reply}}
}

func TestSecretDeliverySendsNamesOnly_AndSaysWhatChanged(t *testing.T) {
	d := deliveryDaemon(`{"hasVault":false,"held":[]}`, `{"changed":["A_KEY"],"unchanged":["B_KEY"],"via":"window"}`)
	var out, errOut bytes.Buffer
	if code := runSecret(d, "delivery", []string{"on-request", "A_KEY", "B_KEY"}, nil, &out, &errOut); code != 0 {
		t.Fatalf("exit %d: %s", code, errOut.String())
	}
	last := len(d.calls) - 1
	if d.calls[last] != "secret.setDelivery" ||
		!reflect.DeepEqual(d.params[last], map[string]any{"names": []string{"A_KEY", "B_KEY"}, "delivery": "on-request"}) {
		t.Fatalf("sent %s %v", d.calls[last], d.params[last])
	}
	if out.String() != "A_KEY is now on-request\nB_KEY was on-request already\n" {
		t.Fatalf("out = %q", out.String())
	}
	if !strings.Contains(errOut.String(), "approve the change in the BeagleTerm window") || !strings.Contains(errOut.String(), "within 12 hours") {
		t.Fatalf("errOut = %q", errOut.String())
	}
}

func TestSecretDeliveryRefusesABadLineBeforeAsking(t *testing.T) {
	for _, args := range [][]string{nil, {"agents", "A_KEY"}, {"on-request"}, {"A_KEY"}, {"sometimes", "A_KEY"}, {"auto", "--all"}} {
		d := deliveryDaemon(`{"hasVault":true}`, `{}`)
		var out, errOut bytes.Buffer
		if code := runSecret(d, "delivery", args, nil, &out, &errOut); code != 1 || len(d.calls) != 0 {
			t.Fatalf("%v: exit %d, calls %v", args, code, d.calls)
		}
	}
}

func TestSecretDeliveryCanAllowAgentsToo(t *testing.T) {
	d := deliveryDaemon(`{"hasVault":true}`, `{"changed":["A_KEY"],"unchanged":[]}`)
	var out, errOut bytes.Buffer
	if code := runSecret(d, "delivery", []string{"auto-agents", "A_KEY"}, nil, &out, &errOut); code != 0 || !strings.Contains(out.String(), "A_KEY is now auto-agents") {
		t.Fatalf("exit %d, out %q", code, out.String())
	}
}

func TestSecretDeliveryMapsRefusalsToExitCodes(t *testing.T) {
	for _, c := range []struct {
		err  *RPCError
		code int
		says string
	}{
		{&RPCError{Code: -32602, Message: "Not in the vault, or not allowed on this host; nothing was changed", Data: json.RawMessage(`{"reason":"not-found","names":["GONE"]}`)}, 2, "not allowed on this host; nothing was changed: GONE"},
		{&RPCError{Code: -32602, Message: "check the vault before retrying", Data: json.RawMessage(`{"reason":"window-gone"}`)}, 1, "check the vault"},
		{&RPCError{Code: -32602, Message: "Declined", Data: json.RawMessage(`{"reason":"declined"}`)}, 4, "Declined"},
		{&RPCError{Code: -32602, Message: "Nobody answered", Data: json.RawMessage(`{"reason":"unanswered"}`)}, 4, "Nobody"},
		{&RPCError{Code: -32601, Message: "Method not found"}, 1, "older than secret delivery"},
	} {
		d := &refusingDaemon{fakeSecretDaemon: *deliveryDaemon(`{"hasVault":true}`, ``), err: c.err}
		var out, errOut bytes.Buffer
		if code := runSecret(d, "delivery", []string{"auto", "A_KEY"}, nil, &out, &errOut); code != c.code || !strings.Contains(errOut.String(), c.says) {
			t.Fatalf("%v: exit %d, %q", c.err, code, errOut.String())
		}
	}
}

type refusingDaemon struct {
	fakeSecretDaemon
	err error
}

func (d *refusingDaemon) Call(method string, params any) (json.RawMessage, error) {
	raw, _ := d.fakeSecretDaemon.Call(method, params)
	if method == "secret.setDelivery" {
		return nil, d.err
	}
	return raw, nil
}
