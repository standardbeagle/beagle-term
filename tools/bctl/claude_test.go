package main

import (
	"bytes"
	"encoding/json"
	"reflect"
	"testing"
)

func TestParseClaude(t *testing.T) {
	cmd, call, _, err := parseClaude([]string{"profile", "a@example.com", "work stuff", "--browser", "edge"})
	want := map[string]any{"email": "a@example.com", "profile": "work stuff", "browser": "edge"}
	if err != nil || cmd != "claude.profile" || !reflect.DeepEqual(call, want) {
		t.Errorf("got %q %v %v", cmd, call, err)
	}
	for _, bad := range [][]string{{"switch"}, {"profile", "a@example.com"}, {"accounts", "x"}, {"card", "--now"}} {
		if _, _, _, err := parseClaude(bad); err == nil {
			t.Errorf("%v was accepted", bad)
		}
	}
}

func TestWriteClaudeAccounts(t *testing.T) {
	var s claudeState
	if err := json.Unmarshal([]byte(`{"accounts":[{"email":"a@example.com","usedPct":99.6,"profile":"Chrome work"},{"email":"b@example.com","usedPct":null,"profile":null}],"card":null}`), &s); err != nil {
		t.Fatal(err)
	}
	var out bytes.Buffer
	writeClaudeAccounts(&out, s)
	if want := "a@example.com: 99% used, Chrome work\nb@example.com: use unknown, no browser profile\n"; out.String() != want {
		t.Errorf("got %q", out.String())
	}
}
