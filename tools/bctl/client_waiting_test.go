package main

import (
	"bytes"
	"strings"
	"testing"
	"time"
)

// A request that waits for the user says so on stderr, and still returns the daemon's answer.
func TestCallSaysThatItWaitsForTheUser(t *testing.T) {
	var said bytes.Buffer
	before := consentWaitingOut
	consentWaitingOut = &said
	t.Cleanup(func() { consentWaitingOut = before })

	c, req, far := pipeClient(t, 10*time.Second)
	go func() {
		_, _ = req.ReadBytes('\n')
		_, _ = far.Write([]byte(`{"jsonrpc":"2.0","method":"consent.waiting","params":{"seconds":600}}` + "\n"))
		_, _ = far.Write([]byte(`{"jsonrpc":"2.0","id":1,"error":{"code":-32602,"message":"Nothing was changed: the user did not answer in the window","data":{"reason":"user-no-answer"}}}` + "\n"))
	}()
	_, err := c.Call("addon.add", nil)
	if err == nil || !strings.Contains(err.Error(), "did not answer") {
		t.Fatalf("got %v", err)
	}
	if got := said.String(); got != "Waiting for the user to answer in the BeagleTerm window, for up to 10 minutes.\n" {
		t.Fatalf("said %q", got)
	}
	if len(c.notes) != 0 {
		t.Fatalf("the notice was kept for a watcher of events: %v", c.notes)
	}
}

func TestConsentWaitingText(t *testing.T) {
	for params, want := range map[string]string{
		`{"seconds":45}`: "for up to 45 seconds.", `{"seconds":60}`: "for up to 60 seconds.", `{}`: "in the BeagleTerm window.",
	} {
		if got := consentWaitingText([]byte(`{"params":` + params + `}`)); !strings.HasSuffix(got, want) {
			t.Errorf("%s: %q", params, got)
		}
	}
}
