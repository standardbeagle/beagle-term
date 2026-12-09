package main

import (
	"encoding/json"
	"errors"
	"io"
	"os"
	"path/filepath"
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

// Claude Code's own lifecycle hooks are the authority on where its turn is: each one reports a state the daemon
// holds until the next one, tagged with the hook that said it.
func TestActivityHook_ReportsTheLifecycleStateOfEachHook(t *testing.T) {
	t.Setenv("BEAGLE_PROCESS_ID", "p-9")
	t.Setenv(ProcessTokenEnv, "tok")
	cases := []struct {
		event, payload, state, source, evidence string
	}{
		// A resumed session is at its prompt until the next prompt is submitted — the agent that sat "working".
		{"session-start", `{"hook_event_name":"SessionStart","source":"resume"}`, "idle", "hook:SessionStart", "resumed"},
		{"session-start", `{"source":"startup"}`, "idle", "hook:SessionStart", ""},
		{"user-prompt-submit", `{"prompt":"go"}`, "working", "hook:UserPromptSubmit", ""},
		{"pre-tool-use", `{"tool_name":"Bash"}`, "working", "hook:PreToolUse", ""},
		{"post-tool-use", `{"tool_name":"Bash"}`, "working", "hook:PostToolUse", ""},
		{"notification", `{"notification_type":"permission_prompt","message":"Claude needs your permission to use Bash"}`,
			"needs-input", "hook:Notification", "Claude needs your permission to use Bash"},
		{"notification", `{"notification_type":"idle_prompt","message":"Claude is waiting for your input"}`, "idle", "hook:Notification", ""},
		{"notification", `{"message":"Claude needs your permission to use Edit"}`, "needs-input", "hook:Notification", "Claude needs your permission to use Edit"},
		{"stop", `{"stop_hook_active":false}`, "idle", "hook:Stop", ""},
	}
	for _, c := range cases {
		f := &fakeHookCaller{}
		activityHook([]string{c.event}, strings.NewReader(c.payload), io.Discard, func() (hookCaller, error) { return f, nil })
		p, _ := f.params.(map[string]any)
		if p == nil || p["state"] != c.state || p["lifecycle"] != c.source {
			t.Errorf("%s %s: params = %v", c.event, c.payload, p)
			continue
		}
		if ev, _ := p["evidence"].(string); ev != c.evidence {
			t.Errorf("%s: evidence = %q, want %q", c.event, ev, c.evidence)
		}
	}
}

func TestActivityHook_StopCarriesTheBackgroundWithItsState_SubagentStopOnlyTheBackground(t *testing.T) {
	t.Setenv("BEAGLE_PROCESS_ID", "p-9")
	t.Setenv(ProcessTokenEnv, "tok")
	f := &fakeHookCaller{}
	activityHook([]string{"stop"}, strings.NewReader(stopPayload), io.Discard, func() (hookCaller, error) { return f, nil })
	p := f.params.(map[string]any)
	if p["state"] != "idle" || p["background"] == nil {
		t.Fatalf("stop params = %v", p)
	}
	f = &fakeHookCaller{}
	activityHook([]string{"subagent-stop"}, strings.NewReader(stopPayload), io.Discard, func() (hookCaller, error) { return f, nil })
	p = f.params.(map[string]any)
	if _, has := p["state"]; has || p["background"] == nil {
		t.Fatalf("subagent-stop params = %v", p)
	}
	// A Notification that is neither an input request nor the idle reminder says nothing: no call at all.
	f = &fakeHookCaller{}
	activityHook([]string{"notification"}, strings.NewReader(`{"notification_type":"auth_success","message":"ok"}`), io.Discard,
		func() (hookCaller, error) { return f, nil })
	if f.method != "" {
		t.Fatalf("an unrelated notification was reported: %v", f.params)
	}
}

func TestActivityHook_ASubagentsToolCalls_AreNotTheTerminalsTurn_ItsPermissionPromptIs(t *testing.T) {
	t.Setenv("BEAGLE_PROCESS_ID", "p-9")
	t.Setenv(ProcessTokenEnv, "tok")
	for _, event := range []string{"pre-tool-use", "post-tool-use"} {
		f := &fakeHookCaller{}
		activityHook([]string{event}, strings.NewReader(`{"tool_name":"Bash","agent_id":"agent-abc123","agent_type":"general-purpose"}`),
			io.Discard, func() (hookCaller, error) { return f, nil })
		if f.method != "" {
			t.Errorf("%s inside a subagent was reported as the terminal's: %v", event, f.params)
		}
	}
	f := &fakeHookCaller{}
	activityHook([]string{"notification"}, strings.NewReader(
		`{"agent_id":"agent-abc123","notification_type":"permission_prompt","message":"Claude needs your permission to use Bash"}`),
		io.Discard, func() (hookCaller, error) { return f, nil })
	if p, _ := f.params.(map[string]any); p == nil || p["state"] != "needs-input" {
		t.Fatalf("a subagent's permission prompt must still stop the terminal: %v", f.params)
	}
}

// The Stop payload of a main agent after its subagent reported and left a shell running, as Claude Code 2.1.340
// sent it (captured 2026-12-09 with a hook that saved stdin): the subagent is gone from the list, the shell stays,
// and nothing in the entry says whose it is. The transcripts say: the launch line is in the subagent's.
func TestBackgroundReport_NamesWhoLaunchedEachShell_FromTheTranscripts(t *testing.T) {
	dir := t.TempDir()
	main := filepath.Join(dir, "s1.jsonl")
	sub := filepath.Join(dir, "s1", "subagents")
	if err := os.MkdirAll(sub, 0o755); err != nil {
		t.Fatal(err)
	}
	write := func(path, body string) {
		if err := os.WriteFile(path, []byte(body), 0o600); err != nil {
			t.Fatal(err)
		}
	}
	write(main, `{"type":"user","message":{"content":[{"type":"tool_result","content":"Command running in background with ID: bown1. Output is being written to: /tmp/claude-1000/x/s1/tasks/bown1.output"}]}}`+"\n")
	write(filepath.Join(sub, "agent-ae39b8105cfc135b7.jsonl"),
		`{"type":"user","message":{"content":[{"tool_use_id":"toolu_1","type":"tool_result","content":"Command running in background with ID: bvm18kyu9. Output is being written to: /tmp/claude-1000/x/s1/tasks/bvm18kyu9.output"}]}}`+"\n")
	payload := `{"session_id":"s1","transcript_path":"` + main + `","hook_event_name":"Stop","background_tasks":[
	  {"id":"bvm18kyu9","type":"shell","status":"running","description":"Start sleep 200 in background","command":"sleep 200"},
	  {"id":"bown1","type":"shell","status":"running","description":"Build"},
	  {"id":"bunknown","type":"shell","status":"running","description":"Nobody launched this"}]}`
	params, ok := backgroundReportParams("p-1", strings.NewReader(payload))
	if !ok {
		t.Fatal("report expected")
	}
	tasks := params["background"].(map[string]any)["tasks"].([]map[string]any)
	if tasks[0]["launchedBy"] != "ae39b8105cfc135b7" || tasks[0]["outputFile"] != "/tmp/claude-1000/x/s1/tasks/bvm18kyu9.output" {
		t.Errorf("subagent's shell: %v", tasks[0])
	}
	if tasks[1]["launchedBy"] != "main" {
		t.Errorf("main's shell: %v", tasks[1])
	}
	if _, named := tasks[2]["launchedBy"]; named {
		t.Errorf("an id found nowhere must stay unattributed (the daemon then counts it as the main agent's): %v", tasks[2])
	}
	if _, has := params["background"].(map[string]any)["stoppingAgent"]; has {
		t.Error("a main agent's Stop names no stopping agent")
	}
}

func TestBackgroundReport_ASubagentStop_NamesTheAgentThatStopped(t *testing.T) {
	payload := `{"hook_event_name":"SubagentStop","agent_id":"ae39b8105cfc135b7","background_tasks":[
	  {"id":"ae39b8105cfc135b7","type":"subagent","status":"running","agent_type":"general-purpose"}]}`
	params, _ := backgroundReportParams("p-1", strings.NewReader(payload))
	bg := params["background"].(map[string]any)
	if bg["stoppingAgent"] != "ae39b8105cfc135b7" {
		t.Fatalf("background = %v", bg)
	}
	if bg["tasks"].([]map[string]any)[0]["id"] != "ae39b8105cfc135b7" {
		t.Fatalf("the agent's id must be relayed: %v", bg["tasks"])
	}
}

func TestFindLaunch_AnIdIsMatchedWhole(t *testing.T) {
	data := []byte(`with ID: b12. Output is being written to: /t/tasks/b12.output`)
	if _, ok := findLaunch(data, "b1"); ok {
		t.Fatal("b1 is not b12")
	}
	l, ok := findLaunch(data, "b12")
	if !ok || l.output != "/t/tasks/b12.output" {
		t.Fatalf("launch = %+v ok=%v", l, ok)
	}
}
