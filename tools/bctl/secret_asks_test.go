package main

import (
	"bytes"
	"encoding/json"
	"strings"
	"testing"
)

// The commands that change the vault, from a terminal on the computer that has it: the user is asked in the window,
// the command says so, and a no is exit 4.

const localAsks = `{"hasVault":true,"asksUser":true,"held":[]}`

var vaultCommands = []struct {
	name, method, reply string
	run                 func(c caller, out, errOut *bytes.Buffer) int
}{
	{"set", "secret.store", `{"stored":["A_KEY"],"replaced":[]}`, func(c caller, out, errOut *bytes.Buffer) int {
		return runSecretStore(c, "set", []string{"A_KEY", "--from-env", "A"}, storeInput{getenv: env(map[string]string{"A": "v"})}, out, errOut)
	}},
	{"import", "secret.store", `{"stored":["A"],"replaced":[]}`, func(c caller, out, errOut *bytes.Buffer) int {
		return runSecretStore(c, "import", []string{"A"}, storeInput{getenv: env(map[string]string{"A": "v"})}, out, errOut)
	}},
	{"delivery", "secret.setDelivery", `{"changed":["A_KEY"],"unchanged":[]}`, func(c caller, out, errOut *bytes.Buffer) int {
		return runSecretDelivery(c, []string{"auto", "A_KEY"}, out, errOut)
	}},
	{"backup-hook set", "secret.backup.hook.set", `{}`, func(c caller, out, errOut *bytes.Buffer) int {
		return runBackupHook(c, []string{"set", "upload.sh"}, out, errOut)
	}},
	{"restore", "secret.restore", `{"added":["A_KEY"],"replaced":[],"keptLocal":[],"same":[],"recovery":"same"}`, func(c caller, out, errOut *bytes.Buffer) int {
		return runSecretRestore(c, []string{"b.btbackup", "--keep", "newer"}, backupIn(false), out, errOut)
	}},
}

func TestAVaultChangeFromATerminalSaysTheUserIsAsked(t *testing.T) {
	for _, tc := range vaultCommands {
		for status, want := range map[string]string{
			localAsks:                            "bctl: approve ",
			`{"hasVault":true,"asksUser":false}`: "",
			`{"hasVault":true}`:                  "",
		} {
			d := &backupDaemon{fakeSecretDaemon: fakeSecretDaemon{replies: map[string]string{"secret.status": status, "secret.restore.inspect": conflictPreview, tc.method: tc.reply}}}
			var out, errOut bytes.Buffer
			if code := tc.run(d, &out, &errOut); code != 0 {
				t.Fatalf("%s: exit %d: %s", tc.name, code, errOut.String())
			}
			if said := strings.Contains(errOut.String(), "approve "); said != (want != "") || !strings.Contains(errOut.String(), want) {
				t.Errorf("%s with %s said %q", tc.name, status, errOut.String())
			}
		}
	}
}

func TestAVaultChangeTheUserDidNotApproveIsExit4(t *testing.T) {
	for _, tc := range vaultCommands {
		for reason, want := range map[string]int{"declined": 4, "dismissed": 4, "unanswered": 4, "no-window": 1, "failed": 1} {
			d := &backupDaemon{fakeSecretDaemon: fakeSecretDaemon{replies: map[string]string{"secret.status": localAsks, "secret.restore.inspect": conflictPreview}},
				errs: map[string]error{tc.method: &RPCError{Code: -32602, Message: "the reason, in words", Data: json.RawMessage(`{"reason":"` + reason + `"}`)}}}
			var out, errOut bytes.Buffer
			if code := tc.run(d, &out, &errOut); code != want {
				t.Errorf("%s, %s: exit %d, want %d", tc.name, reason, code, want)
			}
			if !strings.Contains(errOut.String(), "the reason, in words") || out.Len() != 0 {
				t.Errorf("%s, %s: said %q, printed %q", tc.name, reason, errOut.String(), out.String())
			}
		}
	}
}

// A host without a vault refuses the hook and asks nobody, so nothing is said about approving.
func TestBackupHookOnAHostPromisesNoQuestion(t *testing.T) {
	d := &backupDaemon{fakeSecretDaemon: fakeSecretDaemon{replies: map[string]string{"secret.status": `{"hasVault":false,"asksUser":true}`}},
		errs: map[string]error{"secret.backup.hook.set": &RPCError{Code: -32602, Message: "set on the computer that runs BeagleTerm", Data: json.RawMessage(`{"reason":"not-here"}`)}}}
	var out, errOut bytes.Buffer
	if code := runBackupHook(d, []string{"set", "upload.sh"}, &out, &errOut); code != 1 || strings.Contains(errOut.String(), "approve") {
		t.Fatalf("exit %d: %s", code, errOut.String())
	}
}
