package main

import (
	"encoding/json"
	"errors"
	"os"
	"path/filepath"
	"runtime"
	"strings"
	"testing"
)

const testOwnerSecret = "nto_" + "0123456789abcdef0123456789abcdef0123456789abcdef0123456789abcdef"

func ownerEnv(dir string) noticeEnv {
	env := noticeTestEnv("", nil)
	env.ownersDir = func() string { return dir }
	return env
}

func ownerOf(params map[string]any) map[string]any {
	o, _ := params["owner"].(map[string]any)
	return o
}

func TestNoticeOwner_ALaterRunShowsTheSecretTheFirstOneWasGiven(t *testing.T) {
	dir := filepath.Join(t.TempDir(), "state", "notice-owners")
	first := &fakeCaller{answers: map[string][]string{
		"notice.owner": {`{"secret":"` + testOwnerSecret + `"}`},
		"notice.post":  {`{"notice":{"id":"n-1"}}`},
	}}
	code, out, errOut := runNoticeTest(t, first, ownerEnv(dir), "post", "--title", "Backup late", "--key", "backup", "--owner", "nightly")
	if code != 0 || out != "n-1\n" || strings.Contains(out+errOut, testOwnerSecret) {
		t.Fatalf("exit %d out %q err %q", code, out, errOut)
	}
	if o := ownerOf(first.last("notice.post")); o["name"] != "nightly" || o["secret"] != testOwnerSecret {
		t.Fatalf("posted with %v", o)
	}
	if st, err := os.Stat(filepath.Join(dir, "nightly")); err != nil || (runtime.GOOS != "windows" && st.Mode().Perm() != 0o600) {
		t.Fatalf("the secret's file: %v %v", st, err)
	}

	later := &fakeCaller{answers: map[string][]string{"notice.withdraw": {`{"withdrawn":1}`}}}
	if code, _, errOut := runNoticeTest(t, later, ownerEnv(dir), "withdraw", "--key", "backup", "--owner", "nightly"); code != 0 {
		t.Fatalf("exit %d %s", code, errOut)
	}
	if o := ownerOf(later.last("notice.withdraw")); o["secret"] != testOwnerSecret || later.last("notice.owner") != nil {
		t.Fatalf("withdrew with %v", o)
	}
	if left, _ := os.ReadDir(dir); len(left) != 1 {
		t.Fatalf("left behind: %v", left)
	}
}

func TestNoticeOwner_OfTwoFirstRunsBothUseTheOneThatWasKept(t *testing.T) {
	dir := t.TempDir()
	other := "nto_" + strings.Repeat("a", 64)
	if kept, err := keepNoticeOwner(dir, "nightly", testOwnerSecret); err != nil || kept != testOwnerSecret {
		t.Fatal(kept, err)
	}
	if kept, err := keepNoticeOwner(dir, "nightly", other); err != nil || kept != testOwnerSecret {
		t.Fatalf("the second run must use the first one's: %v %v", kept, err)
	}
}

func TestNoticeOwner_WithNoSecretAWithdrawGoesByItsProcessAndADamagedFileIsSaid(t *testing.T) {
	dir := t.TempDir()
	c := &fakeCaller{answers: map[string][]string{"notice.withdraw": {`{"withdrawn":0,"reason":"not-yours"}`}}}
	if code, _, errOut := runNoticeTest(t, c, ownerEnv(dir), "withdraw", "--key", "k", "--owner", "nightly"); code != 3 || !strings.Contains(errOut, "--owner") {
		t.Fatalf("exit %d %s", code, errOut)
	}
	if ownerOf(c.last("notice.withdraw")) != nil {
		t.Fatal("no secret to show")
	}
	if err := os.WriteFile(filepath.Join(dir, "nightly"), []byte("secret-ish"), 0o600); err != nil {
		t.Fatal(err)
	}
	c = &fakeCaller{}
	code, _, errOut := runNoticeTest(t, c, ownerEnv(dir), "post", "--title", "x", "--owner", "nightly")
	if code != 1 || len(c.calls) != 0 || strings.Contains(errOut, "secret-ish") {
		t.Fatalf("exit %d calls %v err %s", code, c.calls, errOut)
	}
	for _, name := range []string{"../x", ".x", "a/b", strings.Repeat("a", 65)} {
		if code, _, _ := runNoticeTest(t, &fakeCaller{}, ownerEnv(dir), "post", "--title", "x", "--owner", name); code != 1 {
			t.Errorf("%q must be refused", name)
		}
	}
}

// oldServer knows notice.post and not notice.owner.
type oldServer struct{ posted map[string]any }

func (s *oldServer) Call(method string, params any) (json.RawMessage, error) {
	if method == "notice.owner" {
		return nil, &RPCError{Code: -32601, Message: "Method 'notice.owner' not found"}
	}
	s.posted, _ = params.(map[string]any)
	return json.RawMessage(`{"notice":{"id":"n-1"}}`), nil
}

func TestNoticeOwner_AnOlderServerStillTakesTheNotice(t *testing.T) {
	s := &oldServer{}
	var out, errOut strings.Builder
	code := runNotice(s, "post", []string{"--title", "Backup late", "--owner", "nightly"}, false, ownerEnv(t.TempDir()), &out, &errOut)
	if code != 0 || out.String() != "n-1\n" || s.posted["owner"] != nil || !strings.Contains(errOut.String(), "too old") {
		t.Fatalf("exit %d out %q err %q posted %v", code, out.String(), errOut.String(), s.posted)
	}
}

func TestNoticeOwner_AnOlderServerIsSaidWhenTheSecretIsThereAlready(t *testing.T) {
	dir := t.TempDir()
	if err := os.WriteFile(filepath.Join(dir, "nightly"), []byte(testOwnerSecret+"\n"), 0o600); err != nil {
		t.Fatal(err)
	}
	c := &fakeCaller{answers: map[string][]string{"notice.post": {`{"notice":{"id":"n-1","from":{}}}`}}}
	code, out, errOut := runNoticeTest(t, c, ownerEnv(dir), "post", "--title", "x", "--owner", "Nightly")
	if code != 0 || out != "n-1\n" || !strings.Contains(errOut, "too old") {
		t.Fatalf("exit %d out %q err %q", code, out, errOut)
	}
}

func TestNoticeOwner_KeepsItsSecretWithoutHardLinks(t *testing.T) {
	defer func(l func(string, string) error) { linkFile = l }(linkFile)
	linkFile = func(string, string) error { return errors.New("operation not supported") }
	dir := t.TempDir()
	other := "nto_" + strings.Repeat("b", 64)
	for _, secret := range []string{testOwnerSecret, other} {
		if kept, err := keepNoticeOwner(dir, "nightly", secret); err != nil || kept != testOwnerSecret {
			t.Fatalf("%v %v", kept, err)
		}
	}
}

func TestNoticeOwner_NamesThatAreNoFileEverywhereAreRefused(t *testing.T) {
	for _, name := range []string{"", "NUL", "com1.txt", "nightly."} {
		c := &fakeCaller{}
		if code, _, errOut := runNoticeTest(t, c, ownerEnv(t.TempDir()), "post", "--title", "x", "--owner="+name); code != 1 || len(c.calls) != 0 {
			t.Errorf("%q must be refused: exit %d %s", name, code, errOut)
		}
	}
}

// noIdentity refuses a withdraw that proves nothing.
type noIdentity struct{}

func (noIdentity) Call(string, any) (json.RawMessage, error) {
	return nil, &RPCError{Code: -32000, Message: "No identity", Data: json.RawMessage(`{"reason":"no-identity"}`)}
}

func TestNoticeOwner_AWithdrawBeforeTheFirstPostHasNothingToTakeBack(t *testing.T) {
	run := func(args ...string) (int, string) {
		var out, errOut strings.Builder
		code := runNotice(noIdentity{}, "withdraw", args, false, ownerEnv(t.TempDir()), &out, &errOut)
		return code, errOut.String()
	}
	if code, errOut := run("--key", "k", "--owner", "nightly", "--if-any"); code != 0 || errOut != "" {
		t.Fatalf("exit %d %s", code, errOut)
	}
	if code, _ := run("--key", "k", "--owner", "nightly"); code != noticeExitNothing {
		t.Fatalf("exit %d", code)
	}
	if code, _ := run("--key", "k"); code != 1 {
		t.Fatalf("without an owner it is still refused: exit %d", code)
	}
}
