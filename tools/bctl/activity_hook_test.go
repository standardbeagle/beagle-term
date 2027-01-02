package main

import (
	"encoding/json"
	"errors"
	"io"
	"slices"
	"strings"
	"testing"
	"time"
	"unicode/utf8"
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
	for _, want := range []string{`"processId":"p-1"`, `"id":"a1"`, `"id":"b1"`, `"id":"m1"`, `"type":"subagent"`, `"agentType":"general-purpose"`,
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
	code := activityHook([]string{"stop"}, strings.NewReader(stopPayload), io.Discard, io.Discard,
		func() (hookCaller, error) { connected = true; return &fakeHookCaller{}, nil })
	if code != 0 || connected {
		t.Fatalf("code=%d connected=%v", code, connected)
	}
}

func TestActivityHook_ReportsToTheDaemon_AndNeverFailsTheTurn(t *testing.T) {
	t.Setenv("BEAGLE_PROCESS_ID", "p-9")
	t.Setenv(ProcessTokenEnv, "tok")
	f := &fakeHookCaller{}
	if code := activityHook([]string{"subagent-stop"}, strings.NewReader(stopPayload), io.Discard, io.Discard,
		func() (hookCaller, error) { return f, nil }); code != 0 {
		t.Fatalf("code = %d", code)
	}
	if f.method != "process.reportActivity" || !f.closed {
		t.Fatalf("method=%q closed=%v", f.method, f.closed)
	}
	// It says whose hook it is: the daemon drops a Claude hook for a terminal whose own agent is another (agy).
	if p := f.params.(map[string]any); p["processId"] != "p-9" || p["hook"] != "claude" {
		t.Fatalf("params = %v", p)
	}

	// A daemon that cannot be reached is a note on stderr, never a failed hook.
	var errOut strings.Builder
	if code := activityHook([]string{"stop"}, strings.NewReader(stopPayload), io.Discard, &errOut,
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
		activityHook([]string{c.event}, strings.NewReader(c.payload), io.Discard, io.Discard, func() (hookCaller, error) { return f, nil })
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
	activityHook([]string{"stop"}, strings.NewReader(stopPayload), io.Discard, io.Discard, func() (hookCaller, error) { return f, nil })
	p := f.params.(map[string]any)
	if p["state"] != "idle" || p["background"] == nil {
		t.Fatalf("stop params = %v", p)
	}
	f = &fakeHookCaller{}
	activityHook([]string{"subagent-stop"}, strings.NewReader(stopPayload), io.Discard, io.Discard, func() (hookCaller, error) { return f, nil })
	p = f.params.(map[string]any)
	if _, has := p["state"]; has || p["background"] == nil {
		t.Fatalf("subagent-stop params = %v", p)
	}
	// A Notification that is neither an input request nor the idle reminder says nothing: no call at all.
	f = &fakeHookCaller{}
	activityHook([]string{"notification"}, strings.NewReader(`{"notification_type":"auth_success","message":"ok"}`), io.Discard, io.Discard,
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
		activityHook([]string{event}, strings.NewReader(`{"tool_name":"Bash","tool_use_id":"toolu_1","agent_id":"agent-abc123","agent_type":"general-purpose"}`),
			io.Discard, io.Discard, func() (hookCaller, error) { return f, nil })
		p, _ := f.params.(map[string]any)
		if _, has := p["state"]; has {
			t.Errorf("%s inside a subagent was reported as the terminal's turn: %v", event, p)
		}
		// It is still a sign the subagent is alive: the event goes, with the subagent it fired in (AgentWork), and its
		// state as agentState — the daemon, which knows the ids SubagentStart announced, decides whose turn it is (an
		// agent_id is also on every hook of a `claude --agent` session's own).
		if p == nil || p["event"] != hookEvents[event] || p["agentId"] != "agent-abc123" || p["agentState"] != "working" || p["agentLifecycle"] != "hook:"+hookEvents[event] {
			t.Errorf("%s inside a subagent: params = %v", event, p)
		}
	}
	f := &fakeHookCaller{}
	activityHook([]string{"notification"}, strings.NewReader(
		`{"agent_id":"agent-abc123","notification_type":"permission_prompt","message":"Claude needs your permission to use Bash"}`),
		io.Discard, io.Discard, func() (hookCaller, error) { return f, nil })
	if p, _ := f.params.(map[string]any); p == nil || p["state"] != "needs-input" {
		t.Fatalf("a subagent's permission prompt must still stop the terminal: %v", f.params)
	}
}

func TestActivityHook_StopSaysWhatItScheduledAndHowItClosed_WithoutThePrompts(t *testing.T) {
	t.Setenv("BEAGLE_PROCESS_ID", "p-9")
	t.Setenv(ProcessTokenEnv, "tok")
	background := func(event, payload string) map[string]any {
		t.Helper()
		f := &fakeHookCaller{}
		activityHook([]string{event}, strings.NewReader(payload), io.Discard, io.Discard, func() (hookCaller, error) { return f, nil })
		params, _ := f.params.(map[string]any)
		if raw, _ := json.Marshal(params); strings.Contains(string(raw), "SECRET") {
			t.Errorf("a wake-up's prompt was sent: %s", raw)
		}
		bg, _ := params["background"].(map[string]any)
		return bg
	}
	long := strings.Repeat("é", maxSaidBytes) + "Merge it?"
	bg := background("stop", `{"background_tasks":[],"session_crons":[{"id":"c1","prompt":"SECRET"}],"last_assistant_message":"`+long+`"}`)
	said, _ := bg["said"].(string)
	if bg["wakeups"] != 1 || !strings.HasSuffix(said, "Merge it?") || len(said) > maxSaidBytes || !utf8.ValidString(said) {
		t.Errorf("wakeups %v, said %d bytes", bg["wakeups"], len(said))
	}
	if bg = background("stop", `{"background_tasks":[],"session_crons":[],"last_assistant_message":""}`); bg["wakeups"] != 0 || bg["said"] != "" {
		t.Errorf("nothing scheduled and nothing said are answers: %v", bg)
	}
	bg = background("stop", `{"background_tasks":[]}`)
	if _, has := bg["wakeups"]; has {
		t.Error("an older Claude Code did not say what it scheduled")
	}
	if _, has := bg["said"]; has {
		t.Error("an older Claude Code did not say how it closed")
	}
	if _, has := background("subagent-stop", `{"agent_id":"a-1","background_tasks":[],"last_assistant_message":"Shall I?"}`)["said"]; has {
		t.Error("a subagent's closing words are not the turn's")
	}
}

func TestBackgroundReport_PastTheBoundOnlyTheStatusesAreSent(t *testing.T) {
	past := func(tail string) []string {
		t.Helper()
		ended := strings.Repeat(`{"type":"shell","status":"completed"},`, maxHookTasks)
		params, ok := backgroundReportParams("p-1", strings.NewReader(`{"background_tasks":[`+ended+tail+`]}`))
		if !ok {
			t.Fatal("not reported")
		}
		var statuses []string
		for _, task := range params["background"].(map[string]any)["tasks"].([]map[string]any)[maxHookTasks:] {
			if task["type"] != "other" {
				t.Errorf("past the bound: %v", task)
			}
			statuses = append(statuses, task["status"].(string))
		}
		return statuses
	}
	done, running := `{"type":"shell","status":"completed"}`, `{"type":"shell","status":"running"}`
	if got := past(done + "," + done); !slices.Equal(got, []string{"completed"}) {
		t.Errorf("nothing runs there: %v", got)
	}
	if got := past(done + "," + running); !slices.Equal(got, []string{"completed", "running"}) {
		t.Errorf("one still runs there: %v", got)
	}
}

func TestActivityHook_NamesTheSessionItFiredIn(t *testing.T) {
	t.Setenv("BEAGLE_PROCESS_ID", "p-9")
	t.Setenv(ProcessTokenEnv, "tok")
	f := &fakeHookCaller{}
	activityHook([]string{"stop"}, strings.NewReader(`{"session_id":"s-1"}`), io.Discard, io.Discard, func() (hookCaller, error) { return f, nil })
	if params, _ := f.params.(map[string]any); params["session"] != "s-1" {
		t.Errorf("sent %v", params)
	}
	// What started it tells a session the user cleared to from one a tool call runs.
	activityHook([]string{"session-start"}, strings.NewReader(`{"session_id":"s-2","source":"clear"}`), io.Discard, io.Discard, func() (hookCaller, error) { return f, nil })
	if params, _ := f.params.(map[string]any); params["session"] != "s-2" || params["sessionSource"] != "clear" {
		t.Errorf("sent %v", params)
	}
}

func TestBackgroundReport_AnIdNoRecordCouldHaveIsNotSent(t *testing.T) {
	params, ok := backgroundReportParams("p-1", strings.NewReader(`{"background_tasks":[{"id":"bad id;rm","type":"shell","status":"running"}]}`))
	if !ok {
		t.Fatal("the task must still be reported")
	}
	task := params["background"].(map[string]any)["tasks"].([]map[string]any)[0]
	if _, has := task["id"]; has {
		t.Fatalf("an id outside the protocol's id set was relayed: %v", task)
	}
}

// The ids a hook names go to the daemon as they are, with the event, so it can tell which tool call or subagent is
// running (AgentWork.cs) — a Bash call that prints nothing for twenty minutes is not a stalled agent.
func TestActivityHook_RelaysTheToolCallAndSubagentItNames(t *testing.T) {
	t.Setenv("BEAGLE_PROCESS_ID", "p-9")
	t.Setenv(ProcessTokenEnv, "tok")
	cases := []struct {
		event, payload, state, evidence string
		want                            map[string]string
	}{
		{"pre-tool-use", `{"tool_name":"Bash","tool_use_id":"toolu_01"}`, "working", "",
			map[string]string{"event": "PreToolUse", "toolUseId": "toolu_01", "toolName": "Bash"}},
		{"post-tool-use-failure", `{"tool_name":"Bash","tool_use_id":"toolu_01","error":"exit 1"}`, "working", "",
			map[string]string{"event": "PostToolUseFailure", "toolUseId": "toolu_01"}},
		// Claude's own permission check refused the call (auto mode): what was to run, and why not, stays here.
		{"permission-denied", `{"tool_name":"Bash","tool_use_id":"toolu_01","tool_input":{"command":"rm -rf x"},"reason":"rm -rf x is not allowed"}`, "working", "",
			map[string]string{"event": "PermissionDenied", "toolUseId": "toolu_01", "toolName": "Bash"}},
		{"subagent-start", `{"agent_id":"a-7","agent_type":"Explore"}`, "", "",
			map[string]string{"event": "SubagentStart", "agentId": "a-7", "agentType": "Explore"}},
		{"session-end", `{"reason":"prompt_input_exit"}`, "", "", map[string]string{"event": "SessionEnd"}},
		{"interrupt", `{"source":"user","reason":"stop"}`, "idle", "interrupted", map[string]string{"event": "Interrupt"}},
		{"stop-failure", `{"error":"rate_limit"}`, "idle", "the turn stopped on an error", map[string]string{"event": "StopFailure"}},
		{"permission-request", `{"tool_name":"Bash","tool_input":{"command":"rm -rf x"}}`, "needs-input", "Permission: Bash",
			map[string]string{"event": "PermissionRequest"}},
	}
	for _, c := range cases {
		f := &fakeHookCaller{}
		activityHook([]string{c.event}, strings.NewReader(c.payload), io.Discard, io.Discard, func() (hookCaller, error) { return f, nil })
		p, _ := f.params.(map[string]any)
		if p == nil {
			t.Errorf("%s: nothing reported", c.event)
			continue
		}
		for k, v := range c.want {
			if p[k] != v {
				t.Errorf("%s: %s = %v, want %q (params %v)", c.event, k, p[k], v, p)
			}
		}
		state, _ := p["state"].(string)
		evidence, _ := p["evidence"].(string)
		if state != c.state || evidence != c.evidence {
			t.Errorf("%s: state %q evidence %q, want %q %q", c.event, state, evidence, c.state, c.evidence)
		}
		// The tool's input never leaves the host's hook.
		if raw, _ := json.Marshal(p); strings.Contains(string(raw), "rm -rf") {
			t.Errorf("%s: params carry the tool's input: %s", c.event, raw)
		}
	}
}

// Each hook says when it fired, by this machine's clock: hooks run as separate processes on separate connections and
// can land out of order, and the daemon orders them by this, never by arrival.
func TestActivityHook_SaysWhenItFired(t *testing.T) {
	t.Setenv("BEAGLE_PROCESS_ID", "p-9")
	t.Setenv(ProcessTokenEnv, "tok")
	before := time.Now().UnixMilli()
	f := &fakeHookCaller{}
	activityHook([]string{"post-tool-use"}, strings.NewReader(`{"tool_name":"Bash","tool_use_id":"toolu_1"}`), io.Discard, io.Discard,
		func() (hookCaller, error) { return f, nil })
	p, _ := f.params.(map[string]any)
	at, ok := p["at"].(int64)
	if !ok || at < before || at > time.Now().UnixMilli() {
		t.Fatalf("at = %v (%T), want a unix-ms time of the hook's start", p["at"], p["at"])
	}
}

// The agent's own word on where it works (the hook input's cwd) goes to the daemon, which ranks it first while the
// agent is in front; a relative or garbled one is not sent.
func TestActivityHook_RelaysTheAgentsCwd(t *testing.T) {
	t.Setenv("BEAGLE_PROCESS_ID", "p-9")
	t.Setenv(ProcessTokenEnv, "tok")
	f := &fakeHookCaller{}
	activityHook([]string{"post-tool-use"}, strings.NewReader(`{"cwd":"/home/u/work/repo","tool_name":"Bash"}`), io.Discard, io.Discard,
		func() (hookCaller, error) { return f, nil })
	if p := f.params.(map[string]any); p["cwd"] != "/home/u/work/repo" {
		t.Fatalf("params = %v", p)
	}
	f = &fakeHookCaller{}
	activityHook([]string{"post-tool-use"}, strings.NewReader(`{"cwd":"relative/dir","tool_name":"Bash"}`), io.Discard, io.Discard,
		func() (hookCaller, error) { return f, nil })
	if _, has := f.params.(map[string]any)["cwd"]; has {
		t.Fatalf("a relative cwd was sent: %v", f.params)
	}
}

func TestTodoSteps_CountsTheListAndSendsNoText(t *testing.T) {
	h := hookPayload{ToolName: "TodoWrite", ToolInput: json.RawMessage(`{"todos":[{"content":"secret plan","status":"completed"},{"content":"b","status":"in_progress"},{"content":"c","status":"pending"}]}`)}
	done, total, ok := todoSteps(h)
	if !ok || done != 1 || total != 3 {
		t.Fatalf("todoSteps = %d, %d, %v; want 1, 3, true", done, total, ok)
	}
	if _, _, ok := todoSteps(hookPayload{ToolName: "Bash", ToolInput: h.ToolInput}); ok {
		t.Fatal("a tool other than TodoWrite counted as a task list")
	}
	if _, _, ok := todoSteps(hookPayload{ToolName: "TodoWrite", ToolInput: json.RawMessage(`{"todos":[]}`)}); ok {
		t.Fatal("an empty list counted")
	}
}

// judgingCaller is a daemon with command approval: it gives one judgement and keeps what it was asked.
type judgingCaller struct {
	judgement string
	err       error
	calls     []string
	asked     any
}

func (j *judgingCaller) Call(method string, params any) (json.RawMessage, error) {
	j.calls = append(j.calls, method)
	if method == "commandPolicy.judge" {
		j.asked = params
		return json.RawMessage(j.judgement), j.err
	}
	return json.RawMessage(`{}`), nil
}
func (j *judgingCaller) Close() error { return nil }

func TestPermissionRequest_IsAnsweredByCommandApproval_OrLeftToClaudesDialog(t *testing.T) {
	t.Setenv("BEAGLE_PROCESS_ID", "p-9")
	t.Setenv(ProcessTokenEnv, "tok")
	const judge, report = "commandPolicy.judge", "process.reportActivity"
	const bash = `{"tool_name":"Bash","tool_input":{"command":"make all && ls"}}`
	cases := []struct {
		name, payload, judgement string
		err                      error
		behavior, message        string
		calls                    []string
	}{
		// An answered request asked nobody: the terminal is not reported as needing input.
		{"allowed", bash, `{"verdict":"allow"}`, nil, "allow", "", []string{judge}},
		{"refused with advice", bash, `{"verdict":"refuse","message":"Instead: read it first."}`, nil, "deny", "Instead: read it first.", []string{judge}},
		{"on the blocklist", bash, `{"verdict":"ask"}`, nil, "", "", []string{judge, report}},
		{"switched off", bash, `{"verdict":"off"}`, nil, "", "", []string{judge, report}},
		{"a refusal without words", bash, `{"verdict":"refuse"}`, nil, "", "", []string{judge, report}},
		{"a word of a newer server", bash, `{"verdict":"later"}`, nil, "", "", []string{judge, report}},
		{"not an answer", bash, `[]`, nil, "", "", []string{judge, report}},
		{"an older server", bash, ``, errors.New("method not found"), "", "", []string{judge, report}},
		{"another tool", `{"tool_name":"PowerShell","tool_input":{"command":"ls"}}`, `{"verdict":"allow"}`, nil, "", "", []string{report}},
		{"out of the sandbox", `{"tool_name":"Bash","tool_input":{"command":"ls","dangerouslyDisableSandbox":true}}`, `{"verdict":"allow"}`, nil, "", "", []string{report}},
		{"in plan mode", `{"permission_mode":"plan","tool_name":"Bash","tool_input":{"command":"ls"}}`, `{"verdict":"allow"}`, nil, "", "", []string{report}},
		{"no command", `{"tool_name":"Bash","tool_input":{}}`, `{"verdict":"allow"}`, nil, "", "", []string{report}},
	}
	for _, c := range cases {
		j := &judgingCaller{judgement: c.judgement, err: c.err}
		var out strings.Builder
		if code := activityHook([]string{"permission-request"}, strings.NewReader(c.payload), &out, io.Discard, func() (hookCaller, error) { return j, nil }); code != 0 {
			t.Errorf("%s: code = %d", c.name, code)
		}
		if strings.Join(j.calls, " ") != strings.Join(c.calls, " ") {
			t.Errorf("%s: calls %v, want %v", c.name, j.calls, c.calls)
		}
		if len(c.calls) > 0 && c.calls[0] == judge && j.asked.(map[string]any)["command"] != "make all && ls" {
			t.Errorf("%s: asked about %v", c.name, j.asked)
		}
		if c.behavior == "" {
			if out.Len() != 0 {
				t.Errorf("%s: answered Claude with %s", c.name, out.String())
			}
			continue
		}
		var answer struct {
			Hook struct {
				Event    string `json:"hookEventName"`
				Decision struct{ Behavior, Message string }
			} `json:"hookSpecificOutput"`
		}
		if err := json.Unmarshal([]byte(out.String()), &answer); err != nil || answer.Hook.Event != "PermissionRequest" ||
			answer.Hook.Decision.Behavior != c.behavior || answer.Hook.Decision.Message != c.message {
			t.Errorf("%s: answer %s (%v)", c.name, out.String(), err)
		}
	}
}

func TestPermissionRequest_WithoutASessionServer_IsLeftToClaude(t *testing.T) {
	t.Setenv("BEAGLE_PROCESS_ID", "p-9")
	t.Setenv(ProcessTokenEnv, "tok")
	var out strings.Builder
	code := activityHook([]string{"permission-request"}, strings.NewReader(`{"tool_name":"Bash","tool_input":{"command":"ls"}}`), &out, io.Discard,
		func() (hookCaller, error) { return nil, errors.New("no daemon") })
	if code != 0 || out.Len() != 0 {
		t.Fatalf("code=%d out=%q", code, out.String())
	}
}
