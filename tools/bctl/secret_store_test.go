package main

import (
	"bytes"
	"encoding/json"
	"strings"
	"testing"
)

// storeDaemon answers secret.status and records secret.store; err, when set, is secret.store's refusal.
type storeDaemon struct {
	fakeSecretDaemon
	err error
}

func (d *storeDaemon) Call(method string, params any) (json.RawMessage, error) {
	raw, _ := d.fakeSecretDaemon.Call(method, params)
	if method == "secret.store" && d.err != nil {
		return nil, d.err
	}
	return raw, nil
}

func newStoreDaemon(hasVault bool) *storeDaemon {
	status := `{"hasVault":false,"held":[]}`
	if hasVault {
		status = `{"hasVault":true,"held":[]}`
	}
	return &storeDaemon{fakeSecretDaemon: fakeSecretDaemon{replies: map[string]string{
		"secret.status": status,
		"secret.store":  `{"stored":["B2_KEY_ID","B2_KEY"],"replaced":["B2_KEY"],"via":"vault"}`,
	}}}
}

func env(vars map[string]string) func(string) (string, bool) {
	return func(k string) (string, bool) { v, ok := vars[k]; return v, ok }
}

func storedItems(t *testing.T, d *storeDaemon) []map[string]any {
	t.Helper()
	for i, m := range d.calls {
		if m == "secret.store" {
			items, _ := d.params[i]["secrets"].([]map[string]any)
			return items
		}
	}
	t.Fatalf("secret.store was not called: %v", d.calls)
	return nil
}

func TestSecretImportStoresEachVariableUnderItsOwnName(t *testing.T) {
	d := newStoreDaemon(true)
	var out, errOut bytes.Buffer
	in := storeInput{getenv: env(map[string]string{"B2_KEY_ID": "id-canary-1", "B2_KEY": "key-canary-2"})}
	code := runSecretStore(d, "import", []string{"B2_KEY_ID", "B2_KEY", "--description", "backups", "--hosts", "local,hosts:*"}, in, &out, &errOut)
	if code != 0 {
		t.Fatalf("exit %d: %s", code, errOut.String())
	}
	items := storedItems(t, d)
	if len(items) != 2 || items[0]["name"] != "B2_KEY_ID" || items[0]["value"] != "id-canary-1" || items[1]["value"] != "key-canary-2" {
		t.Fatalf("items = %v", items)
	}
	if items[0]["description"] != "backups" || strings.Join(items[0]["scopes"].([]string), ",") != "local,hosts:*" {
		t.Fatalf("metadata = %v", items[0])
	}
	if !strings.Contains(out.String(), "stored B2_KEY_ID") || !strings.Contains(out.String(), "replaced B2_KEY") {
		t.Fatalf("out = %q", out.String())
	}
	if strings.Contains(out.String()+errOut.String(), "canary") {
		t.Fatal("a value was printed")
	}
}

func TestSecretImportStoresNothingWhenAVariableIsMissing(t *testing.T) {
	d := newStoreDaemon(true)
	var out, errOut bytes.Buffer
	in := storeInput{getenv: env(map[string]string{"A": "aaaaaaaa"})}
	if code := runSecretStore(d, "import", []string{"A", "B"}, in, &out, &errOut); code != 2 {
		t.Fatalf("exit %d", code)
	}
	for _, m := range d.calls {
		if m == "secret.store" {
			t.Fatal("stored with a variable missing")
		}
	}
}

func TestSecretSetRefusesAValueAsAnArgument(t *testing.T) {
	d := newStoreDaemon(true)
	var out, errOut bytes.Buffer
	if code := runSecretStore(d, "set", []string{"TOKEN", "canary-secret"}, storeInput{}, &out, &errOut); code != 1 {
		t.Fatalf("exit %d", code)
	}
	if len(d.calls) != 0 || !strings.Contains(errOut.String(), "never an argument") || strings.Contains(errOut.String(), "canary") {
		t.Fatalf("calls %v, err %q", d.calls, errOut.String())
	}
}

func TestSecretSetReadsAPipeOrPromptsWhenStdinIsATerminal(t *testing.T) {
	d := newStoreDaemon(true)
	var out, errOut bytes.Buffer
	piped := storeInput{readStdin: func() (string, error) { return "piped-canary", nil }}
	if code := runSecretStore(d, "set", []string{"TOKEN", "--env", "GH_TOKEN"}, piped, &out, &errOut); code != 0 {
		t.Fatalf("exit %d: %s", code, errOut.String())
	}
	if it := storedItems(t, d)[0]; it["value"] != "piped-canary" || strings.Join(it["aliases"].([]string), ",") != "GH_TOKEN" {
		t.Fatalf("item = %v", it)
	}

	d = newStoreDaemon(true)
	var asked string
	tty := storeInput{stdinIsTTY: true, promptValue: func(p string) (string, error) { asked = p; return "typed-canary", nil }}
	if code := runSecretStore(d, "set", []string{"TOKEN"}, tty, &out, &errOut); code != 0 {
		t.Fatalf("exit %d: %s", code, errOut.String())
	}
	if storedItems(t, d)[0]["value"] != "typed-canary" || !strings.Contains(asked, "not shown") {
		t.Fatalf("prompt %q", asked)
	}
}

func TestSecretSetSaysWhenTheWindowMustApprove(t *testing.T) {
	d := newStoreDaemon(false)
	var out, errOut bytes.Buffer
	in := storeInput{getenv: env(map[string]string{"T": "tttttttt"})}
	if code := runSecretStore(d, "set", []string{"T", "--from-env", "T"}, in, &out, &errOut); code != 0 {
		t.Fatalf("exit %d", code)
	}
	if !strings.Contains(errOut.String(), "approve storing in the BeagleTerm window") {
		t.Fatalf("err = %q", errOut.String())
	}
}

func TestSecretSetMapsRefusalsToExitCodes(t *testing.T) {
	for reason, want := range map[string]int{"exists": 3, "declined": 4, "unanswered": 4, "no-window": 1} {
		d := newStoreDaemon(false)
		d.err = &RPCError{Code: -32602, Message: "refused", Data: json.RawMessage(`{"reason":"` + reason + `","names":["T"]}`)}
		var out, errOut bytes.Buffer
		in := storeInput{getenv: env(map[string]string{"T": "tttttttt"})}
		if code := runSecretStore(d, "set", []string{"T", "--from-env", "T"}, in, &out, &errOut); code != want {
			t.Errorf("%s: exit %d, want %d", reason, code, want)
		}
	}
}

func TestSecretSetTakesRepeatableAliases_AndEnvAsTheirOldSpelling(t *testing.T) {
	piped := storeInput{readStdin: func() (string, error) { return "alias-canary", nil }}
	for _, tc := range []struct {
		args []string
		want []string
	}{
		{[]string{"ANTHROPIC_API_KEY", "--alias", "CLAUDE_API_KEY", "--alias=ANTHROPIC_KEY"}, []string{"CLAUDE_API_KEY", "ANTHROPIC_KEY"}},
		{[]string{"TOKEN", "--env", "GH_TOKEN"}, []string{"GH_TOKEN"}},
		{[]string{"TOKEN", "--alias", "A_TOKEN", "--env", "GH_TOKEN"}, []string{"A_TOKEN", "GH_TOKEN"}},
		{[]string{"TOKEN", "--alias", "TOKEN"}, nil}, // its own name is not an alias
	} {
		d := newStoreDaemon(true)
		var out, errOut bytes.Buffer
		if code := runSecretStore(d, "set", tc.args, piped, &out, &errOut); code != 0 {
			t.Fatalf("%v: exit %d: %s", tc.args, code, errOut.String())
		}
		it := storedItems(t, d)[0]
		got, _ := it["aliases"].([]string)
		if strings.Join(got, ",") != strings.Join(tc.want, ",") {
			t.Errorf("%v: aliases = %v, want %v", tc.args, it["aliases"], tc.want)
		}
		// A daemon from before aliases reads envName: the first alias, so it keeps setting that one.
		if len(tc.want) > 0 && it["envName"] != tc.want[0] {
			t.Errorf("%v: envName = %v", tc.args, it["envName"])
		}
		if len(tc.want) == 0 && it["envName"] != nil {
			t.Errorf("%v: envName = %v, want none", tc.args, it["envName"])
		}
		if strings.Contains(out.String()+errOut.String(), "canary") {
			t.Fatal("a value was printed")
		}
	}
}
