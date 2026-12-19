package main

import (
	"encoding/json"
	"strings"
	"testing"
)

func TestMCP_PowershellExec_ReturnsTheObjectsAsJSON(t *testing.T) {
	var seen map[string]any
	sock := serveMany(t, func(req map[string]any) []string {
		id, _ := json.Marshal(req["id"])
		if req["method"] == "auth" {
			return []string{`{"jsonrpc":"2.0","id":` + string(id) + `,"result":{"authenticated":true}}`}
		}
		seen = req
		return []string{`{"jsonrpc":"2.0","id":` + string(id) + `,"result":{"success":true,"objects":[{"Name":"pwsh","Id":4}]}}`}
	})
	t.Setenv("BEAGLE_CONTROL_SOCKET", sock)
	t.Setenv("BEAGLE_CONTROL_KEY", "k")

	got := runMCP(t, sock,
		`{"jsonrpc":"2.0","id":1,"method":"tools/call","params":{"name":"powershell_exec","arguments":{"command":"Get-Process pwsh","session":"s1"}}}`)
	text, isErr := toolText(t, got["1"])
	if isErr || !strings.Contains(text, `"Name":"pwsh"`) {
		t.Fatalf("want the object back as JSON, got %q (isError=%v)", text, isErr)
	}
	p := seen["params"].(map[string]any)
	if seen["method"] != "exec" || p["command"] != "Get-Process pwsh" || p["sessionId"] != "s1" {
		t.Fatalf("sent %v", seen)
	}
}

func TestMCP_GuiToolsAreListed(t *testing.T) {
	names := map[string]bool{}
	for _, tl := range mcpTools() {
		names[tl.Name] = true
	}
	for _, n := range []string{"powershell_exec", "powershell_var", "widget_get", "gui_status"} {
		if !names[n] {
			t.Errorf("%s missing", n)
		}
	}
}
