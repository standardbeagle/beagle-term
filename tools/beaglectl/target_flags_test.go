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
	if err := checkTargetArguments(map[string]any{"host": nil}); err != nil {
		t.Error(err)
	}
	if checkTargetArguments(map[string]any{"id": ""}) == nil {
		t.Error("a blank id cancels whatever is pending")
	}
}

// A blank word where a subcommand names its target, in every place one can stand.
func TestABlankTargetWordIsRefusedByEveryVerb(t *testing.T) {
	for verb, subs := range targetWords {
		if findCommand(verb) == nil {
			t.Errorf("%s is not a verb", verb)
		}
		for sub, n := range subs {
			var head []string
			if sub != "" {
				head = []string{sub}
			}
			for at := 0; at < n; at++ {
				for _, blank := range []string{"", " ", "\t\n"} {
					for _, before := range [][]string{nil, {"--json"}, {"--host", "box"}, {"--host=box"}} {
						args := append([]string{}, head...)
						for i := 0; i < at; i++ {
							args = append(args, "named")
						}
						args = append(append(args, before...), blank, "more")
						if checkTargetFlags(verb, args) == nil {
							t.Errorf("%s %q was accepted", verb, args)
						}
					}
				}
			}
			named := append(append([]string{}, head...), "one", "two", "")
			if err := checkTargetFlags(verb, named); err != nil {
				t.Errorf("%s %q: %v", verb, named, err)
			}
		}
	}
}

func TestBlankTargetsThatActedOnSomethingElse(t *testing.T) {
	for _, args := range [][]string{
		{"term", "split", "", "--off"}, {"term", "split", "--off", ""}, {"backlog", "clear", "--project", ""},
		{"backlog", "pause", "--project="}, {"browser", "type", "hi", "--panel", ""}, {"browser", "watch", "--panel", ""},
		{"interview", "close", "--id", ""}, {"surface", "close", "x", "--owner", ""}, {"activity", "status", "clear", "--id", ""},
		{"fleet", "release", ""}, {"op", "start", "--report-to", "", "--", "make"},
	} {
		if checkTargetFlags(args[0], args[1:]) == nil {
			t.Errorf("%q was accepted", args)
		}
	}
	for _, args := range [][]string{
		{"hooks", "install", "--project"}, {"open", "--panel", "https://example.com"}, {"fleet", "release"},
		{"term", "split", "--off"}, {"term", "send", "p1", ""}, {"term", "send", "p1", "--", ""}, {"msg", "ack", "--all"},
		{"msg", "send", "--thread", "", "bob", "hi"}, {"browser", "type", ""}, {"backlog", "clear"},
		{"activity", "status", "working", "--id", ""}, // the terminal's own record, as with no --id
	} {
		if err := checkTargetFlags(args[0], args[1:]); err != nil {
			t.Errorf("%q: %v", args, err)
		}
	}
}

func TestEveryMCPToolRefusesABlankID(t *testing.T) {
	dialled := 0
	s := newMCPServer(func(string) (*Client, error) { dialled++; return nil, io.EOF }, io.Discard)
	call := func(name string, args map[string]any) (bool, string) {
		params, _ := json.Marshal(map[string]any{"name": name, "arguments": args})
		r := s.callTool(params)
		text, _ := json.Marshal(r)
		return r["isError"] == true, string(text)
	}
	for name := range s.index {
		for _, arg := range targetIDs {
			for _, bad := range []any{"", "  ", 7} {
				if refused, text := call(name, map[string]any{arg: bad}); !refused || !strings.Contains(text, arg+" ") {
					t.Errorf("%s %s=%v: %s", name, arg, bad, text)
				}
			}
		}
	}
	for _, c := range []struct {
		domain, cmd, field string
		args               map[string]any
	}{
		{"browser", "press", "panel", map[string]any{"key": "Enter"}}, {"browser", "close", "panelId", map[string]any{}},
		{"browser", "watch", "panel", map[string]any{}}, {"chat", "open", "desktop", map[string]any{"kind": "claude"}},
		{"chat", "close", "id", map[string]any{}}, {"panel", "open", "repo", map[string]any{"kind": "gitStatus"}},
	} {
		c.args[c.field] = " "
		if refused, text := call("ui", map[string]any{"domain": c.domain, "cmd": c.cmd, "args": c.args}); !refused ||
			!strings.Contains(text, c.field+" was given without a value") {
			t.Errorf("ui %s %s with a blank %s: %s", c.domain, c.cmd, c.field, text)
		}
	}
	if dialled != 0 {
		t.Errorf("a refused call reached a session server %d times", dialled)
	}
}

// tmux reads a blank -t as the current pane; for a command that ends or types, that is a pane nobody named.
func TestTmuxRefusesABlankTargetOnlyWhereItEndsOrTypes(t *testing.T) {
	for _, args := range [][]string{
		{"kill-pane", "-t", ""}, {"kill-pane", "-a", "-t", " "}, {"killp", "-t"}, {"respawn-pane", "-k", "-t", ""},
		{"send-keys", "-t", "", "ls", "Enter"},
	} {
		d := newFakeDaemon()
		code, _, _, errOut := runTmux(t, d, args...)
		if code == 0 || !strings.Contains(errOut, "can't find pane: ") {
			t.Errorf("%q: exit %d, %q", args, code, errOut)
		}
		for _, m := range []string{"pane.kill", "pane.respawn", "process.input"} {
			if d.last(m) != nil {
				t.Errorf("%q called %s", args, m)
			}
		}
	}
	if code, _, _, errOut := runTmux(t, newFakeDaemon(), "display-message", "-p", "-t", "", "#{pane_id}"); code != 0 {
		t.Errorf("reading with a blank -t: %s", errOut)
	}
}
