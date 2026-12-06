package main

import (
	"bytes"
	"encoding/base64"
	"errors"
	"io"
	"strings"
	"testing"
)

func TestProgramStatusSequence_BuildsTheSpecsReports(t *testing.T) {
	cases := []struct {
		r    programStatusReport
		want string
	}{
		{programStatusReport{State: "working", App: "brew", Msg: "Installing updates", Progress: -1},
			"\x1b]7501;state=working:app=brew:msg=SW5zdGFsbGluZyB1cGRhdGVz\x1b\\"},
		{programStatusReport{State: "blocked", Kind: "permission", App: "terraform", Msg: "Apply 3 to add, 1 to change, 0 to destroy?", Progress: -1},
			"\x1b]7501;state=blocked:kind=permission:app=terraform:msg=QXBwbHkgMyB0byBhZGQsIDEgdG8gY2hhbmdlLCAwIHRvIGRlc3Ryb3k/\x1b\\"},
		{programStatusReport{State: "working", ID: "us-east", Title: "US East", Msg: "Pushing image", Progress: 40},
			"\x1b]7501;state=working:id=us-east:progress=40:title=VVMgRWFzdA==:msg=UHVzaGluZyBpbWFnZQ==\x1b\\"},
		{programStatusReport{State: "clear", ID: "us-east", Progress: -1}, "\x1b]7501;state=clear:id=us-east\x1b\\"},
		{programStatusReport{State: "clear", Progress: -1}, "\x1b]7501;state=clear\x1b\\"},
	}
	for _, c := range cases {
		got, err := programStatusSequence(c.r)
		if err != nil || got != c.want {
			t.Errorf("%+v: got %q, %v; want %q", c.r, got, err, c.want)
		}
	}
}

func TestProgramStatusSequence_RefusesWhatTheTerminalWouldDiscard(t *testing.T) {
	bad := []programStatusReport{
		{State: "paused", Progress: -1},
		{State: "idle", ID: "a//b", Progress: -1},
		{State: "idle", ID: strings.Repeat("a/", 8) + "a", Progress: -1},
		{State: "idle", ID: strings.Repeat("s", 33), Progress: -1},
		{State: "working", Kind: "question", Progress: -1},
		{State: "blocked", Kind: "telepathy", Progress: -1},
		{State: "done", Progress: 50},
		{State: "working", Progress: 101},
		{State: "idle", App: "my app", Progress: -1},
		{State: "idle", App: strings.Repeat("a", 33), Progress: -1},
		{State: "done", Msg: "two\nlines", Progress: -1},
		{State: "done", Title: "tab\there", Progress: -1},
		{State: "done", Msg: "c1\u0085", Progress: -1},
		{State: "done", Title: strings.Repeat("t", 193), Progress: -1},
		{State: "done", Msg: strings.Repeat("m", 2049), Progress: -1},
		{State: "clear", Msg: "x", Progress: -1},
	}
	for _, r := range bad {
		if s, err := programStatusSequence(r); err == nil {
			t.Errorf("%+v: built %q, want a refusal", r, s)
		}
	}
	// The largest legal report fits the 4096-byte sequence cap.
	s, err := programStatusSequence(programStatusReport{State: "blocked", ID: strings.Repeat("a", 32) + "/" + strings.Repeat("b", 32),
		Kind: "permission", Progress: 100, App: strings.Repeat("c", 32), Title: strings.Repeat("t", 192), Msg: strings.Repeat("m", 2048)})
	if err != nil || len(s) > 4096 {
		t.Fatalf("largest report: %d bytes, %v", len(s), err)
	}
}

type nopTTY struct{ *bytes.Buffer }

func (nopTTY) Close() error { return nil }

func TestCmdProgramStatus_WritesToTheTerminal_OrStdoutWithPrint(t *testing.T) {
	var tty bytes.Buffer
	var out, errb bytes.Buffer
	open := func() (io.WriteCloser, error) { return nopTTY{&tty}, nil }
	if code := cmdProgramStatus([]string{"done", "--app", "cargo", "--msg=Built 3 crates"}, &out, &errb, open); code != 0 {
		t.Fatalf("exit %d: %s", code, errb.String())
	}
	want := "\x1b]7501;state=done:app=cargo:msg=" + base64.StdEncoding.EncodeToString([]byte("Built 3 crates")) + "\x1b\\"
	if tty.String() != want || out.Len() != 0 {
		t.Fatalf("tty %q stdout %q", tty.String(), out.String())
	}

	tty.Reset()
	if code := cmdProgramStatus([]string{"--query", "--print"}, &out, &errb, open); code != 0 || out.String() != "\x1b]7501;?\x1b\\" || tty.Len() != 0 {
		t.Fatalf("query: exit %d stdout %q tty %q", code, out.String(), tty.String())
	}

	// No terminal (Windows, a detached job): stdout.
	out.Reset()
	none := func() (io.WriteCloser, error) { return nil, errors.New("no tty") }
	if code := cmdProgramStatus([]string{"working", "--progress", "40"}, &out, &errb, none); code != 0 || out.String() != "\x1b]7501;state=working:progress=40\x1b\\" {
		t.Fatalf("fallback: exit %d stdout %q", code, out.String())
	}

	errb.Reset()
	if code := cmdProgramStatus([]string{"working", "--kind", "question"}, &out, &errb, open); code != 2 || !strings.Contains(errb.String(), "blocked") {
		t.Fatalf("refusal: exit %d stderr %q", code, errb.String())
	}
	if code := cmdProgramStatus(nil, &out, &errb, open); code != 2 {
		t.Fatalf("no state: exit %d", code)
	}
}
