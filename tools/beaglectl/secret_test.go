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
