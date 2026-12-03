package main

import (
	"encoding/json"
	"errors"
	"io"
	"strings"
	"testing"
)

type fakeHookCaller struct {
	method string
	params any
	closed bool
}

func (f *fakeHookCaller) Call(method string, params any) (json.RawMessage, error) {
	f.method, f.params = method, params
	return json.RawMessage(`{}`), nil
}
func (f *fakeHookCaller) Close() error { f.closed = true; return nil }

const stopPayload = `{"session_id":"s1","hook_event_name":"Stop","stop_hook_active":false,
 "background_tasks":[
  {"id":"a1","type":"subagent","status":"running","description":"Run the suites","agent_type":"general-purpose"},
  {"id":"b1","type":"shell","status":"running","command":"npm run dev --token=SECRET"},
  {"id":"m1","type":"monitor","status":"completed","name":"tail"}
 ]}`

func TestBackgroundReport_RelaysEveryTask_WithoutCommands(t *testing.T) {
	params, ok := backgroundReportParams("p-1", strings.NewReader(stopPayload))
	if !ok {
		t.Fatal("a payload with background_tasks must be reported")
	}
	raw, _ := json.Marshal(params)
	got := string(raw)
	for _, want := range []string{`"processId":"p-1"`, `"type":"subagent"`, `"agentType":"general-purpose"`,
		`"description":"Run the suites"`, `"type":"shell"`, `"status":"completed"`, `"description":"tail"`} {
		if !strings.Contains(got, want) {
			t.Errorf("report %s lacks %s", got, want)
		}
	}
	// The daemon decides what counts as running; the command line never leaves the host's hook.
	if strings.Contains(got, "SECRET") || strings.Contains(got, "npm run dev") {
		t.Errorf("report carries a shell's command line: %s", got)
	}
}

func TestBackgroundReport_AnEmptyListIsAReport_AMissingOneIsNot(t *testing.T) {
	params, ok := backgroundReportParams("p-1", strings.NewReader(`{"background_tasks":[]}`))
	if !ok {
		t.Fatal("an empty list says nothing runs, and must be sent")
	}
	tasks := params["background"].(map[string]any)["tasks"].([]map[string]any)
	if len(tasks) != 0 {
		t.Fatalf("tasks = %v", tasks)
	}
	if _, ok := backgroundReportParams("p-1", strings.NewReader(`{"stop_hook_active":false}`)); ok {
		t.Fatal("an older Claude Code that says nothing must leave the daemon reading its footer")
	}
	if _, ok := backgroundReportParams("p-1", strings.NewReader(`not json`)); ok {
		t.Fatal("garbage is not a report")
	}
}

func TestActivityHook_OutsideBeagleTerm_DoesNothing(t *testing.T) {
	t.Setenv("BEAGLE_PROCESS_ID", "")
	t.Setenv(ProcessTokenEnv, "")
	connected := false
	code := activityHook([]string{"stop"}, strings.NewReader(stopPayload), io.Discard,
		func() (hookCaller, error) { connected = true; return &fakeHookCaller{}, nil })
	if code != 0 || connected {
		t.Fatalf("code=%d connected=%v", code, connected)
	}
}

func TestActivityHook_ReportsToTheDaemon_AndNeverFailsTheTurn(t *testing.T) {
	t.Setenv("BEAGLE_PROCESS_ID", "p-9")
	t.Setenv(ProcessTokenEnv, "tok")
	f := &fakeHookCaller{}
	if code := activityHook([]string{"subagent-stop"}, strings.NewReader(stopPayload), io.Discard,
		func() (hookCaller, error) { return f, nil }); code != 0 {
		t.Fatalf("code = %d", code)
	}
	if f.method != "process.reportActivity" || !f.closed {
		t.Fatalf("method=%q closed=%v", f.method, f.closed)
	}
	if p := f.params.(map[string]any); p["processId"] != "p-9" {
		t.Fatalf("params = %v", p)
	}

	// A daemon that cannot be reached is a note on stderr, never a failed hook.
	var errOut strings.Builder
	if code := activityHook([]string{"stop"}, strings.NewReader(stopPayload), &errOut,
		func() (hookCaller, error) { return nil, errors.New("no daemon") }); code != 0 {
		t.Fatalf("code = %d", code)
	}
	if !strings.Contains(errOut.String(), "no daemon") {
		t.Fatalf("stderr = %q", errOut.String())
	}
}
