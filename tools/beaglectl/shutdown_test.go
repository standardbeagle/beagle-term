package main

import (
	"bytes"
	"strings"
	"testing"
)

const pendingReply = `{"ok":true,"alreadyPending":false,"pending":true,"plan":{"id":"sd-1-abc","action":"replace","reason":"replaced by a newer build",
	"requestedBy":"window","state":"pending","remainingMs":23400,"graceSeconds":30,"whenIdle":false,"working":1,
	"terminals":[{"processId":"p1","paneId":"%1","name":"claude","state":"working"},{"processId":"p2","paneId":null,"name":"bash","state":"idle"}]}}`

func runSD(c caller, sub string, args ...string) (int, string, string) {
	var out, errOut bytes.Buffer
	code := runShutdown(c, sub, args, false, &out, &errOut)
	return code, out.String(), errOut.String()
}

func TestShutdownStatus_PrintsThePlanAndItsTerminals(t *testing.T) {
	c := &scriptedCaller{results: map[string]string{"server.shutdownStatus": pendingReply}}
	code, out, _ := runSD(c, "status")
	if code != 0 || !strings.Contains(out, "pending replacement of this session server: replaced by a newer build (sd-1-abc; 24s left") {
		t.Fatalf("code %d out %q", code, out)
	}
	if !strings.Contains(out, "working") || !strings.Contains(out, "claude") || !strings.Contains(out, "%1") || !strings.Contains(out, "idle") {
		t.Fatalf("the terminals are listed by state: %q", out)
	}
	if c.calls[0].Method != "server.shutdownStatus" {
		t.Fatalf("%v", c.calls)
	}
}

func TestShutdownStatus_SaysSoWhenNothingIsPending(t *testing.T) {
	c := &scriptedCaller{results: map[string]string{"server.shutdownStatus": `{"pending":false,"proceeding":false,"plan":null}`}}
	code, out, _ := runSD(c, "status")
	if code != 0 || strings.TrimSpace(out) != "no shutdown pending" {
		t.Fatalf("code %d out %q", code, out)
	}
}

func TestShutdownAnnounce_SendsTheFlagsAsTheDaemonReadsThem(t *testing.T) {
	c := &scriptedCaller{results: map[string]string{"server.announceShutdown": pendingReply}}
	code, _, _ := runSD(c, "announce", "--reason", "rebuilding", "--grace", "45", "--when-idle", "--replace")
	if code != 0 {
		t.Fatalf("code %d", code)
	}
	p := c.calls[0].Params
	if c.calls[0].Method != "server.announceShutdown" || p["action"] != "replace" || p["reason"] != "rebuilding" ||
		p["graceSeconds"] != float64(45) || p["whenIdle"] != true {
		t.Fatalf("%v", c.calls[0])
	}
	if _, ok := p["immediately"]; ok {
		t.Fatalf("immediately was not asked for: %v", p)
	}
}

func TestShutdownAnnounce_DefaultsToAStopAndRejectsABadGrace(t *testing.T) {
	c := &scriptedCaller{results: map[string]string{"server.announceShutdown": pendingReply}}
	runSD(c, "announce", "--immediately")
	if p := c.calls[0].Params; p["action"] != "stop" || p["immediately"] != true {
		t.Fatalf("%v", p)
	}
	if code, _, errOut := runSD(c, "announce", "--grace", "soon"); code != 1 || !strings.Contains(errOut, "--grace") {
		t.Fatalf("code %d %q", code, errOut)
	}
	if len(c.calls) != 1 {
		t.Fatalf("a bad flag must send nothing: %v", c.calls)
	}
}

func TestShutdownCancel_ReportsWhatHappened(t *testing.T) {
	c := &scriptedCaller{results: map[string]string{"server.cancelShutdown": `{"cancelled":true,"reason":null,"id":"sd-1-abc"}`}}
	code, out, _ := runSD(c, "cancel", "--id", "sd-1-abc")
	if code != 0 || !strings.Contains(out, "cancelled sd-1-abc") || c.calls[0].Params["id"] != "sd-1-abc" {
		t.Fatalf("code %d out %q %v", code, out, c.calls)
	}
	c = &scriptedCaller{results: map[string]string{"server.cancelShutdown": `{"cancelled":false,"reason":"proceeding","id":"sd-1-abc"}`}}
	code, out, _ = runSD(c, "cancel")
	if code != 1 || !strings.Contains(out, "already proceeding") {
		t.Fatalf("code %d out %q", code, out)
	}
}

func TestShutdown_ATerminalsRefusalIsExplained_AndAnOldDaemonIsNamed(t *testing.T) {
	c := &scriptedCaller{errs: map[string]error{"server.announceShutdown": &RPCError{Code: -32602, Message: "A terminal cannot start or cancel a shutdown",
		Data: []byte(`{"reason":"terminal-refused"}`)}}}
	code, _, errOut := runSD(c, "announce")
	if code != 1 || !strings.Contains(errOut, "not one of this host's terminals") {
		t.Fatalf("code %d %q", code, errOut)
	}
	old := &scriptedCaller{}
	if code, _, errOut := runSD(old, "status"); code != 1 || !strings.Contains(errOut, "older than shutdown alerts") {
		t.Fatalf("code %d %q", code, errOut)
	}
}

// The daemon refuses a terminal by its token, so announce and cancel carry it; status is a read and does not need to.
func TestShutdown_AnnounceAndCancelCarryTheTerminalsToken(t *testing.T) {
	for _, m := range []string{"server.announceShutdown", "server.cancelShutdown"} {
		if !wantsCallerToken(m) {
			t.Errorf("%s does not carry the terminal's token, so the daemon could not tell an agent from the operator", m)
		}
	}
}

func TestShutdownMCP_ToolsAreListedAndStatusIsReadOnly(t *testing.T) {
	names := set(mcpToolNames())
	for _, n := range []string{"shutdown_status", "shutdown_announce", "shutdown_cancel"} {
		if !names[n] {
			t.Errorf("MCP tool %s is not listed", n)
		}
	}
	for _, tool := range shutdownMCPTools() {
		readOnlyTool := tool.Annotations != nil && tool.Annotations["readOnlyHint"] == true
		if (tool.Name == "shutdown_status") != readOnlyTool {
			t.Errorf("%s: only status is read-only (annotations %v)", tool.Name, tool.Annotations)
		}
	}
}

func TestShutdown_IsAVerbAndACapabilityFeature(t *testing.T) {
	if findCommand("shutdown") == nil {
		t.Fatal("beaglectl does not dispatch shutdown")
	}
	found := map[string]bool{}
	for _, f := range cliFeatures {
		found[f.name] = f.verb == "shutdown"
	}
	if !found["shutdown.status"] || !found["shutdown.announce"] {
		t.Fatalf("cliFeatures lack the shutdown features: %v", found)
	}
}
