package main

import (
	"bytes"
	"errors"
	"strings"
	"testing"
)

func TestTurnHook_Prompt_ReportsWhatTheUserSubmitted(t *testing.T) {
	s := &bridgeCaller{}
	code := turnHook([]string{"user-prompt-submit"}, strings.NewReader(`{"prompt":"fix the flaky test","session_id":"x"}`),
		&bytes.Buffer{}, &bytes.Buffer{}, inTerminal, func() (hookCaller, error) { return s, nil })
	if code != 0 {
		t.Fatal("a hook always exits 0")
	}
	if got := strings.Join(s.methods(), ","); got != "turn.report" {
		t.Fatalf("calls %s", got)
	}
	if p := s.calls[0].Params; p["event"] != "prompt" || p["prompt"] != "fix the flaky test" {
		t.Errorf("params %v", p)
	}
	if !s.closed {
		t.Error("connection left open")
	}
}

func TestTurnHook_PostToolUse_ReportsTheFileAWriteToolWrote(t *testing.T) {
	for tool, input := range map[string]string{
		"Edit":         `{"file_path":"/w/a.go","old_string":"x","new_string":"y"}`,
		"Write":        `{"file_path":"/w/a.go","content":"x"}`,
		"NotebookEdit": `{"notebook_path":"/w/a.go"}`,
	} {
		s := &bridgeCaller{}
		turnHook([]string{"post-tool-use"}, strings.NewReader(`{"tool_name":"`+tool+`","tool_input":`+input+`}`),
			&bytes.Buffer{}, &bytes.Buffer{}, inTerminal, func() (hookCaller, error) { return s, nil })
		if len(s.calls) != 1 || s.calls[0].Params["event"] != "tool" {
			t.Fatalf("%s: calls %v", tool, s.calls)
		}
		files, _ := s.calls[0].Params["files"].([]any)
		if len(files) != 1 || files[0] != "/w/a.go" {
			t.Errorf("%s: files %v", tool, s.calls[0].Params["files"])
		}
	}
}

func TestTurnHook_ToolThatWritesNothing_DoesNotConnect(t *testing.T) {
	connected := false
	turnHook([]string{"post-tool-use"}, strings.NewReader(`{"tool_name":"Bash","tool_input":{"command":"ls"}}`),
		&bytes.Buffer{}, &bytes.Buffer{}, inTerminal, func() (hookCaller, error) { connected = true; return &bridgeCaller{}, nil })
	if connected {
		t.Error("a Bash call wrote no file, so there is nothing to report")
	}
}

func TestTurnHook_Stop_ReportsTheEnd(t *testing.T) {
	s := &bridgeCaller{}
	turnHook([]string{"stop"}, strings.NewReader(`{"stop_hook_active":false}`), &bytes.Buffer{}, &bytes.Buffer{}, inTerminal,
		func() (hookCaller, error) { return s, nil })
	if len(s.calls) != 1 || s.calls[0].Params["event"] != "stop" {
		t.Errorf("calls %v", s.calls)
	}
}

func TestTurnHook_OutsideATerminal_OrWithoutADaemon_IsSilent(t *testing.T) {
	connected := false
	var errOut bytes.Buffer
	turnHook([]string{"stop"}, strings.NewReader(`{}`), &bytes.Buffer{}, &errOut, hookEnv(nil),
		func() (hookCaller, error) { connected = true; return &bridgeCaller{}, nil })
	if connected || errOut.Len() != 0 {
		t.Errorf("outside a terminal: connected %v stderr %q", connected, errOut.String())
	}
	if code := turnHook([]string{"stop"}, strings.NewReader(`{}`), &bytes.Buffer{}, &errOut, inTerminal,
		func() (hookCaller, error) { return nil, errors.New("no daemon") }); code != 0 || errOut.Len() != 0 {
		t.Errorf("no daemon: code %d stderr %q", code, errOut.String())
	}
}

func TestTurnHook_UnknownEvent_PrintsUsage_ExitsZero(t *testing.T) {
	var errOut bytes.Buffer
	if code := turnHook([]string{"pre-compact"}, strings.NewReader(""), &bytes.Buffer{}, &errOut, inTerminal, nil); code != 0 {
		t.Fatal("exit must be 0")
	}
	if !strings.Contains(errOut.String(), "usage") {
		t.Errorf("stderr %q", errOut.String())
	}
}

func TestTurnReport_CarriesTheCallerToken(t *testing.T) {
	if !wantsCallerToken("turn.report") {
		t.Error("turn.report must prove its terminal with the token")
	}
}

func TestPluginHooks_ReportTurns(t *testing.T) {
	raw, err := agentPluginFS.ReadFile("agent-plugin/beagleterm/hooks/hooks.json")
	if err != nil {
		t.Skipf("plugin not embedded under that path: %v", err)
	}
	for _, cmd := range []string{"bctl turn hook user-prompt-submit", "bctl turn hook post-tool-use", "bctl turn hook stop"} {
		if !strings.Contains(string(raw), cmd) {
			t.Errorf("hook %q missing", cmd)
		}
	}
}

// An agent that ends its turn on a question in its terminal's text is asked, once, to post it as a card.
func TestTurnHook_Stop_HandsTheAgentTheDaemonsNudge(t *testing.T) {
	const asks = `{"stop_hook_active":false,"last_assistant_message":"All green. Shall I merge it?"}`
	run := func(stdin string, env map[string]string, reply string) (string, map[string]any) {
		s := &bridgeCaller{replies: map[string]string{"turn.report": reply}}
		var out bytes.Buffer
		e := map[string]string{ProcessTokenEnv: "tok", "CLAUDE_CODE_ENTRYPOINT": "cli"}
		for k, v := range env {
			e[k] = v
		}
		if code := turnHook([]string{"stop"}, strings.NewReader(stdin), &out, &bytes.Buffer{}, hookEnv(e),
			func() (hookCaller, error) { return s, nil }); code != 0 {
			t.Fatalf("exit %d", code)
		}
		if len(s.calls) != 1 {
			t.Fatalf("the stop itself is always reported: %v", s.calls)
		}
		return out.String(), s.calls[0].Params
	}

	out, params := run(asks, nil, `{"recorded":true,"nudge":"post a card"}`)
	if params["said"] != "All green. Shall I merge it?" || params["canContinue"] != true {
		t.Errorf("params %v", params)
	}
	if strings.TrimSpace(out) != `{"decision":"block","reason":"post a card"}` {
		t.Errorf("output %q", out)
	}
	if out, _ := run(asks, nil, `{"recorded":true}`); out != "" {
		t.Errorf("no nudge, no output: %q", out)
	}

	for name, c := range map[string]struct {
		stdin string
		env   map[string]string
	}{
		"already continued once": {`{"stop_hook_active":true,"last_assistant_message":"Shall I?"}`, nil},
		"a subagent":             {`{"agent_id":"a1","last_assistant_message":"Shall I?"}`, nil},
		"claude -p":              {asks, map[string]string{"CLAUDE_CODE_ENTRYPOINT": "sdk-cli"}},
		"switched off":           {asks, map[string]string{QuestionNudgeEnv: "off"}},
	} {
		if _, params := run(c.stdin, c.env, `{}`); params["said"] != nil || params["canContinue"] != nil {
			t.Errorf("%s: sent %v", name, params)
		}
	}
}
