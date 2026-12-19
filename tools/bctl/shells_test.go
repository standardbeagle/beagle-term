package main

import (
	"encoding/json"
	"strings"
	"testing"
)

func shellText(t *testing.T, raw string) string {
	t.Helper()
	var l shellListing
	if err := json.Unmarshal([]byte(raw), &l); err != nil {
		t.Fatal(err)
	}
	var out strings.Builder
	printShells(&out, l)
	return out.String()
}

func TestShellsSaysWhatCanBeOpenedAndWhyNot(t *testing.T) {
	got := shellText(t, `{"windows":{"computer":"DEVBOX","shells":[
		{"command":"windows:pwsh","title":"PowerShell 7 (Windows · DEVBOX)","available":true},
		{"command":"windows:ps-bash","title":"b","available":false,"message":"Not installed.","fix":"Install it."}]}}`)
	for _, want := range []string{"windows:pwsh", "PowerShell 7 (Windows · DEVBOX)", "yes", "no: Not installed. Install it."} {
		if !strings.Contains(got, want) {
			t.Fatalf("%q missing from:\n%s", want, got)
		}
	}
	if got := shellText(t, `{"windows":{"message":"Started as administrator.","fix":"Restart it.","shells":[{"command":"windows:pwsh"}]}}`); got != "Started as administrator. Restart it.\n" {
		t.Fatalf("a shared reason: %q", got)
	}
	if got := shellText(t, `{}`); !strings.Contains(got, "not a WSL distro") {
		t.Fatalf("no Windows side: %q", got)
	}
}

func TestMCPShellsList(t *testing.T) {
	sock := serveMany(t, func(req map[string]any) []string {
		if req["method"] == "shell.list" {
			return reply(req, `{"windows":{"computer":"DEVBOX","shells":[]}}`)
		}
		return reply(req, `{}`)
	})
	r := runMCP(t, sock, call(1, "shells_list", `{}`))
	if text, isErr := toolText(t, r["1"]); isErr || !strings.Contains(text, "DEVBOX") {
		t.Fatalf("shells_list: %q %v", text, isErr)
	}
}
