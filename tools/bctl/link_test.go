package main

import (
	"encoding/base64"
	"encoding/json"
	"strings"
	"sync"
	"testing"
)

func TestReportEnvResolvesSelfAndIgnoresEmpty(t *testing.T) {
	t.Setenv("BEAGLE_PROCESS_ID", "parent1")
	if got := reportEnv("self")[reportToEnv]; got != "parent1" {
		t.Fatalf("self -> %q", got)
	}
	if got := reportEnv("abc")[reportToEnv]; got != "abc" {
		t.Fatalf("explicit -> %q", got)
	}
	if reportEnv("") != nil {
		t.Fatal("empty must link nothing")
	}
	t.Setenv("BEAGLE_PROCESS_ID", "")
	if reportEnv("self") != nil {
		t.Fatal("self without a process id must link nothing")
	}
}

func TestAnOperationSaysThatAnAgentStartedIt(t *testing.T) {
	for _, v := range append([]string{startedByEnv}, agentVars...) {
		t.Setenv(v, "")
	}
	if inAgent() || byAgent(nil, inAgent()) != nil {
		t.Fatal("a person's command must not be marked as an agent's")
	}
	for name, value := range map[string]string{"CLAUDECODE": "1", "CODEX_THREAD_ID": "t1", startedByEnv: "agent"} {
		t.Setenv(name, value)
		if !inAgent() {
			t.Fatalf("%s must mark an agent", name)
		}
		t.Setenv(name, "")
	}
	env := byAgent(reportEnv("p1"), true)
	if env[startedByEnv] != "agent" || env[reportToEnv] != "p1" {
		t.Fatalf("env %v", env)
	}
}

func TestLinkLineOnlySpeaksForInterruptingStatesAndIsSanitized(t *testing.T) {
	if linkLine("working", "x", "c") != "" {
		t.Fatal("working must stay quiet")
	}
	line := linkLine("needs-input", "Allow?\r\n\x1b[31mrm -rf\x07 ok", "0123456789abcdef")
	if line != "# [beagleterm child 01234567 needs input] Allow? [31mrm -rf ok" {
		t.Fatalf("got %q", line)
	}
	long := linkLine("idle", strings.Repeat("é", 500), "c")
	if n := len([]rune(long)); n != maxLinkLine {
		t.Fatalf("not capped: %d", n)
	}
	if strings.ContainsAny(long, "\r\n") {
		t.Fatal("control characters survived")
	}
}

// A refusal stands: the daemon already lets a proven report-to child in, so tellParent never retries
// with the holder id a refusal names.
func TestTellParentNeverForcesPastARefusal(t *testing.T) {
	var mu sync.Mutex
	var forces []string
	sock := serve(t, func(req map[string]any) []string {
		p := req["params"].(map[string]any)
		f, _ := p["force"].(string)
		mu.Lock()
		forces = append(forces, f)
		mu.Unlock()
		raw, _ := base64.StdEncoding.DecodeString(p["data"].(string))
		if string(raw) != "hi\r" {
			t.Errorf("data %q", raw)
		}
		b, _ := json.Marshal(req["id"])
		return []string{`{"jsonrpc":"2.0","id":` + string(b) + `,"error":{"code":-32001,"message":"Refused: another client holds this session","data":{"holderClientId":"c-9"}}}`}
	})
	c, _ := Connect(sock)
	defer c.Close()
	if err := tellParent(c, "parent", "hi"); err == nil || holderOf(err) != "c-9" {
		t.Fatalf("the refusal must reach the caller: %v", err)
	}
	if len(forces) != 1 || forces[0] != "" {
		t.Fatalf("forces %v", forces)
	}
}

func TestParseStartArgsReadsReportTo(t *testing.T) {
	o, err := parseStartArgs([]string{"--report-to", "self", "--", "claude"})
	if err != nil || o.reportTo != "self" {
		t.Fatalf("%v %+v", err, o)
	}
}

func TestParseStartArgsReadsEndWithParent(t *testing.T) {
	o, err := parseStartArgs([]string{"--end-with-parent", "--", "make", "--end-with-parent"})
	if err != nil || !o.endWithParent || o.reportTo != "" || len(o.command) != 2 {
		t.Fatalf("%v %+v", err, o)
	}
	if o, _ := parseStartArgs([]string{"--", "make"}); o.endWithParent {
		t.Fatal("end-with-parent must be opt-in")
	}
}
