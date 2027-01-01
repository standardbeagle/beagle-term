package main

import (
	"bytes"
	"errors"
	"os"
	"os/exec"
	"path/filepath"
	"reflect"
	"runtime"
	"strings"
	"testing"
)

// The test binary stands in for both halves: as <root>/agent-shim/codex/codex it is the shim, and as another folder's codex it
// is the agent, which says what it was given and exits with 7.
func TestMain(m *testing.M) {
	if self, err := os.Executable(); err == nil {
		if os.Getenv("SHIM_TEST_AGENT") != "" && !isShim(self) {
			if os.Getenv("SHIM_TEST_WRAPPER") != "" && findOnPath() != "" {
				_, _ = os.Stdout.WriteString("the shim again")
				os.Exit(1)
			}
			_, _ = os.Stdout.WriteString(strings.Join(os.Args[1:], "\n"))
			_, _ = os.Stderr.WriteString("to stderr")
			os.Exit(7)
		}
		if isShim(self) {
			main()
		}
	}
	os.Exit(m.Run())
}

// findOnPath is a shim of this program's name on its PATH: what a wrapper that starts the next one would find.
func findOnPath() string {
	name := programName(os.Args[0])
	for _, dir := range filepath.SplitList(os.Getenv("PATH")) {
		if file := filepath.Join(dir, exe(name)); isProgram(file) && isShim(file) {
			return file
		}
	}
	return ""
}

func exe(name string) string {
	if runtime.GOOS == "windows" {
		return name + ".exe"
	}
	return name
}

func put(t *testing.T, from, to string) string {
	t.Helper()
	if err := os.MkdirAll(filepath.Dir(to), 0o755); err != nil {
		t.Fatal(err)
	}
	data := []byte("x")
	if from != "" {
		var err error
		if data, err = os.ReadFile(from); err != nil {
			t.Fatal(err)
		}
	}
	if err := os.WriteFile(to, data, 0o755); err != nil {
		t.Fatal(err)
	}
	return to
}

// payload is a session server's folder with the shim of name in it.
func payload(t *testing.T, name string) (root, shim string) {
	t.Helper()
	self, err := os.Executable()
	if err != nil {
		t.Fatal(err)
	}
	root, err = filepath.EvalSymlinks(t.TempDir())
	if err != nil {
		t.Fatal(err)
	}
	put(t, "", filepath.Join(root, exe("bctl")))
	put(t, "", filepath.Join(root, "agent-plugin", "beagleterm", ".mcp.json"))
	return root, put(t, self, filepath.Join(root, shimDirName, name, exe(name)))
}

func start(t *testing.T, shim string, path []string, token string, args ...string) (out, errOut string, code int) {
	t.Helper()
	cmd := exec.Command(shim, args...)
	cmd.Env = []string{"SHIM_TEST_AGENT=1", "SHIM_TEST_WRAPPER=" + os.Getenv("SHIM_TEST_WRAPPER"), "BEAGLE_PROCESS_TOKEN=" + token, "PATH=" + strings.Join(path, string(os.PathListSeparator)),
		"SystemRoot=" + os.Getenv("SystemRoot")}
	var o, e bytes.Buffer
	cmd.Stdout, cmd.Stderr = &o, &e
	err := cmd.Run()
	var exit *exec.ExitError
	if err != nil && !errors.As(err, &exit) {
		t.Fatal(err)
	}
	return o.String(), e.String(), cmd.ProcessState.ExitCode()
}

// Two BeagleTerms' shims stand before the real program: each is passed over, and the user's arguments and the exit code go through.
func TestTheRealProgramRunsOnceWithTheToolsAndTheUsersArguments(t *testing.T) {
	root, shim := payload(t, "codex")
	_, other := payload(t, "codex")
	self, _ := os.Executable()
	real := put(t, self, filepath.Join(t.TempDir(), exe("codex")))
	path := []string{filepath.Dir(other), filepath.Dir(shim), filepath.Dir(real)}
	user := []string{"exec", `say "hi" & 50% | more`, ""}

	out, errOut, code := start(t, shim, path, "secret-token", user...)
	if code != 7 || errOut != "to stderr" {
		t.Fatalf("exit %d, stderr %q", code, errOut)
	}
	got := strings.Split(out, "\n")
	if len(got) != 6+len(user) || !reflect.DeepEqual(got[6:], user) {
		t.Fatalf("the user's arguments changed: %q", got)
	}
	if got[1] != "mcp_servers.beagleterm.command='"+filepath.Join(root, exe("bctl"))+"'" {
		t.Errorf("command: %s", got[1])
	}
	if !strings.Contains(got[5], "'BEAGLE_PROCESS_TOKEN'") || strings.Contains(out, "secret-token") {
		t.Errorf("the token is named, never valued: %s", got[5])
	}

	// Outside a BeagleTerm terminal nothing is added.
	if out, _, _ := start(t, shim, path, "", user...); out != strings.Join(user, "\n") {
		t.Errorf("without a token: %q", out)
	}
	if _, errOut, code := start(t, shim, path[:2], "secret-token"); code != 127 || !strings.Contains(errOut, "codex: command not found") {
		t.Errorf("no real program: exit %d, %q", code, errOut)
	}
}

func TestNothingIsHandedOverWhereItIsSwitchedOffOrMissing(t *testing.T) {
	root, shim := payload(t, "codex")
	env := map[string]string{"BEAGLE_PROCESS_TOKEN": "t"}
	getenv := func(k string) string { return env[k] }
	if _, ok := toolsFor(shim, getenv); !ok {
		t.Fatal("not handed over")
	}
	env["BEAGLE_AGENT_PLUGIN"] = " OFF "
	if _, ok := toolsFor(shim, getenv); ok {
		t.Error("handed over although it is switched off")
	}
	delete(env, "BEAGLE_AGENT_PLUGIN")
	if err := os.Remove(filepath.Join(root, exe("bctl"))); err != nil {
		t.Fatal(err)
	}
	if _, ok := toolsFor(shim, getenv); ok {
		t.Error("handed over without bctl")
	}
}

func TestArgumentsOfEachAgent(t *testing.T) {
	dir := t.TempDir()
	tl := tools{bctl: "/b/bctl", plugin: "/p"}
	pi := put(t, "", filepath.Join(dir, "node_modules", "pi-coding-agent", "dist", "cli.js"))
	ext := []string{"--with-extension", "beagleterm:bctl mcp"}
	skills := []string{"--skill", filepath.Join("/p", "skills")}
	for _, c := range []struct {
		agent, real string
		in, want    []string
	}{
		{"copilot", "", []string{"-p", "hi"}, []string{"--additional-mcp-config", "@" + filepath.Join("/p", ".mcp.json"), "-p", "hi"}},
		{"goose", "", []string{"session", "--debug"}, append([]string{"session"}, append(ext, "--debug")...)},
		{"goose", "", []string{"run", "-t", "hi"}, append([]string{"run"}, append(ext, "-t", "hi")...)},
		{"goose", "", []string{"session", "list"}, []string{"session", "list"}},
		{"goose", "", []string{"configure"}, []string{"configure"}},
		{"goose", "", nil, nil},
		{"pi", pi, []string{"hi"}, append(append([]string{}, skills...), "hi")},
		{"pi", pi, []string{"install", "x"}, []string{"install", "x"}},
		{"pi", "/usr/bin/pi", []string{"100"}, []string{"100"}},
	} {
		if got := shimmed[c.agent](tl, c.real, c.in); !reflect.DeepEqual(got, c.want) {
			t.Errorf("%s %q: got %q, want %q", c.agent, c.in, got, c.want)
		}
	}
}

func TestTomlStringKeepsEveryPath(t *testing.T) {
	for in, want := range map[string]string{`C:\Users\A B\bctl.exe`: `'C:\Users\A B\bctl.exe'`, `/home/o'neil/"x"\bctl`: `"/home/o'neil/\"x\"\\bctl"`} {
		if got := tomlString(in); got != want {
			t.Errorf("%s: %s", in, got)
		}
	}
}

// npm's and pnpm's .cmd files are not run by cmd.exe, which would read a prompt's quotes and % again.
func TestANodeCommandIsRunByNodeItself(t *testing.T) {
	dir := t.TempDir()
	script := put(t, "", filepath.Join(dir, "node_modules", "@openai", "codex", "bin", "codex.js"))
	node := put(t, "", filepath.Join(dir, "node.exe"))
	for name, line := range map[string]string{
		"npm.cmd":  `endLocal & goto #_undefined_# 2>NUL || title %COMSPEC% & "%_prog%"  "%dp0%\node_modules\@openai\codex\bin\codex.js" %*`,
		"pnpm.cmd": `  "%~dp0\node.exe"  "%~dp0\node_modules\@openai\codex\bin\codex.js" %*`,
	} {
		cmd := filepath.Join(dir, name)
		if err := os.WriteFile(cmd, []byte("@ECHO off\r\n"+line+"\r\n"), 0o755); err != nil {
			t.Fatal(err)
		}
		program, args := throughNode(cmd, []string{"a & b"})
		if program != node || !reflect.DeepEqual(args, []string{script, "a & b"}) {
			t.Errorf("%s: %s %q", name, program, args)
		}
	}
	other := filepath.Join(dir, "other.cmd")
	if err := os.WriteFile(other, []byte("@call something %*\r\n"), 0o755); err != nil {
		t.Fatal(err)
	}
	if program, args := throughNode(other, []string{"x"}); program != other || len(args) != 1 {
		t.Errorf("another .cmd file: %s %q", program, args)
	}
}

// A version manager's codex starts the next codex on PATH: that must not be the shim, and other agents' shims stay.
func TestAWrapperDoesNotFindTheShimAgain(t *testing.T) {
	t.Setenv("SHIM_TEST_WRAPPER", "1")
	root, shim := payload(t, "codex")
	self, _ := os.Executable()
	wrapper := put(t, self, filepath.Join(t.TempDir(), exe("codex")))
	out, _, code := start(t, shim, []string{filepath.Dir(shim), filepath.Dir(wrapper)}, "secret", "hi")
	if code != 7 || !strings.HasSuffix(out, "hi") {
		t.Fatalf("exit %d, %q", code, out)
	}
	other := put(t, self, filepath.Join(root, shimDirName, "pi", exe("pi")))
	path := strings.Join([]string{filepath.Dir(shim), filepath.Dir(other), "/usr/bin"}, string(os.PathListSeparator))
	if got, want := pathWithout("codex", path), strings.Join([]string{filepath.Dir(other), "/usr/bin"}, string(os.PathListSeparator)); got != want {
		t.Errorf("%s, not %s", got, want)
	}
}

func TestABatchFileIsNotGivenWhatCmdWouldRead(t *testing.T) {
	for _, c := range []struct {
		program, arg string
		reads        bool
	}{
		{`C:\x\codex.cmd`, `x" & calc & "`, true}, {`C:\x\codex.BAT`, "100%", true}, {`C:\x\codex.cmd`, "fix the tests", false},
		{`C:\x\codex.exe`, `x" & calc`, false}, {"/usr/bin/codex", "a & b", false},
	} {
		if got := cmdReads(c.program, []string{c.arg}); got != c.reads {
			t.Errorf("%s %q: %v", c.program, c.arg, got)
		}
	}
}

// BeagleTerm's own path may hold what cmd.exe reads (a user called O'Brien): the agent starts all the same, without the tools.
func TestWhatTheShimAddsNeverStopsTheAgent(t *testing.T) {
	cmd := filepath.Join(t.TempDir(), "codex.cmd")
	with := withCodex(tools{bctl: `C:\Users\O'Brien\bctl.exe`}, cmd, []string{"hi"})
	if program, args := startOf(cmd, []string{"hi"}, with); program != cmd || !reflect.DeepEqual(args, []string{"hi"}) {
		t.Errorf("%s %q", program, args)
	}
	with = withCodex(tools{bctl: `C:\Users\sam\bctl.exe`}, cmd, []string{"hi"})
	if _, args := startOf(cmd, []string{"hi"}, with); !reflect.DeepEqual(args, with) {
		t.Errorf("%q", args)
	}
}
