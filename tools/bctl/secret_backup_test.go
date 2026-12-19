package main

import (
	"bytes"
	"encoding/base64"
	"encoding/json"
	"strings"
	"testing"
)

// backupDaemon answers from replies, and with errs[method] when set.
type backupDaemon struct {
	fakeSecretDaemon
	errs map[string]error
}

func (d *backupDaemon) Call(method string, params any) (json.RawMessage, error) {
	raw, _ := d.fakeSecretDaemon.Call(method, params)
	if err := d.errs[method]; err != nil {
		return nil, err
	}
	return raw, nil
}

func (d *backupDaemon) paramsOf(t *testing.T, method string) map[string]any {
	t.Helper()
	for i, m := range d.calls {
		if m == method {
			return d.params[i]
		}
	}
	t.Fatalf("%s was not called: %v", method, d.calls)
	return nil
}

func (d *backupDaemon) called(method string) bool {
	for _, m := range d.calls {
		if m == method {
			return true
		}
	}
	return false
}

const testRecoveryKey = "ABCDEFG-HJKMNPQ-RSTVWXY-Z012345-6789ABC-DEFGHJK-MNPQRST-VWXYZ01"

const conflictPreview = `{"from":{"instance":"default","machine":"PC-A","createdAt":"2026-12-10T00:00:00Z","shortId":"AB12-CD34"},"hasVault":true,
 "secrets":[{"name":"NEW_ONE","status":"new","backupUpdatedAt":"2026-12-01T00:00:00Z"},
            {"name":"DIFFERS","status":"conflict","backupUpdatedAt":"2026-12-09T00:00:00Z","localUpdatedAt":"2026-12-01T00:00:00Z","newer":"backup"}]}`

func localRestoreDaemon() *backupDaemon {
	return &backupDaemon{fakeSecretDaemon: fakeSecretDaemon{replies: map[string]string{
		"secret.status":          `{"hasVault":true,"held":[]}`,
		"secret.restore.inspect": conflictPreview,
		"secret.restore":         `{"added":["NEW_ONE"],"replaced":["DIFFERS"],"keptLocal":[],"same":[],"recovery":"adopted"}`,
	}}}
}

func backupIn(tty bool, answers ...string) backupInput {
	return backupInput{
		getenv:     env(map[string]string{}),
		readFile:   func(string) ([]byte, error) { return []byte(`{"format":"beagleterm-secrets-backup"}`), nil },
		stdinIsTTY: tty,
		promptKey:  func(string) (string, error) { return testRecoveryKey, nil },
		promptLine: func(string) (string, error) {
			a := answers[0]
			answers = answers[1:]
			return a, nil
		},
	}
}

func TestRestoreRefusesUndecidedConflictsWithoutATerminal(t *testing.T) {
	d := localRestoreDaemon()
	var out, errOut bytes.Buffer
	code := runSecretRestore(d, []string{"backup.btbackup"}, backupIn(false), &out, &errOut)
	if code != 3 {
		t.Fatalf("exit %d: %s", code, errOut.String())
	}
	if d.called("secret.restore") {
		t.Fatalf("restored without a decision: %v", d.calls)
	}
	if !strings.Contains(errOut.String(), "DIFFERS") || !strings.Contains(errOut.String(), "--keep") {
		t.Fatalf("stderr: %s", errOut.String())
	}
}

func TestRestoreKeepNewerSendsTheFileAndTheKeyButNeverPrintsTheKey(t *testing.T) {
	d := localRestoreDaemon()
	var out, errOut bytes.Buffer
	code := runSecretRestore(d, []string{"backup.btbackup", "--keep", "newer"}, backupIn(false), &out, &errOut)
	if code != 0 {
		t.Fatalf("exit %d: %s", code, errOut.String())
	}
	p := d.paramsOf(t, "secret.restore")
	if p["onConflict"] != "newer" || p["recoveryKey"] != testRecoveryKey {
		t.Fatalf("params: %v", p)
	}
	if p["content"] != base64.StdEncoding.EncodeToString([]byte(`{"format":"beagleterm-secrets-backup"}`)) {
		t.Fatalf("content: %v", p["content"])
	}
	if strings.Contains(out.String()+errOut.String(), testRecoveryKey) {
		t.Fatal("the recovery key was printed")
	}
	if !strings.Contains(out.String(), "added NEW_ONE") || !strings.Contains(out.String(), "replaced DIFFERS") {
		t.Fatalf("out: %s", out.String())
	}
}

func TestRestoreOnATerminalAsksPerConflict(t *testing.T) {
	d := localRestoreDaemon()
	var out, errOut bytes.Buffer
	code := runSecretRestore(d, []string{"backup.btbackup"}, backupIn(true, "x", "l"), &out, &errOut)
	if code != 0 {
		t.Fatalf("exit %d: %s", code, errOut.String())
	}
	p := d.paramsOf(t, "secret.restore")
	choices, _ := p["choices"].(map[string]string)
	if choices["DIFFERS"] != "local" || p["onConflict"] != "ask" {
		t.Fatalf("params: %v", p)
	}
}

func TestRestoreOnAHostWithoutAVaultGoesToTheWindow(t *testing.T) {
	d := &backupDaemon{fakeSecretDaemon: fakeSecretDaemon{replies: map[string]string{
		"secret.status":  `{"hasVault":false,"held":[]}`,
		"secret.restore": `{"stored":["A_KEY"],"via":"window"}`,
	}}}
	var out, errOut bytes.Buffer
	code := runSecretRestore(d, []string{"b.btbackup", "--replace"}, backupIn(false), &out, &errOut)
	if code != 0 {
		t.Fatalf("exit %d: %s", code, errOut.String())
	}
	if d.called("secret.restore.inspect") {
		t.Fatal("inspected on a host without a vault")
	}
	if p := d.paramsOf(t, "secret.restore"); p["replace"] != true {
		t.Fatalf("params: %v", p)
	}
	if !strings.Contains(errOut.String(), "typing your recovery key on this host") {
		t.Fatalf("no warning about typing the key on a remote host: %s", errOut.String())
	}
	if !strings.Contains(out.String(), "restored A_KEY") {
		t.Fatalf("out: %s", out.String())
	}
}

func TestRestoreSurfacesAWrongKeyRefusal(t *testing.T) {
	d := localRestoreDaemon()
	d.errs = map[string]error{"secret.restore.inspect": &RPCError{Code: -32602,
		Message: "This backup was made with a different recovery key", Data: json.RawMessage(`{"reason":"wrong-recovery-key"}`)}}
	var out, errOut bytes.Buffer
	if code := runSecretRestore(d, []string{"b.btbackup"}, backupIn(false), &out, &errOut); code != 1 {
		t.Fatalf("exit %d", code)
	}
	if !strings.Contains(errOut.String(), "different recovery key") {
		t.Fatalf("stderr: %s", errOut.String())
	}
}

func TestBackupStatusFailingExitsTwo(t *testing.T) {
	d := &backupDaemon{fakeSecretDaemon: fakeSecretDaemon{replies: map[string]string{
		"secret.backup.status": `{"state":"failing","instance":"default","machine":"PC-A","recovery":{"shortId":"AB12-CD34","createdAt":"2026-12-01T00:00:00Z"},
		  "folder":"/mnt/onedrive/backups","lastSuccessAt":"2026-12-10T00:00:00Z","lastFile":"b.btbackup","lastFailureAt":"2026-12-11T00:00:00Z",
		  "lastFailureMessage":"The backup folder does not exist","hook":{"command":"upload.sh","secrets":["B2_KEY"],"timeoutSeconds":300},
		  "hookState":{"lastOutcome":"exit","lastFailureAt":"2026-12-11T00:00:00Z","lastMessage":"exit 1"}}`,
	}}}
	var out, errOut bytes.Buffer
	if code := runBackupStatus(d, nil, &out, &errOut); code != 2 {
		t.Fatalf("exit %d: %s", code, errOut.String())
	}
	for _, want := range []string{"Key AB12-CD34", "FAILING", "folder does not exist", "upload.sh", "LAST RUN", "exit 1"} {
		if !strings.Contains(out.String(), want) {
			t.Fatalf("missing %q in:\n%s", want, out.String())
		}
	}
}

func TestBackupHookSetPassesCommandSecretsAndTimeout(t *testing.T) {
	d := &backupDaemon{fakeSecretDaemon: fakeSecretDaemon{replies: map[string]string{"secret.backup.hook.set": `{}`}}}
	var out, errOut bytes.Buffer
	code := runBackupHook(d, []string{"set", "~/bin/upload.sh", "--secret", "B2_KEY_ID", "--secret", "B2_KEY", "--timeout", "90s"}, &out, &errOut)
	if code != 0 {
		t.Fatalf("exit %d: %s", code, errOut.String())
	}
	p := d.paramsOf(t, "secret.backup.hook.set")
	secrets, _ := p["secrets"].([]string)
	if p["command"] != "~/bin/upload.sh" || strings.Join(secrets, ",") != "B2_KEY_ID,B2_KEY" || p["timeoutSeconds"] != 90 {
		t.Fatalf("params: %v", p)
	}
}

func TestBackupHookOnARemoteHostSaysNotHere(t *testing.T) {
	d := &backupDaemon{errs: map[string]error{"secret.backup.hook.set": &RPCError{Code: -32602,
		Message: "Recovery keys, backups and the backup hook are set on the computer that runs BeagleTerm", Data: json.RawMessage(`{"reason":"not-here"}`)}}}
	var out, errOut bytes.Buffer
	if code := runBackupHook(d, []string{"set", "rm -rf /"}, &out, &errOut); code != 1 {
		t.Fatalf("exit %d", code)
	}
	if !strings.Contains(errOut.String(), "computer that runs BeagleTerm") {
		t.Fatalf("stderr: %s", errOut.String())
	}
}

func TestBackupHookTestReadsTheNestedRun(t *testing.T) {
	for _, tc := range []struct {
		reply string
		code  int
	}{
		{`{"run":{"ok":true,"outcome":"ok","exitCode":0,"message":"exit 0"}}`, 0},
		{`{"run":{"ok":false,"outcome":"exit","exitCode":7,"message":"exit 7"}}`, 2},
	} {
		d := &backupDaemon{fakeSecretDaemon: fakeSecretDaemon{replies: map[string]string{"secret.backup.hook.test": tc.reply}}}
		var out, errOut bytes.Buffer
		if code := runBackupHook(d, []string{"test"}, &out, &errOut); code != tc.code {
			t.Fatalf("%s: exit %d (%s)", tc.reply, code, errOut.String())
		}
		if tc.code == 2 && !strings.Contains(errOut.String(), "exit 7") {
			t.Fatalf("stderr: %s", errOut.String())
		}
	}
}
