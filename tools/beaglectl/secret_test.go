package main

import (
	"bytes"
	"encoding/json"
	"strings"
	"testing"
)

type fakeSecretDaemon struct {
	calls   []string
	params  []map[string]any
	replies map[string]string
}

func (f *fakeSecretDaemon) Call(method string, params any) (json.RawMessage, error) {
	f.calls = append(f.calls, method)
	p, _ := params.(map[string]any)
	f.params = append(f.params, p)
	return json.RawMessage(f.replies[method]), nil
}

const statusReply = `{"hasVault":false,"held":[{"name":"DEV_KEY","envName":"OPENAI_API_KEY","delivery":"on-request","expiresAt":"2026-11-26T00:00:00Z"}]}`

func TestSecretListNeverAsksForValues(t *testing.T) {
	d := &fakeSecretDaemon{replies: map[string]string{"secret.status": statusReply}}
	var out, errOut bytes.Buffer
	if code := runSecret(d, "list", nil, nil, &out, &errOut); code != 0 {
		t.Fatalf("exit %d: %s", code, errOut.String())
	}
	if strings.Join(d.calls, ",") != "secret.status" {
		t.Fatalf("calls = %v", d.calls)
	}
	if !strings.Contains(out.String(), "OPENAI_API_KEY") || !strings.Contains(out.String(), "on-request") {
		t.Fatalf("list output: %s", out.String())
	}
}

func TestSecretHasMatchesNameOrVariable(t *testing.T) {
	d := &fakeSecretDaemon{replies: map[string]string{"secret.status": statusReply}}
	var out, errOut bytes.Buffer
	for name, want := range map[string]int{"DEV_KEY": 0, "OPENAI_API_KEY": 0, "NOPE": 1} {
		if code := runSecret(d, "has", []string{name}, nil, &out, &errOut); code != want {
			t.Errorf("has %s = %d, want %d", name, code, want)
		}
	}
}

func TestSecretRunPutsValuesOnlyInTheChildsEnvironment(t *testing.T) {
	d := &fakeSecretDaemon{replies: map[string]string{
		"secret.resolve": `{"values":[{"name":"DEV_KEY","envName":"OPENAI_API_KEY","value":"canary-123456789"}],"missing":[]}`,
	}}
	var gotArgv []string
	var gotEnv map[string]string
	run := func(argv []string, env map[string]string) (int, error) {
		gotArgv, gotEnv = argv, env
		return 7, nil
	}
	var out, errOut bytes.Buffer
	code := runSecret(d, "run", []string{"DEV_KEY", "--", "python", "train.py", "--epochs", "3"}, run, &out, &errOut)
	if code != 7 {
		t.Fatalf("exit %d, want the child's 7 (%s)", code, errOut.String())
	}
	if strings.Join(gotArgv, " ") != "python train.py --epochs 3" {
		t.Fatalf("argv = %v", gotArgv)
	}
	if gotEnv["OPENAI_API_KEY"] != "canary-123456789" {
		t.Fatalf("env = %v", gotEnv)
	}
	if names := d.params[0]["names"].([]string); len(names) != 1 || names[0] != "DEV_KEY" {
		t.Fatalf("asked for %v", d.params[0])
	}
	if strings.Contains(out.String()+errOut.String(), "canary") {
		t.Fatal("a value was printed")
	}
}

func TestSecretRunRefusesWhenANamedSecretIsNotHeld(t *testing.T) {
	d := &fakeSecretDaemon{replies: map[string]string{"secret.resolve": `{"values":[],"missing":["NOPE"]}`}}
	ran := false
	run := func([]string, map[string]string) (int, error) { ran = true; return 0, nil }
	var out, errOut bytes.Buffer
	if code := runSecret(d, "run", []string{"NOPE", "--", "true"}, run, &out, &errOut); code != 2 || ran {
		t.Fatalf("exit %d ran=%v", code, ran)
	}
	if !strings.Contains(errOut.String(), "NOPE") {
		t.Fatalf("stderr: %s", errOut.String())
	}
	if code := runSecret(d, "run", []string{"NOPE", "--allow-missing", "--", "true"}, run, &out, &errOut); code != 0 || !ran {
		t.Fatalf("--allow-missing: exit %d ran=%v", code, ran)
	}
}

func TestSecretRunWithNoNamesAsksForEverything_AndNeedsACommand(t *testing.T) {
	d := &fakeSecretDaemon{replies: map[string]string{"secret.resolve": `{"values":[],"missing":[]}`}}
	run := func([]string, map[string]string) (int, error) { return 0, nil }
	var out, errOut bytes.Buffer
	if code := runSecret(d, "run", []string{"--", "env"}, run, &out, &errOut); code != 0 {
		t.Fatalf("exit %d", code)
	}
	if _, named := d.params[0]["names"]; named {
		t.Fatalf("asked for names %v", d.params[0])
	}
	if code := runSecret(d, "run", []string{"DEV_KEY"}, run, &out, &errOut); code != 1 {
		t.Fatalf("no command: exit %d", code)
	}
}

func TestMergeEnvReplacesRatherThanDuplicates(t *testing.T) {
	got := mergeEnv([]string{"PATH=/bin", "KEY=old"}, map[string]string{"KEY": "new"})
	if strings.Join(got, ";") != "PATH=/bin;KEY=new" {
		t.Fatalf("got %v", got)
	}
}

func TestGitHelperAnswersAHeldHostAndStaysSilentOtherwise(t *testing.T) {
	d := &fakeSecretDaemon{replies: map[string]string{
		"secret.resolve": `{"values":[{"name":"GITHUB_TOKEN","envName":"GITHUB_TOKEN","value":"ghp_canary123456"}],"missing":[]}`,
	}}
	in := func(text string) func() (string, error) { return func() (string, error) { return text, nil } }
	var out, errOut bytes.Buffer
	if code := runGitHelper(d, []string{"get"}, in("protocol=https\nhost=github.com\n"), false, &out, &errOut); code != 0 {
		t.Fatalf("exit %d: %s", code, errOut.String())
	}
	if out.String() != "username=x-access-token\npassword=ghp_canary123456\n" {
		t.Fatalf("answer %q", out.String())
	}
	out.Reset()
	runGitHelper(d, []string{"get"}, in("protocol=https\nhost=example.com\n"), false, &out, &errOut)
	if out.Len() != 0 {
		t.Fatalf("answered for a host with no secret: %q", out.String())
	}
	if code := runGitHelper(d, []string{"get"}, in("protocol=https\nhost=github.com\n"), true, &out, &errOut); code != 1 || out.Len() != 0 {
		t.Fatalf("printed to a terminal: exit %d %q", code, out.String())
	}
	if code := runGitHelper(d, []string{"store"}, in(""), false, &out, &errOut); code != 0 || out.Len() != 0 {
		t.Fatalf("store: exit %d %q", code, out.String())
	}
}

func TestAskpassModeOnlyWithoutABeaglectlCommand(t *testing.T) {
	env := func(k string) string {
		if k == askpassSecretVar {
			return "SUDO_PW"
		}
		return ""
	}
	if !askpassMode([]string{"beaglectl", "[sudo] password for beagle: "}, env) {
		t.Fatal("a prompt argument is askpass")
	}
	if askpassMode([]string{"beaglectl", "term", "list"}, env) {
		t.Fatal("a beaglectl command inside secret run --askpass is still that command")
	}
	if askpassMode([]string{"beaglectl", "Password:"}, func(string) string { return "" }) {
		t.Fatal("no askpass without the secret named")
	}
}

func TestSecretRunAskpassSetsThePromptersNotTheValue(t *testing.T) {
	d := &fakeSecretDaemon{replies: map[string]string{
		"secret.resolve": `{"values":[{"name":"SUDO_PW","envName":"SUDO_PW","value":"canary-pw-12345"}],"missing":[]}`,
	}}
	var gotEnv map[string]string
	run := func(_ []string, env map[string]string) (int, error) { gotEnv = env; return 0, nil }
	var out, errOut bytes.Buffer
	if code := runSecret(d, "run", []string{"--askpass", "SUDO_PW", "--", "sudo", "-A", "true"}, run, &out, &errOut); code != 0 {
		t.Fatalf("exit %d: %s", code, errOut.String())
	}
	if gotEnv[askpassSecretVar] != "SUDO_PW" || gotEnv["SUDO_ASKPASS"] == "" || gotEnv["SSH_ASKPASS_REQUIRE"] != "force" {
		t.Fatalf("env %v", gotEnv)
	}
	for k, v := range gotEnv {
		if strings.Contains(v, "canary") {
			t.Fatalf("%s carries the value", k)
		}
	}
}

// Every verb beaglectl dispatches is a command to askpassMode, never a prompt to answer.
func TestKnownCommandsCoverEveryVerbMainDispatches(t *testing.T) {
	env := func(k string) string {
		if k == askpassSecretVar {
			return "X"
		}
		return ""
	}
	for _, c := range commands {
		for _, v := range append([]string{c.name}, c.aliases...) {
			if askpassMode([]string{"beaglectl", v}, env) {
				t.Errorf("askpassMode takes the verb %q for a prompt", v)
			}
		}
	}
}

func TestOpStartTakesSecretNames(t *testing.T) {
	o, err := parseStartArgs([]string{"--secret", "A", "--secret=B", "--", "make"})
	if err != nil || strings.Join(o.secrets, ",") != "A,B" {
		t.Fatalf("%v %v", o.secrets, err)
	}
}

const aliasStatusReply = `{"hasVault":true,"held":[
 {"name":"ANTHROPIC_API_KEY","aliases":["CLAUDE_API_KEY","ANTHROPIC_KEY"],"envName":"CLAUDE_API_KEY","delivery":"auto","expiresAt":null},
 {"name":"PLAIN","aliases":[],"envName":"PLAIN","delivery":"on-request","expiresAt":null}],
 "conflicts":[{"variable":"SHARED","secrets":["A_KEY","B_KEY"]}]}`

func TestSecretListShowsAliases_AndConflicts(t *testing.T) {
	d := &fakeSecretDaemon{replies: map[string]string{"secret.status": aliasStatusReply}}
	var out, errOut bytes.Buffer
	if code := runSecret(d, "list", nil, nil, &out, &errOut); code != 0 {
		t.Fatalf("exit %d: %s", code, errOut.String())
	}
	if !strings.Contains(out.String(), "ALIASES") || !strings.Contains(out.String(), "CLAUDE_API_KEY,ANTHROPIC_KEY") {
		t.Fatalf("list output: %s", out.String())
	}
	if !strings.Contains(errOut.String(), "A_KEY and B_KEY both set SHARED") {
		t.Fatalf("conflict not reported: %q", errOut.String())
	}
}

func TestSecretHasMatchesAnyAlias(t *testing.T) {
	d := &fakeSecretDaemon{replies: map[string]string{"secret.status": aliasStatusReply}}
	var out, errOut bytes.Buffer
	for name, want := range map[string]int{"ANTHROPIC_API_KEY": 0, "CLAUDE_API_KEY": 0, "ANTHROPIC_KEY": 0, "PLAIN": 0, "SHARED": 1} {
		if code := runSecret(d, "has", []string{name}, nil, &out, &errOut); code != want {
			t.Errorf("has %s = %d, want %d", name, code, want)
		}
	}
}

func TestSecretRunSetsTheNameAndEveryAlias(t *testing.T) {
	d := &fakeSecretDaemon{replies: map[string]string{
		"secret.resolve": `{"values":[{"name":"ANTHROPIC_API_KEY","aliases":["CLAUDE_API_KEY"],"variables":["ANTHROPIC_API_KEY","CLAUDE_API_KEY"],"envName":"CLAUDE_API_KEY","value":"canary-alias-1"}],"missing":[]}`,
	}}
	var gotEnv map[string]string
	run := func(argv []string, env map[string]string) (int, error) { gotEnv = env; return 0, nil }
	var out, errOut bytes.Buffer
	if code := runSecret(d, "run", []string{"CLAUDE_API_KEY", "--", "claude"}, run, &out, &errOut); code != 0 {
		t.Fatalf("exit %d: %s", code, errOut.String())
	}
	if gotEnv["ANTHROPIC_API_KEY"] != "canary-alias-1" || gotEnv["CLAUDE_API_KEY"] != "canary-alias-1" || len(gotEnv) != 2 {
		t.Fatalf("env keys = %v", keysOf(gotEnv))
	}
}

func keysOf(m map[string]string) []string {
	var keys []string
	for k := range m {
		keys = append(keys, k)
	}
	return keys
}
