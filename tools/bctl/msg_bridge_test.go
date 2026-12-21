package main

import (
	"bytes"
	"encoding/json"
	"errors"
	"strings"
	"testing"
)

// bridgeCaller answers each method with a fixed reply (or error) and records every call, in order.
type bridgeCaller struct {
	replies map[string]string
	errs    map[string]error
	calls   []fakeCall
	closed  bool
}

func (s *bridgeCaller) Call(method string, params any) (json.RawMessage, error) {
	raw, _ := json.Marshal(params)
	var p map[string]any
	_ = json.Unmarshal(raw, &p)
	s.calls = append(s.calls, fakeCall{Method: method, Params: p})
	if err := s.errs[method]; err != nil {
		return nil, err
	}
	if r, ok := s.replies[method]; ok {
		return json.RawMessage(r), nil
	}
	return json.RawMessage(`{}`), nil
}
func (s *bridgeCaller) Close() error { s.closed = true; return nil }

func (s *bridgeCaller) methods() []string {
	var out []string
	for _, c := range s.calls {
		out = append(out, c.Method)
	}
	return out
}

func noStdin() (string, error) { return "", errors.New("no stdin") }

// ---- deliver ------------------------------------------------------------------------------------

func TestDeliver_ABareNumberIsAPid_AndTheLabelIsSentAsAClaim(t *testing.T) {
	s := &bridgeCaller{replies: map[string]string{
		"msg.send": `{"messageId":"m7","thread":"m7","from":{"address":"%1","verified":true},"results":[{"address":"%2","processId":"p2","delivered":true,"mode":"mailbox","status":"queued"}]}`,
	}}
	var out, errOut bytes.Buffer
	code, ok := runMsgBridge(s, "deliver", []string{"--to", "4242", "--from-label", "agnt", "--", "console", "error"}, false, noStdin, &out, &errOut)
	if !ok || code != 0 {
		t.Fatalf("code %d ok %v: %s", code, ok, errOut.String())
	}
	p := s.calls[0].Params
	if p["to"] != "pid:4242" || p["label"] != "agnt" || p["text"] != "console error" {
		t.Errorf("params %v", p)
	}
	if _, typed := p["mode"]; typed {
		t.Errorf("deliver must never ask for typed delivery: %v", p)
	}
	if got := strings.TrimSpace(out.String()); got != "m7 queued %2" {
		t.Errorf("out %q", got)
	}
}

func TestDeliver_NamesAndSelfAndRemoteTargetsPassThrough(t *testing.T) {
	for _, to := range []string{"self", "p-abc", "reviewer", "buildhost3/%4"} {
		if got := deliverTarget(to); got != to {
			t.Errorf("deliverTarget(%q) = %q", to, got)
		}
	}
}

func TestDeliver_ARefusalIsFailedAndExitsOne_JSONSaysSo(t *testing.T) {
	s := &bridgeCaller{errs: map[string]error{"msg.send": &RPCError{Code: -32602, Message: "No terminal of this session server runs that process"}}}
	var out, errOut bytes.Buffer
	code, _ := runMsgBridge(s, "deliver", []string{"--to", "99", "--", "x"}, true, noStdin, &out, &errOut)
	if code != 1 {
		t.Fatalf("code %d", code)
	}
	var r map[string]any
	if err := json.Unmarshal(out.Bytes(), &r); err != nil || r["status"] != "failed" {
		t.Errorf("json %q (%v)", out.String(), err)
	}
}

func TestDeliver_APerRecipientRefusalIsFailed(t *testing.T) {
	s := &bridgeCaller{replies: map[string]string{
		"msg.send": `{"messageId":"m8","results":[{"address":"%2","processId":"p2","delivered":false,"mode":"mailbox","reason":"mailbox-full","status":"failed"}]}`,
	}}
	var out, errOut bytes.Buffer
	code, _ := runMsgBridge(s, "deliver", []string{"--to", "%2", "--", "x"}, false, noStdin, &out, &errOut)
	if code != 1 || !strings.Contains(errOut.String(), "mailbox-full") {
		t.Errorf("code %d err %q", code, errOut.String())
	}
}

func TestDeliverStatus_ReadsAnOlderDaemonWithoutStatus(t *testing.T) {
	for _, c := range []struct {
		d    msgDelivery
		want string
	}{
		{msgDelivery{Delivered: true, Mode: "mailbox"}, "queued"},
		{msgDelivery{Delivered: true, Mode: "typed"}, "delivered"},
		{msgDelivery{Queued: true, Mode: "typed"}, "queued"},
		{msgDelivery{Mode: "mailbox", Reason: "mailbox-full"}, "failed"},
	} {
		if got, _ := deliverStatus(&msgSendReply{Results: []msgDelivery{c.d}}); got != c.want {
			t.Errorf("%+v: %s, want %s", c.d, got, c.want)
		}
	}
}

// ---- status / peers -----------------------------------------------------------------------------

func TestStatus_PrintsStateAndHowItWasRead(t *testing.T) {
	s := &bridgeCaller{replies: map[string]string{
		"msg.status": `{"messages":[{"messageId":"m7","state":"read","recipients":[{"to":"%2","state":"read","via":"hook"}]},{"messageId":"buildhost3/m2","state":"unknown","reason":"no-window"}]}`,
	}}
	var out, errOut bytes.Buffer
	code, _ := runMsgBridge(s, "status", []string{"m7", "buildhost3/m2"}, false, noStdin, &out, &errOut)
	if code != 0 {
		t.Fatal(errOut.String())
	}
	got := out.String()
	for _, want := range []string{"m7 read  %2:read via hook", "buildhost3/m2 unknown (no-window)"} {
		if !strings.Contains(got, want) {
			t.Errorf("status output %q lacks %q", got, want)
		}
	}
	if ids := s.calls[0].Params["ids"].([]any); len(ids) != 2 {
		t.Errorf("ids %v", ids)
	}
}

func TestPeers_AsksEveryHost_AndAddressesOthersAsHostSlashAddress(t *testing.T) {
	s := &bridgeCaller{replies: map[string]string{
		"msg.directory": `{"hosts":[
		  {"host":"basehub","label":"basehub","self":true,"processes":[{"processId":"p1","address":"%1","you":true,"name":"bash","state":"working"}]},
		  {"host":"me@buildhost3:22","label":"buildhost3","processes":[{"processId":"p7","address":"%3","name":"claude","title":"agnt-34","state":"idle","agent":"claude"},{"processId":"p8","address":"%4","name":"bash","state":"idle"}]},
		  {"host":"wsl:Ubuntu","label":"Ubuntu","reason":"unreachable"}]}`,
	}}
	var out, errOut bytes.Buffer
	if code, _ := runMsgBridge(s, "peers", []string{"--agents"}, false, noStdin, &out, &errOut); code != 0 {
		t.Fatal(errOut.String())
	}
	if s.calls[0].Params["allHosts"] != true {
		t.Errorf("peers must ask for every host: %v", s.calls[0].Params)
	}
	got := out.String()
	if !strings.Contains(got, "me@buildhost3:22/%3") || !strings.Contains(got, "agnt-34") {
		t.Errorf("peers %q lacks the remote agent", got)
	}
	if strings.Contains(got, "%4") || strings.Contains(got, "%1") {
		t.Errorf("--agents listed a non-agent: %q", got)
	}
	if !strings.Contains(got, "unreachable") {
		t.Errorf("an unreachable host must be shown as such: %q", got)
	}
}

func TestPeers_NoWindow_SaysOnlyThisHostIsListed(t *testing.T) {
	s := &bridgeCaller{replies: map[string]string{
		"msg.directory": `{"hosts":[{"host":null,"label":"this host","self":true,"processes":[]}],"note":"no-window"}`,
	}}
	var out, errOut bytes.Buffer
	runMsgBridge(s, "peers", nil, false, noStdin, &out, &errOut)
	if !strings.Contains(errOut.String(), "no BeagleTerm window") {
		t.Errorf("stderr %q", errOut.String())
	}
}

func TestSenderLabel_MarksAClaimedLabelAndAnUnverifiedSender(t *testing.T) {
	got := senderLabel(msgSender{Address: "client:c1", Label: "agnt"})
	if !strings.Contains(got, "label agnt, claimed") || !strings.Contains(got, "unverified") {
		t.Errorf("%q", got)
	}
	if got := senderLabel(msgSender{Address: "buildhost3/%3", Verified: true}); strings.Contains(got, "unverified") {
		t.Errorf("a verified sender is marked unverified: %q", got)
	}
}

// ---- the plugin's hooks -------------------------------------------------------------------------

const renderedMail = `{"address":"%2","remaining":0,"context":"[BeagleTerm] Message(s)...\n\n<beagleterm-message id=\"m3\" from=\"%1\" verified=\"token\">\nrun the tests\n</beagleterm-message>","messages":[{"messageId":"m3","text":"run the tests","from":{"address":"%1"}}]}`

func hookEnv(vals map[string]string) func(string) string {
	return func(k string) string { return vals[k] }
}

var inTerminal = hookEnv(map[string]string{ProcessTokenEnv: "tok"})

func TestMsgHook_PostToolUse_InjectsTheMail_ThenAcksExactlyIt(t *testing.T) {
	s := &bridgeCaller{replies: map[string]string{"msg.recv": renderedMail}}
	var out, errOut bytes.Buffer
	code := msgHook([]string{"post-tool-use"}, strings.NewReader(`{"hook_event_name":"PostToolUse"}`), &out, &errOut, inTerminal,
		func() (hookCaller, error) { return s, nil })
	if code != 0 {
		t.Fatal("a hook always exits 0")
	}
	var o struct {
		HookSpecificOutput struct {
			HookEventName     string `json:"hookEventName"`
			AdditionalContext string `json:"additionalContext"`
		} `json:"hookSpecificOutput"`
	}
	if err := json.Unmarshal(out.Bytes(), &o); err != nil {
		t.Fatalf("output %q: %v", out.String(), err)
	}
	if o.HookSpecificOutput.HookEventName != "PostToolUse" || !strings.Contains(o.HookSpecificOutput.AdditionalContext, "run the tests") {
		t.Errorf("output %+v", o)
	}
	if got := strings.Join(s.methods(), ","); got != "msg.recv,msg.ack" {
		t.Fatalf("calls %s", got)
	}
	recv, ack := s.calls[0].Params, s.calls[1].Params
	if recv["render"] != "agent" || recv["peek"] != true || recv["hook"] != "post-tool-use" {
		t.Errorf("recv must peek the agent rendering and say which hook it is: %v", recv)
	}
	if ids := ack["ids"].([]any); len(ids) != 1 || ids[0] != "m3" || ack["via"] != "hook" {
		t.Errorf("ack %v", ack)
	}
	if !s.closed {
		t.Error("connection left open")
	}
}

func TestMsgHook_Stop_BlocksWithTheMailAsTheReason(t *testing.T) {
	s := &bridgeCaller{replies: map[string]string{"msg.recv": renderedMail}}
	var out bytes.Buffer
	msgHook([]string{"stop"}, strings.NewReader(`{"stop_hook_active":true}`), &out, &bytes.Buffer{}, inTerminal,
		func() (hookCaller, error) { return s, nil })
	var o map[string]any
	if err := json.Unmarshal(out.Bytes(), &o); err != nil {
		t.Fatal(err)
	}
	if o["decision"] != "block" || !strings.Contains(o["reason"].(string), "run the tests") {
		t.Errorf("stop output %v", o)
	}
}

func TestMsgHook_Stop_WithNoMail_LetsTheAgentStop(t *testing.T) {
	s := &bridgeCaller{replies: map[string]string{"msg.recv": `{"address":"%2","messages":[],"remaining":0}`}}
	var out bytes.Buffer
	msgHook([]string{"stop"}, strings.NewReader(`{}`), &out, &bytes.Buffer{}, inTerminal, func() (hookCaller, error) { return s, nil })
	if out.Len() != 0 {
		t.Errorf("an empty mailbox must print nothing (no block): %q", out.String())
	}
	if strings.Contains(strings.Join(s.methods(), ","), "msg.ack") {
		t.Error("nothing shown, nothing acked")
	}
}

func TestMsgHook_OutsideATerminal_DoesNothing(t *testing.T) {
	var out bytes.Buffer
	connected := false
	msgHook([]string{"post-tool-use"}, strings.NewReader(`{}`), &out, &bytes.Buffer{}, hookEnv(nil),
		func() (hookCaller, error) { connected = true; return &bridgeCaller{}, nil })
	if connected || out.Len() != 0 {
		t.Errorf("connected %v out %q", connected, out.String())
	}
}

func TestMsgHook_InsideASubagent_LeavesTheMailForTheMainAgent(t *testing.T) {
	connected := false
	var out bytes.Buffer
	msgHook([]string{"post-tool-use"}, strings.NewReader(`{"hook_event_name":"PostToolUse","agent_id":"a-1","agent_type":"Explore"}`),
		&out, &bytes.Buffer{}, inTerminal, func() (hookCaller, error) { connected = true; return &bridgeCaller{}, nil })
	if connected || out.Len() != 0 {
		t.Errorf("a subagent's hook consumed the main agent's mail: connected %v out %q", connected, out.String())
	}
}

func TestMsgHook_NoDaemon_IsSilentAndExitsZero(t *testing.T) {
	var out bytes.Buffer
	code := msgHook([]string{"user-prompt-submit"}, strings.NewReader(`{}`), &out, &bytes.Buffer{}, inTerminal,
		func() (hookCaller, error) { return nil, errors.New("no daemon") })
	if code != 0 || out.Len() != 0 {
		t.Errorf("code %d out %q", code, out.String())
	}
}

func TestMsgHook_SessionStart_RegistersTheAgentsInbox_WhenClaudeExportsIt(t *testing.T) {
	s := &bridgeCaller{replies: map[string]string{"msg.recv": `{"messages":[]}`}}
	msgHook([]string{"session-start"}, strings.NewReader(`{}`), &bytes.Buffer{}, &bytes.Buffer{},
		hookEnv(map[string]string{ProcessTokenEnv: "tok", ClaudeMessagingSocketEnv: "/run/user/1000/cc-socks/42.sock"}),
		func() (hookCaller, error) { return s, nil })
	if len(s.calls) == 0 || s.calls[0].Method != "msg.registerInbox" || s.calls[0].Params["socket"] != "/run/user/1000/cc-socks/42.sock" {
		t.Errorf("calls %v", s.calls)
	}
	// Without the variable nothing is registered.
	s2 := &bridgeCaller{replies: map[string]string{"msg.recv": `{"messages":[]}`}}
	msgHook([]string{"session-start"}, strings.NewReader(`{}`), &bytes.Buffer{}, &bytes.Buffer{}, inTerminal,
		func() (hookCaller, error) { return s2, nil })
	if strings.Contains(strings.Join(s2.methods(), ","), "registerInbox") {
		t.Error("registered an inbox Claude Code did not export")
	}
}

func TestMsgHook_UnknownEvent_PrintsUsage_ExitsZero(t *testing.T) {
	var errOut bytes.Buffer
	if code := msgHook([]string{"pre-compact"}, strings.NewReader(""), &bytes.Buffer{}, &errOut, inTerminal, nil); code != 0 {
		t.Fatal("exit must be 0")
	}
	if !strings.Contains(errOut.String(), "usage") {
		t.Errorf("stderr %q", errOut.String())
	}
}

func TestPluginHooks_DeliverMailOnEveryRound_AndAtStop(t *testing.T) {
	raw, err := agentPluginFS.ReadFile("agent-plugin/beagleterm/hooks/hooks.json")
	if err != nil {
		t.Skipf("plugin not embedded under that path: %v", err)
	}
	var h struct {
		Hooks map[string][]struct {
			Hooks []struct {
				Command string `json:"command"`
			} `json:"hooks"`
		} `json:"hooks"`
	}
	if err := json.Unmarshal(raw, &h); err != nil {
		t.Fatal(err)
	}
	want := map[string]string{
		"SessionStart": "bctl msg hook session-start", "UserPromptSubmit": "bctl msg hook user-prompt-submit",
		"PostToolUse": "bctl msg hook post-tool-use", "Stop": "bctl msg hook stop",
	}
	for event, cmd := range want {
		found := false
		for _, group := range h.Hooks[event] {
			for _, hk := range group.Hooks {
				found = found || hk.Command == cmd
			}
		}
		if !found {
			t.Errorf("%s hook %q missing", event, cmd)
		}
	}
	// The activity Stop hook stays.
	if !strings.Contains(string(raw), "bctl activity hook stop") {
		t.Error("the activity Stop hook was dropped")
	}
}

// The line tools read stays "<id> queued <address>"; that it waits for a host is said beside it, and in msg status.
func TestDeliver_ToAHostThatIsAway_IsQueued_AndSaysItWaits(t *testing.T) {
	s := &bridgeCaller{replies: map[string]string{
		"msg.send":   `{"messageId":"d-1","results":[{"address":"far/%2","delivered":false,"queued":true,"mode":"mailbox","reason":"host-away","status":"queued","note":"not delivered yet"}]}`,
		"msg.status": `{"messages":[{"messageId":"d-1","state":"uncertain","note":"may or may not have arrived"}]}`,
	}}
	var out, errOut bytes.Buffer
	code, _ := runMsgBridge(s, "deliver", []string{"--to", "far/%2", "--", "x"}, false, noStdin, &out, &errOut)
	if code != 0 || out.String() != "d-1 queued far/%2\n" || !strings.Contains(errOut.String(), "not delivered yet") {
		t.Fatalf("code %d out %q err %q", code, out.String(), errOut.String())
	}
	out.Reset()
	runMsgBridge(s, "status", []string{"d-1"}, false, noStdin, &out, &errOut)
	if out.String() != "d-1 uncertain: may or may not have arrived\n" {
		t.Fatalf("out %q", out.String())
	}
}
