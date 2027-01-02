package main

import (
	"bytes"
	"errors"
	"path/filepath"
	"strings"
	"testing"
)

func runProjectTest(t *testing.T, c *fakeCaller, asJSON bool, args ...string) (int, string, string) {
	t.Helper()
	var out, errOut bytes.Buffer
	wd := func() (string, error) { return filepath.FromSlash("/work/kw/src"), nil }
	code := runProject(c, args[0], args[1:], asJSON, wd, &out, &errOut)
	return code, out.String(), errOut.String()
}

const projectConfigTrusted = `{"path":"/work/kw/src","repoRoot":"/work/kw","trust":"untrusted","config":{
 "configDir":"/work/kw/.beagleterm","exists":true,
 "files":[{"name":"kw.kdl","bytes":120},{"name":"panels.kdl","bytes":40}],
 "hash":"3f2a9c0d11223344556677889900aabbccddeeff00112233445566778899aabb","trust":"untrusted","applies":false,
 "errors":[{"file":"panels.kdl","line":4,"message":"unknown section \"panle\"","text":"panels.kdl:4: unknown section \"panle\""}],
 "recognizers":[{"name":"kw","source":"project","file":"kw.kdl","line":3,"matches":["kw check|build|diff|verify"],
   "kind":"test","tool":"kw","parser":{"type":"exec","argv":["kw","beagle-check"]}}],
 "reserved":[{"section":"panel","name":"kw-model","file":"kw.kdl","line":10}]}}`

func TestProjectConfig_DefaultsToTheWorkingDirectoryAndPrintsTrustErrorsAndRecognizers(t *testing.T) {
	c := &fakeCaller{answers: map[string][]string{"project.config": {projectConfigTrusted}}}
	code, out, errOut := runProjectTest(t, c, false, "config")
	if code != 0 {
		t.Fatalf("exit %d: %s", code, errOut)
	}
	if len(c.calls) != 1 || c.calls[0].method != "project.config" {
		t.Fatalf("calls: %+v", c.calls)
	}
	if got := c.calls[0].params["path"]; got != absPath(filepath.FromSlash("/work/kw/src")) {
		t.Errorf("path = %v", got)
	}
	if _, ok := c.calls[0].params["askAgain"]; ok {
		t.Errorf("askAgain sent without --ask-again")
	}
	for _, want := range []string{
		"Repository  /work/kw",
		"2 files: kw.kdl, panels.kdl",
		"Hash        3f2a9c0d11223344\n",
		"untrusted - ignored until you press Trust",
		"panels.kdl:4: unknown section \"panle\"",
		"kw check|build|diff|verify",
		"exec kw beagle-check",
		"project:kw.kdl:3",
		"panel kw-model  kw.kdl:10",
	} {
		if !strings.Contains(out, want) {
			t.Errorf("output lacks %q:\n%s", want, out)
		}
	}
}

func TestProjectConfig_TellsArgumentsApartAndMakesHiddenTextVisible(t *testing.T) {
	reply := `{"path":"/work/kw","repoRoot":"/work/kw","trust":"untrusted","config":{"configDir":"/work/kw/.beagleterm","exists":true,
 "files":[{"name":"a\u200bb.kdl","bytes":1}],"hash":"3f2a","errors":[{"text":"a.kdl:1: \u001b[2Jx"}],
 "recognizers":[
  {"name":"one","matches":["kw"],"kind":"test","tool":"kw","parser":{"type":"exec","argv":["kw","a b",""]}},
  {"name":"two","matches":["kw"],"kind":"test","tool":"kw","parser":{"type":"exec","argv":["kw","a","b"]}},
  {"name":"three","matches":["kw"],"kind":"test","tool":"kw","parser":{"type":"exec","argv":["kw","x\u202ey\tz\u00a0\u3164"]}},
  {"name":"four","matches":["dotnet test"],"kind":"test","tool":"kw","parser":{"type":"json-lines","fields":{"test":"t","message":"m"}}},
  {"name":"five","matches":["kw"],"kind":"test","tool":"kw","parser":{"type":"exec","argv":["cp","\u05d0","\u05d1"]}}],
 "dock":[{"match":"kw serve","kind":"server","view":"mini","file":"a.kdl","line":4}]}}`
	c := &fakeCaller{answers: map[string][]string{"project.config": {reply, reply}}}
	_, out, _ := runProjectTest(t, c, false, "config")
	for _, want := range []string{"exec kw 'a b' ''", "exec kw a b", "json-lines message=m test=t", "exec cp '\u05d0\u200e' '\u05d1\u200e'", "  kw serve  server mini  a.kdl:4\n", "exec kw 'x⟨U+202E⟩y⟨U+0009⟩z⟨U+00A0⟩⟨U+3164⟩'", "a⟨U+200B⟩b.kdl", "a.kdl:1: ⟨U+001B⟩[2Jx"} {
		if !strings.Contains(out, want) {
			t.Errorf("output lacks %q:\n%s", want, out)
		}
	}
	if _, out, _ = runProjectTest(t, c, true, "config"); strings.TrimSpace(out) != reply {
		t.Errorf("--json is not the reply as it came:\n%s", out)
	}
}

func TestProjectConfig_RepoFlagAskAgainAndJSON(t *testing.T) {
	c := &fakeCaller{answers: map[string][]string{"project.config": {projectConfigTrusted}}}
	code, out, _ := runProjectTest(t, c, true, "config", "--repo", "/elsewhere/repo", "--ask-again")
	if code != 0 {
		t.Fatalf("exit %d", code)
	}
	p := c.calls[0].params
	if p["path"] != absPath("/elsewhere/repo") || p["askAgain"] != true {
		t.Errorf("params = %v", p)
	}
	if !strings.HasPrefix(out, `{"path"`) {
		t.Errorf("--json prints the daemon's reply as is, got %q", out)
	}
}

func TestProjectConfig_NoRepositoryNoConfigAndRefusals(t *testing.T) {
	c := &fakeCaller{answers: map[string][]string{"project.config": {
		`{"path":"/work/x","repoRoot":null,"trust":"none","reason":"no-repo"}`,
		`{"path":"/work/kw","repoRoot":"/work/kw","trust":"none","config":{"configDir":"/work/kw/.beagleterm","exists":false,"files":[],"errors":[],"recognizers":[],"reserved":[]}}`,
		`ERR:An absolute path in the repository is required|{"reason":"bad-request"}`,
	}}}
	_, out, _ := runProjectTest(t, c, false, "config")
	if !strings.Contains(out, "is not in a git repository") {
		t.Errorf("no-repo: %q", out)
	}
	_, out, _ = runProjectTest(t, c, false, "config")
	if !strings.Contains(out, "Config      none") {
		t.Errorf("no config: %q", out)
	}
	code, _, errOut := runProjectTest(t, c, false, "config")
	if code != 1 || !strings.Contains(errOut, "absolute path") {
		t.Errorf("refusal: %d %q", code, errOut)
	}
	code, _, errOut = runProjectTest(t, c, false, "config", "stray")
	if code != 1 || !strings.Contains(errOut, "unexpected") {
		t.Errorf("stray arg: %d %q", code, errOut)
	}
	code, _, errOut = runProjectTest(t, c, false, "trust")
	if code != 1 || !strings.Contains(errOut, "unknown project subcommand") {
		t.Errorf("no trust verb (trusting is the window's): %d %q", code, errOut)
	}
}

func TestProjectConfig_NoWorkingDirectoryFails(t *testing.T) {
	var out, errOut bytes.Buffer
	code := runProject(&fakeCaller{}, "config", nil, false, func() (string, error) { return "", errors.New("gone") }, &out, &errOut)
	if code != 1 || !strings.Contains(errOut.String(), "no current directory") {
		t.Errorf("%d %q", code, errOut.String())
	}
}

func TestProjectConfig_PrintsTheUsersConfigAndTheOrderRecognizersApplyIn(t *testing.T) {
	reply := `{"path":"/work/kw","repoRoot":"/work/kw","trust":"trusted",
 "config":{"configDir":"/work/kw/.beagleterm","exists":true,"files":[{"name":"kw.kdl","bytes":90}],"hash":"ab","trust":"trusted","applies":true,
   "errors":[],"recognizers":[],"reserved":[]},
 "user":{"configDir":"/home/me/.beagleterm/config","exists":true,"files":[{"name":"tools.kdl","bytes":60}],"trust":"user","applies":true,
   "errors":[{"text":"tools.kdl:9: unknown entry \"shel\" in recognizer \"x\""}],"recognizers":[],"reserved":[]},
 "effective":[
   {"name":"kw","source":"project","file":"kw.kdl","line":1,"matches":["kw check"],"kind":"test","tool":"kw","parser":{"type":"exec","argv":["kw","beagle-check"]}},
   {"name":"mk","source":"user","file":"tools.kdl","line":2,"matches":["make * check"],"kind":"build","tool":"mk","parser":{"type":"builtin","families":["generic"]}}]}`
	c := &fakeCaller{answers: map[string][]string{"project.config": {reply}}}
	code, out, errOut := runProjectTest(t, c, false, "config")
	if code != 0 {
		t.Fatalf("exit %d: %s", code, errOut)
	}
	for _, want := range []string{
		"User config /home/me/.beagleterm/config (1 files: tools.kdl)",
		"tools.kdl:9: unknown entry",
		"Recognizers in effect (first match wins",
		"project:kw.kdl:1",
		"user:tools.kdl:2",
	} {
		if !strings.Contains(out, want) {
			t.Errorf("output lacks %q:\n%s", want, out)
		}
	}
	if strings.Index(out, "project:kw.kdl:1") > strings.Index(out, "user:tools.kdl:2") {
		t.Errorf("project recognizers print before the user's:\n%s", out)
	}
}

func TestProjectConfig_PrintsEachMatchLinesOwnKind(t *testing.T) {
	reply := `{"path":"/work/kw","repoRoot":"/work/kw","trust":"trusted",
 "config":{"configDir":"/work/kw/.beagleterm","exists":true,"files":[{"name":"kw.kdl","bytes":90}],"hash":"ab","trust":"trusted","applies":true,
   "errors":[],"recognizers":[],"reserved":[]},
 "effective":[
   {"name":"kw","source":"project","file":"kw.kdl","line":1,"matches":["kw build","kw verify","kw check|diff"],
    "matchKinds":["build","test","lint"],"kind":null,"tool":"kw","parser":{"type":"exec","argv":["kw","beagle-check"]}},
   {"name":"mk","source":"user","file":"tools.kdl","line":2,"matches":["make build","make check"],
    "matchKinds":["build","test"],"kind":"test","tool":"mk","parser":{"type":"builtin","families":["generic"]}}]}`
	c := &fakeCaller{answers: map[string][]string{"project.config": {reply}}}
	code, out, errOut := runProjectTest(t, c, false, "config")
	if code != 0 {
		t.Fatalf("exit %d: %s", code, errOut)
	}
	for _, want := range []string{
		"kw build (build) | kw verify (test) | kw check|diff (lint)",
		"per match",
		// A line that takes the recognizer's kind is not annotated; one that overrides it is.
		"make build (build) | make check  ",
	} {
		if !strings.Contains(out, want) {
			t.Errorf("output lacks %q:\n%s", want, out)
		}
	}
}
