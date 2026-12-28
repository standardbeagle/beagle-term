package main

import (
	"encoding/base64"
	"encoding/json"
	"errors"
	"os"
	"path/filepath"
	"reflect"
	"runtime"
	"strings"
	"testing"
)

func TestClaudeResumeArgvMatchesTheSharedVectors(t *testing.T) {
	data, err := os.ReadFile(filepath.Join("..", "..", "tests", "fixtures", "claude-resume-vectors.json"))
	if err != nil {
		t.Fatal(err)
	}
	var doc struct {
		Cases []struct {
			Name      string   `json:"name"`
			Argv      []string `json:"argv"`
			SessionID string   `json:"sessionId"`
			KeepPrint bool     `json:"keepPrint"`
			Want      []string `json:"want"`
		} `json:"cases"`
	}
	if err := json.Unmarshal(data, &doc); err != nil {
		t.Fatal(err)
	}
	if len(doc.Cases) == 0 {
		t.Fatal("no cases")
	}
	for _, c := range doc.Cases {
		got := claudeResumeArgv(c.Argv, c.SessionID, c.KeepPrint)
		if !reflect.DeepEqual(got, c.Want) {
			t.Errorf("%s: got %q, want %q", c.Name, got, c.Want)
		}
	}
}

// The spec's worked example (and the daemon's ProgramResumeTests.TheMacIsTheSpecsTestVector).
func TestOsc7577MacIsTheSpecsTestVector(t *testing.T) {
	got := osc7577Mac("pid=74877:time=1795543200:clear=1", "dummy-token-replace-me")
	if got != "c30603369f98fef581a4098be889175b0c74f0641e49f8b25f4326cb38f97c93" {
		t.Fatalf("mac %s", got)
	}
	seq, err := osc7577Clear(74877, 1795543200, "dummy-token-replace-me")
	if err != nil {
		t.Fatal(err)
	}
	want := "\x1b]7577;pid=74877:time=1795543200:clear=1:mac=c30603369f98fef581a4098be889175b0c74f0641e49f8b25f4326cb38f97c93\x1b\\"
	if seq != want {
		t.Fatalf("clear sequence %q", seq)
	}
}

// The spec's published lazygit report, reproduced byte for byte.
func TestOsc7577SetReproducesThePublishedReport(t *testing.T) {
	seq, err := osc7577Set(74877, 1795543200, []string{"lazygit"}, "/home/user/src/project", "dummy-token-replace-me")
	if err != nil {
		t.Fatal(err)
	}
	want := "\x1b]7577;pid=74877:time=1795543200:argv=bGF6eWdpdA==:cwd=L2hvbWUvdXNlci9zcmMvcHJvamVjdA==:mac=35cb909805c380336efd3689a125acc774a9dec8422a1d21492ebec06ca758e1\x1b\\"
	if seq != want {
		t.Fatalf("got %q", seq)
	}
}

func TestOsc7577SetParsesBackElementByElement(t *testing.T) {
	argv := []string{"claude", "--model", "opus", "", "a b:c"}
	seq, err := osc7577Set(42, 1700000000, argv, "/src/x y", "tok-0123456789abcdefghij")
	if err != nil {
		t.Fatal(err)
	}
	if !strings.HasPrefix(seq, "\x1b]7577;") || !strings.HasSuffix(seq, "\x1b\\") {
		t.Fatalf("framing: %q", seq)
	}
	body := strings.TrimSuffix(strings.TrimPrefix(seq, "\x1b]7577;"), "\x1b\\")
	pairs := strings.Split(body, ":")
	var keys []string
	vals := map[string]string{}
	for _, p := range pairs {
		k, v, _ := strings.Cut(p, "=")
		keys = append(keys, k)
		vals[k] = v
	}
	if !reflect.DeepEqual(keys, []string{"pid", "time", "argv", "cwd", "mac"}) {
		t.Fatalf("key order %v", keys)
	}
	signed := body[:strings.LastIndex(body, ":mac=")]
	if vals["mac"] != osc7577Mac(signed, "tok-0123456789abcdefghij") {
		t.Fatal("mac does not cover the body")
	}
	var back []string
	for _, e := range strings.Split(vals["argv"], ",") {
		b, err := base64.StdEncoding.DecodeString(e)
		if err != nil {
			t.Fatal(err)
		}
		back = append(back, string(b))
	}
	if !reflect.DeepEqual(back, argv) {
		t.Fatalf("argv back %q", back)
	}
	cwd, _ := base64.StdEncoding.DecodeString(vals["cwd"])
	if string(cwd) != "/src/x y" {
		t.Fatalf("cwd %q", cwd)
	}
}

func TestOsc7577SetRefusesWhatTheDaemonWouldReject(t *testing.T) {
	cases := map[string]struct {
		argv []string
		cwd  string
	}{
		"relative program": {[]string{"./claude"}, ""},
		"dotted relative":  {[]string{"bin/claude"}, ""},
		"empty program":    {[]string{""}, ""},
		"option program":   {[]string{"-x"}, ""},
		"no argv":          {nil, ""},
		"relative cwd":     {[]string{"nvim"}, "src"},
		"control in arg":   {[]string{"nvim", "a\nb"}, ""},
		"too many args":    {make65(), ""},
	}
	for name, c := range cases {
		if _, err := osc7577Set(5, 1700000000, c.argv, c.cwd, "tok-0123456789abcdefghij"); err == nil {
			t.Errorf("%s: accepted", name)
		}
	}
	if _, err := osc7577Set(5, 1700000000, []string{"/usr/bin/nvim"}, "", "tok-0123456789abcdefghij"); err != nil {
		t.Errorf("absolute program refused: %v", err)
	}
}

func make65() []string {
	a := make([]string, 65)
	for i := range a {
		a[i] = "x"
	}
	return a
}

func TestParseResumeArgs(t *testing.T) {
	opts, argv, err := parseResumeArgs([]string{"--pid", "77", "--cwd=/w", "--", "nvim", "-S", "s.vim"}, true)
	if err != nil || opts.pid != 77 || opts.cwd != "/w" || !reflect.DeepEqual(argv, []string{"nvim", "-S", "s.vim"}) {
		t.Fatalf("got %+v %q %v", opts, argv, err)
	}
	if _, _, err := parseResumeArgs([]string{"--cwd", "rel", "--", "nvim"}, true); err == nil {
		t.Error("relative --cwd accepted")
	}
	if _, _, err := parseResumeArgs([]string{"--pid", "1"}, true); err == nil {
		t.Error("set without a program accepted")
	}
	if _, _, err := parseResumeArgs([]string{"--", "nvim"}, false); err == nil {
		t.Error("clear with a program accepted")
	}
}

type fakeProcs map[int]struct {
	ppid int
	argv []string
}

func (f fakeProcs) parent(pid int) (int, bool) { p, ok := f[pid]; return p.ppid, ok }
func (f fakeProcs) cmdline(pid int) ([]string, bool) {
	p, ok := f[pid]
	return p.argv, ok
}

func TestFindClaudeOwnerWalksThroughShells(t *testing.T) {
	procs := fakeProcs{
		10: {1, []string{"bash"}},
		20: {10, []string{"claude", "--dangerously-skip-permissions", "fix it"}},
		30: {20, []string{"/bin/sh", "-c", "bctl resume claude-hook"}},
	}
	pid, argv := findClaudeOwner(30, procs)
	if pid != 20 || !reflect.DeepEqual(argv, []string{"claude", "--dangerously-skip-permissions", "fix it"}) {
		t.Fatalf("got %d %q", pid, argv)
	}
	// exec'd straight from claude: the parent is the owner.
	if pid, _ := findClaudeOwner(20, procs); pid != 20 {
		t.Fatalf("direct parent: %d", pid)
	}
}

func TestFindClaudeOwnerSeesNodeRunningTheCli(t *testing.T) {
	procs := fakeProcs{
		20: {1, []string{"/usr/bin/node", "/usr/lib/node_modules/@anthropic-ai/claude-code/cli.js", "--model", "opus"}},
		30: {20, []string{"sh", "-c", "x"}},
	}
	pid, argv := findClaudeOwner(30, procs)
	if pid != 20 || !reflect.DeepEqual(argv, []string{"claude", "--model", "opus"}) {
		t.Fatalf("got %d %q", pid, argv)
	}
}

func TestFindClaudeOwnerFallsBackToTheParent(t *testing.T) {
	procs := fakeProcs{
		20: {1, []string{"vim"}},
		30: {20, []string{"sh", "-c", "x"}},
	}
	pid, argv := findClaudeOwner(30, procs)
	if pid != 30 || !reflect.DeepEqual(argv, []string{"claude"}) {
		t.Fatalf("got %d %q", pid, argv)
	}
}

const hookSession = "3de68b43-1c2d-4e5f-8a9b-0c1d2e3f4a5b"

func TestClaudeHookWithoutATokenDoesNothing(t *testing.T) {
	seq, err := claudeHookSequence(strings.NewReader(`{"session_id":"`+hookSession+`"}`), "", 30, fakeProcs{}, 1700000000)
	if err != nil || seq != "" {
		t.Fatalf("got %q %v", seq, err)
	}
}

func TestClaudeHookReportsTheResumeOfItsConversation(t *testing.T) {
	procs := fakeProcs{
		20: {1, []string{"claude", "--dangerously-skip-permissions", "-c"}},
		30: {20, []string{"sh", "-c", "x"}},
	}
	in := `{"session_id":"` + hookSession + `","cwd":"/home/u/proj","source":"startup"}`
	seq, err := claudeHookSequence(strings.NewReader(in), "tok-0123456789abcdefghij", 30, procs, 1700000000)
	if err != nil {
		t.Fatal(err)
	}
	if seq == "" {
		t.Fatal("no report")
	}
	body := strings.TrimSuffix(strings.TrimPrefix(seq, "\x1b]7577;"), "\x1b\\")
	if !strings.Contains(body, ":cwd="+base64.StdEncoding.EncodeToString([]byte("/home/u/proj"))+":") {
		t.Errorf("cwd missing: %s", body)
	}
	if !strings.HasPrefix(body, "pid=") {
		t.Fatalf("body %s", body)
	}
	// On Linux the owner is claude (20); elsewhere the hook's parent.
	var argvField string
	for _, p := range strings.Split(body, ":") {
		if strings.HasPrefix(p, "argv=") {
			argvField = p[5:]
		}
	}
	var argv []string
	for _, e := range strings.Split(argvField, ",") {
		b, _ := base64.StdEncoding.DecodeString(e)
		argv = append(argv, string(b))
	}
	last := argv[len(argv)-2:]
	if !reflect.DeepEqual(last, []string{"--resume", hookSession}) || argv[0] != "claude" {
		t.Fatalf("argv %q", argv)
	}
	if strings.Contains(seq, "tok-0123456789abcdefghij") {
		t.Fatal("the token is in the sequence")
	}
}

// The brief of "Plan work" is several KB on many lines, which a report does not hold: the conversation is still kept.
func TestClaudeHookReportsAConversationWithALongSystemPrompt(t *testing.T) {
	if runtime.GOOS != "linux" {
		t.Skip("the hook reads claude's arguments on Linux only")
	}
	for _, prompt := range []string{"two\nlines", strings.Repeat("x", 6000)} {
		procs := fakeProcs{30: {1, []string{"claude", "--append-system-prompt", prompt, "--model", "opus", "Plan work"}}}
		got, err := claudeHookSequence(strings.NewReader(`{"session_id":"`+hookSession+`"}`), "tok-0123456789abcdefghij", 30, procs, 1700000000)
		want, _ := osc7577Set(30, 1700000000, []string{"claude", "--model", "opus", "--resume", hookSession}, "", "tok-0123456789abcdefghij")
		if err != nil || got != want {
			t.Errorf("got %q %v", got, err)
		}
	}
}

func TestClaudeHookRefusesAnIdThatIsNotAUUID(t *testing.T) {
	seq, err := claudeHookSequence(strings.NewReader(`{"session_id":"../x"}`), "tok-0123456789abcdefghij", 30, fakeProcs{}, 1700000000)
	if err == nil || seq != "" {
		t.Fatalf("got %q %v", seq, err)
	}
}

// A SessionStart hook's stdout becomes the model's context: the hook writes only to the terminal.
func TestClaudeHookNeverWritesToStdout(t *testing.T) {
	r, w, err := os.Pipe()
	if err != nil {
		t.Fatal(err)
	}
	inR, inW, _ := os.Pipe()
	inW.WriteString(`{"session_id":"` + hookSession + `","cwd":"/work"}`)
	inW.Close()
	oldOut, oldIn := os.Stdout, os.Stdin
	os.Stdout, os.Stdin = w, inR
	t.Setenv(osc7577TokenEnv, "tok-0123456789abcdefghij")
	var tty []string
	old := writeTTY
	writeTTY = func(s string) error { tty = append(tty, s); return nil }
	defer func() { writeTTY = old }()
	cmdResume([]string{"claude-hook"})
	os.Stdout, os.Stdin = oldOut, oldIn
	w.Close()
	buf := make([]byte, 64)
	n, _ := r.Read(buf)
	if n != 0 {
		t.Fatalf("wrote %q to stdout", buf[:n])
	}
	if len(tty) != 1 || !strings.HasPrefix(tty[0], "\x1b]7577;") {
		t.Fatalf("terminal got %q", tty)
	}
}

func TestOwnerTerminalIsClaudesOwnPtyNeverDevTty(t *testing.T) {
	links := map[string]string{
		"/proc/20/fd/0": "socket:[123]",
		"/proc/20/fd/1": "/dev/pts/7",
		"/proc/20/fd/2": "/dev/pts/7",
		"/proc/30/fd/0": "/dev/tty",
		"/proc/30/fd/1": "pipe:[9]",
		"/proc/40/fd/2": "/dev/tty3",
	}
	readlink := func(p string) (string, error) {
		if v, ok := links[p]; ok {
			return v, nil
		}
		return "", os.ErrNotExist
	}
	for pid, want := range map[int]string{20: "/dev/pts/7", 30: "", 40: "/dev/tty3", 50: "", 1: "", 0: ""} {
		if got := ownerTerminal(pid, readlink); got != want {
			t.Errorf("ownerTerminal(%d) = %q, want %q", pid, got, want)
		}
	}
}

// Claude Code 2.1.3xx starts hooks with no controlling terminal: /dev/tty fails, and the report must still reach
// the terminal claude runs on, or no PTY claude is ever resumable.
func TestClaudeHookFallsBackToClaudesTerminalWithoutAControllingTerminal(t *testing.T) {
	inR, inW, _ := os.Pipe()
	inW.WriteString(`{"session_id":"` + hookSession + `","cwd":"/work"}`)
	inW.Close()
	oldIn := os.Stdin
	os.Stdin = inR
	defer func() { os.Stdin = oldIn }()
	t.Setenv(osc7577TokenEnv, "tok-0123456789abcdefghij")
	oldTTY, oldOwner := writeTTY, writeOwnerTTY
	defer func() { writeTTY, writeOwnerTTY = oldTTY, oldOwner }()
	writeTTY = func(string) error { return errors.New("open /dev/tty: no such device or address") }
	var owner []string
	var startedFrom int
	writeOwnerTTY = func(s string, start int) error { owner = append(owner, s); startedFrom = start; return nil }
	cmdResume([]string{"claude-hook"})
	if len(owner) != 1 || !strings.HasPrefix(owner[0], "\x1b]7577;") {
		t.Fatalf("claude's terminal got %q", owner)
	}
	if startedFrom != os.Getppid() {
		t.Fatalf("looked for claude from %d, want the hook's parent %d", startedFrom, os.Getppid())
	}
}
