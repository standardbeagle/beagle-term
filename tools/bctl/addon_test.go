package main

import (
	"bytes"
	"encoding/json"
	"strings"
	"testing"
)

type fakeAddonCaller struct {
	method string
	params map[string]any
	reply  string
	err    error
}

func (f *fakeAddonCaller) Call(method string, params any) (json.RawMessage, error) {
	f.method = method
	f.params, _ = params.(map[string]any)
	if f.err != nil {
		return nil, f.err
	}
	return json.RawMessage(f.reply), nil
}

func TestAddonAddParsesFlagsAndKeepsTheCommandWhole(t *testing.T) {
	p, err := parseAddonAdd([]string{"ai-usage", "--cores", "0.1", "--mem", "256", "--on", "hub", "--off", "--replace",
		"--", "~/.local/bin/ai-usage", "--status", "--json", "--host", "x"})
	if err != nil {
		t.Fatal(err)
	}
	if p["name"] != "ai-usage" || p["command"] != "~/.local/bin/ai-usage" || p["host"] != "hub" {
		t.Fatalf("got %v", p)
	}
	// Everything after -- is the add-on's own, flags included.
	if got := strings.Join(p["args"].([]string), " "); got != "--status --json --host x" {
		t.Fatalf("args = %q", got)
	}
	if p["cores"] != 0.1 || p["mem"] != 256 || p["enabled"] != false || p["replace"] != true {
		t.Fatalf("flags = %v", p)
	}
	if _, set := p["service"]; set {
		t.Fatal("service is the daemon's default; only --direct sends it")
	}
	p, _ = parseAddonAdd([]string{"w", "--direct", "--", "watcher"})
	if p["service"] != false {
		t.Fatalf("--direct = %v", p)
	}
}

func TestAddonAddNamesSecretsAndSaysWhatItDoes(t *testing.T) {
	p, err := parseAddonAdd([]string{"feed", "--secret", "OPENAI_API_KEY", "--secret", "GH", "--about", "what is left", "--", "feed"})
	if err != nil {
		t.Fatal(err)
	}
	if got := strings.Join(p["secrets"].([]string), " "); got != "OPENAI_API_KEY GH" || p["about"] != "what is left" {
		t.Fatalf("got %v", p)
	}
	if !wantsCallerToken("addon.add") {
		t.Fatal("the daemon asks the user on the calling terminal, so addon.* must say which one it is")
	}
}

func TestAddonListAllPrintsEveryKindWithoutControlCharacters(t *testing.T) {
	c := &fakeAddonCaller{reply: `{"items":[{"kind":"program","name":"feed","on":true,"state":"crash-loop","reason":"it \u001b[2Jended","addedBy":"you, in Settings","command":"feed --status"},{"kind":"live","name":"build","state":"running"}],"problems":[]}`}
	var out, errOut bytes.Buffer
	if code := runAddon(c, "list", []string{"--all"}, false, &out, &errOut); code != 0 || c.method != "addon.hooked" {
		t.Fatalf("exit %d, %s, %s", code, c.method, errOut.String())
	}
	for _, want := range []string{"program  feed", "crash-loop", "you, in Settings", "live     build", "feed: it [2Jended"} {
		if !strings.Contains(out.String(), want) {
			t.Errorf("missing %q in:\n%s", want, out.String())
		}
	}
	if strings.Contains(out.String(), "\u001b") {
		t.Error("a control character reached the terminal")
	}
}

func TestAddonAddRefusesWhatItCannotSend(t *testing.T) {
	for _, args := range [][]string{
		{"--", "cmd"},                     // no name
		{"a", "b", "--", "cmd"},           // two names
		{"a"},                             // no command
		{"a", "--"},                       // empty command
		{"a", "--cores", "0", "--", "c"},  // no cores
		{"a", "--mem", "8", "--", "c"},    // too little memory
		{"a", "--mem", "8192", "--", "c"}, // more than a service booking takes
		{"a", "--cores", "8", "--", "c"},  // more than a service booking takes
		{"a", "--on", " ", "--", "c"},     // blank machine
		{"a", "--colour", "--", "c"},      // unknown flag
		{"a", "--mem"},                    // flag without value
	} {
		if _, err := parseAddonAdd(args); err == nil {
			t.Errorf("addon add %v was accepted", args)
		}
	}
}

func TestAddonCommandsCallTheDaemonByName(t *testing.T) {
	for sub, method := range map[string]string{"enable": "addon.enable", "disable": "addon.disable", "restart": "addon.restart", "rm": "addon.remove"} {
		f := &fakeAddonCaller{reply: `{"addon":{"name":"x","state":"running","enabled":true}}`}
		var out, errOut bytes.Buffer
		if code := runAddon(f, sub, []string{"x"}, false, &out, &errOut); code != 0 {
			t.Fatalf("%s: exit %d, %s", sub, code, errOut.String())
		}
		if f.method != method || f.params["name"] != "x" {
			t.Fatalf("%s called %s %v", sub, f.method, f.params)
		}
	}
	var out, errOut bytes.Buffer
	if code := runAddon(&fakeAddonCaller{}, "enable", nil, false, &out, &errOut); code != 1 {
		t.Fatal("enable without a name must fail")
	}
}

func TestAddonListPrintsStateAndLastError(t *testing.T) {
	f := &fakeAddonCaller{reply: `{"addons":[
		{"name":"ai-usage","command":"ai-usage --status","enabled":true,"state":"running","processId":"0123456789abcdef"},
		{"name":"broken","command":"nope","enabled":true,"state":"missing","lastError":"nope is not on this host"}],
		"problems":["line 9: unknown node 'adon'"],"path":"/x/addons.kdl"}`}
	var out, errOut bytes.Buffer
	if code := runAddon(f, "list", nil, false, &out, &errOut); code != 0 {
		t.Fatalf("exit %d: %s", code, errOut.String())
	}
	text := out.String()
	for _, want := range []string{"ai-usage", "running", "missing", "broken: last error: nope is not on this host", "problem: line 9"} {
		if !strings.Contains(text, want) {
			t.Errorf("list output lacks %q:\n%s", want, text)
		}
	}
	if !strings.Contains(formatAddons(nil, nil, "/x/addons.kdl"), "No add-ons on this host") {
		t.Error("an empty list says so")
	}
}

func TestAddonSaysWhenTheServerIsTooOld(t *testing.T) {
	f := &fakeAddonCaller{err: &RPCError{Code: -32601, Message: "Method not found"}}
	var out, errOut bytes.Buffer
	if code := runAddon(f, "list", nil, false, &out, &errOut); code != 1 || !strings.Contains(errOut.String(), "older than add-ons") {
		t.Fatalf("exit %d: %s", code, errOut.String())
	}
}
