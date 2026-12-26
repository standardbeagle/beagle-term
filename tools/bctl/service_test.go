package main

import (
	"bytes"
	"os"
	"strings"
	"testing"
)

func TestServiceAddParsesFlagsAndKeepsTheCommandWhole(t *testing.T) {
	p, err := parseServiceAdd([]string{"lane", "--restart=on-failure", "--cwd", "work", "--secret", "A", "--secret=B", "--cores", "1",
		"--mem", "512", "--outside", "--replace", "--off", "--direct", "--", "agent", "--restart", "never", "--json"})
	if err != nil {
		t.Fatal(err)
	}
	if p["name"] != "lane" || p["command"] != "agent" || p["restart"] != "on-failure" || p["cwd"] != "work" || p["supervisedBy"] != "outside" {
		t.Fatalf("got %v", p)
	}
	if got := strings.Join(p["args"].([]string), " "); got != "--restart never --json" {
		t.Fatalf("args = %q", got)
	}
	if got := strings.Join(p["secrets"].([]string), " "); got != "A B" || p["booking"] != false || p["enabled"] != false || p["replace"] != true {
		t.Fatalf("got %v", p)
	}
	if !wantsCallerToken("service.add") {
		t.Fatal("the daemon asks the user on the calling terminal, so service.* must say which one it is")
	}
}

func TestServiceAddRefusesWhatItCannotSend(t *testing.T) {
	for _, args := range [][]string{
		{"--", "cmd"}, {"a", "b", "--", "cmd"}, {"a"}, {"a", "--"},
		{"a", "--restart", "sometimes", "--", "c"}, {"a", "--restart", "--", "c"}, {"a", "--cwd=", "--", "c"},
		{"a", "--cores", "NaN", "--", "c"}, {"a", "--mem", "8", "--", "c"}, {"a", "--colour", "--", "c"}, {"a", "--colour=red", "--", "c"},
	} {
		if p, err := parseServiceAdd(args); err == nil {
			t.Errorf("service add %v was accepted: %v", args, p)
		}
	}
}

func TestServiceRunsInThisFolderHereAndInItsOwnElsewhere(t *testing.T) {
	here, err := os.Getwd()
	if err != nil {
		t.Fatal(err)
	}
	for _, c := range []struct{ cwd, host, want string }{
		{"", "", here}, {"~/work", "", "~/work"}, {"", "ssh://dev@box", ""}, {"/srv/x", "ssh://dev@box", "/srv/x"},
	} {
		p := map[string]any{}
		if c.cwd != "" {
			p["cwd"] = c.cwd
		}
		if err := placeService(p, c.host); err != nil {
			t.Fatal(err)
		}
		if got, _ := p["cwd"].(string); got != c.want {
			t.Errorf("cwd %q on %q = %q, want %q", c.cwd, c.host, got, c.want)
		}
	}
}

func TestServiceCommandsCallTheDaemonByName(t *testing.T) {
	for sub, method := range map[string]string{"stop": "stop", "start": "start", "restart": "restart", "rm": "remove", "attach": "attach"} {
		f := &fakeAddonCaller{reply: `{"service":{"name":"x","state":"running"}}`}
		var out, errOut bytes.Buffer
		if code := runService(f, sub, []string{"x"}, "", false, &out, &errOut); code != 0 || f.method != "service."+method || f.params["name"] != "x" {
			t.Fatalf("%s: exit %d, called %s %v, %s", sub, code, f.method, f.params, errOut.String())
		}
	}
	f := &fakeAddonCaller{reply: `{}`}
	var out, errOut bytes.Buffer
	if runService(f, "attach", []string{"x", "%7"}, "", false, &out, &errOut); f.params["terminal"] != "%7" {
		t.Fatalf("attach sent %v", f.params)
	}
	for sub, args := range map[string][]string{"stop": nil, "attach": {}, "list": {"x"}, "nope": nil} {
		if code := runService(&fakeAddonCaller{}, sub, args, "", false, &out, &errOut); code != 1 {
			t.Errorf("%s %v: exit %d", sub, args, code)
		}
	}
}

func TestServiceListPrintsStateRuleAndLastErrorWithoutControlCharacters(t *testing.T) {
	f := &fakeAddonCaller{reply: `{"services":[
		{"name":"lane","command":"agent \u001b[2J","restart":"on-failure","supervisedBy":"beagleterm","state":"backoff","retryAt":"12:00","lastError":"exited with code 3"},
		{"name":"theirs","command":"agent","restart":"always","supervisedBy":"outside","state":"running","processId":"0123456789abcdef"}],
		"problems":["line 9: unknown node"]}`}
	var out, errOut bytes.Buffer
	if code := runService(f, "list", nil, "", false, &out, &errOut); code != 0 {
		t.Fatalf("exit %d: %s", code, errOut.String())
	}
	for _, want := range []string{"waiting to restart (at 12:00)", "on-failure", "outside", "lane: last error: exited with code 3", "problem: line 9"} {
		if !strings.Contains(out.String(), want) {
			t.Errorf("list lacks %q:\n%s", want, out.String())
		}
	}
	if strings.Contains(out.String(), "\u001b") {
		t.Error("a control character reached the terminal")
	}
	f = &fakeAddonCaller{err: &RPCError{Code: -32601, Message: "Method not found"}}
	if code := runService(f, "list", nil, "", false, &out, &errOut); code != 1 || !strings.Contains(errOut.String(), "older than services") {
		t.Fatalf("exit %d: %s", code, errOut.String())
	}
}

func TestOpStartDeclaresAServiceOnlyWithARestartRule(t *testing.T) {
	o, err := parseStartArgs([]string{"--service", "--restart", "on-failure", "--name", "lane", "--cwd", "/srv", "--secret", "K", "--", "agent", "--loop"})
	if err != nil {
		t.Fatal(err)
	}
	p := o.serviceParams()
	if p["name"] != "lane" || p["command"] != "agent" || p["restart"] != "on-failure" || p["cwd"] != "/srv" || p["args"].([]string)[0] != "--loop" {
		t.Fatalf("got %v", p)
	}
	for _, args := range [][]string{
		{"--restart", "always", "--name", "x", "--", "c"},                              // not a service
		{"--service", "--restart", "always", "--", "c"},                                // no name
		{"--service", "--restart", "sometimes", "--name", "x", "--", "c"},              // no such rule
		{"--service", "--restart", "always", "--name", "x", "--wait", "--", "c"},       // it never ends
		{"--service", "--restart", "always", "--name", "x", "--tag", "t:1", "--", "c"}, // would be dropped
		{"--service", "--restart", "always", "--template", "reviewer", "do it"},
	} {
		if _, err := parseStartArgs(args); err == nil {
			t.Errorf("op start %v was accepted", args)
		}
	}
}

func TestServiceToolsSendWhatTheyWereGiven(t *testing.T) {
	seen := make(chan map[string]any, 8)
	sock := serveMany(t, func(req map[string]any) []string {
		if m, _ := req["method"].(string); strings.HasPrefix(m, "service.") {
			seen <- req
		}
		return reply(req, `{"service":{"name":"lane","state":"running"}}`)
	})
	r := runMCP(t, sock,
		call(1, "service_add", `{"name":"lane","command":["agent","--loop"],"cwd":"/srv","restart":"never","outside":true}`),
		call(2, "service_control", `{"name":"lane","action":"stop"}`),
		call(3, "service_control", `{"name":"lane","action":"explode"}`),
		call(4, "service_control", `{"name":"lane","action":"stop","terminal":"%7"}`),
		call(5, "service_add", `{"name":"lane","command":["agent"],"restart":"sometimes"}`))
	for id, wantErr := range map[string]bool{"1": false, "2": false, "3": true, "4": true, "5": true} {
		if text, isErr := toolText(t, r[id]); isErr != wantErr {
			t.Errorf("call %s: %q", id, text)
		}
	}
	close(seen)
	got := map[string]map[string]any{}
	for req := range seen {
		got[req["method"].(string)] = req["params"].(map[string]any)
	}
	add := got["service.add"]
	if len(got) != 2 || add["command"] != "agent" || add["cwd"] != "/srv" || add["restart"] != "never" || add["supervisedBy"] != "outside" || got["service.stop"]["name"] != "lane" {
		t.Fatalf("sent %v", got)
	}
}
