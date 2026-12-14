package main

import (
	"encoding/json"
	"io"
	"strings"
	"testing"
)

// Every verb that is dispatched, with every target flag: blank and missing values are refused, and the
// message names the flag. The verbs come from the dispatch table, so a new one is covered by being added.
func TestATargetFlagWithNoValueIsRefusedByEveryVerb(t *testing.T) {
	for _, c := range commands {
		if c.name == "http" || c.name == "askpass" || c.name == "turn" {
			continue
		}
		for flag := range targetFlags {
			if (c.name == "exec" || c.name == "var" || c.name == "send") && flag != "--session" {
				continue
			}
			for _, args := range [][]string{
				{"x", flag, ""}, {"x", flag, "  "}, {"x", flag, "\t\n"}, {"x", flag + "="}, {"x", flag + "= "}, {"x", flag},
				{"x", flag, "--", "rm", "-rf", "build"}, {"x", flag, "--json"}, {"x", flag, "", "--", "rm"},
			} {
				if err := checkTargetFlags(c.name, args); err == nil || !strings.Contains(err.Error(), flag) {
					t.Errorf("%s %q: %v", c.name, args, err)
				}
			}
			if err := checkTargetFlags(c.name, []string{"x", flag, "box", "--json"}); err != nil {
				t.Errorf("%s %s box: %v", c.name, flag, err)
			}
		}
	}
}

func TestWhatIsNotATargetIsLeftAlone(t *testing.T) {
	for _, c := range []struct {
		verb string
		args []string
	}{
		{"op", []string{"start", "--", "tool", "--host", ""}},      // another program's arguments
		{"exec", []string{"docker", "run", "--host", ""}},          // PowerShell text
		{"desktop", []string{"focus", "--process", "--json"}},      // there it takes no value
		{"notice", []string{"post", "--title", "", "--body", "x"}}, // not a target
		{"op", []string{"list"}},
	} {
		if err := checkTargetFlags(c.verb, c.args); err != nil {
			t.Errorf("%s %q: %v", c.verb, c.args, err)
		}
	}
	if checkTargetFlags("shutdown", []string{"cancel", "--id", ""}) == nil {
		t.Error(`shutdown cancel --id "" cancels whatever is pending`)
	}
}

func TestHTTPChecksItsOwnTargets(t *testing.T) {
	for _, args := range [][]string{{"--host", "", "https://example.com"}, {"--host=", "https://example.com"}, {"--desktop", " ", "https://example.com"}} {
		if _, err := parseHTTPCLI(args); err == nil || !strings.Contains(err.Error(), "--") {
			t.Errorf("%q: %v", args, err)
		}
	}
	if _, err := parseHTTPCLI([]string{"https://example.com", "-H", ""}); err != nil {
		t.Errorf("curl's own arguments: %v", err)
	}
}

// An agent that passes host: "" must not act on this computer: nothing may be dialled.
func TestEveryMCPToolRefusesABlankTarget(t *testing.T) {
	dialled := 0
	s := newMCPServer(func(string) (*Client, error) { dialled++; return nil, io.EOF }, io.Discard)
	if len(s.index) == 0 {
		t.Fatal("no tools")
	}
	for name := range s.index {
		for _, arg := range targetArguments {
			for _, blank := range []any{"", "  "} {
				params, _ := json.Marshal(map[string]any{"name": name, "arguments": map[string]any{arg: blank}})
				r := s.callTool(params)
				text, _ := json.Marshal(r)
				if r["isError"] != true || !strings.Contains(string(text), arg+" was given without a value") {
					t.Errorf("%s %s=%q: %s", name, arg, blank, text)
				}
			}
		}
		params, _ := json.Marshal(map[string]any{"name": name, "arguments": map[string]any{"host": 7}})
		if r := s.callTool(params); r["isError"] != true {
			t.Errorf("%s host=7 was accepted", name)
		}
	}
	if dialled != 0 {
		t.Errorf("a refused call reached a session server %d times", dialled)
	}
}

func TestANullHostIsTheSameAsNone(t *testing.T) {
	if err := checkTargetArguments("terminal_list", map[string]any{"host": nil}); err != nil {
		t.Error(err)
	}
	if checkTargetArguments("shutdown_cancel", map[string]any{"id": ""}) == nil {
		t.Error("a blank id cancels whatever is pending")
	}
}
