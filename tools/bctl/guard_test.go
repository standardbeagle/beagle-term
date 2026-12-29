package main

import (
	"bytes"
	"context"
	"encoding/json"
	"errors"
	"fmt"
	"os"
	"os/exec"
	"path/filepath"
	"runtime"
	"strings"
	"testing"
	"time"
)

func guardTool(t *testing.T, dir, name string) string {
	t.Helper()
	p := filepath.Join(dir, name)
	if err := os.WriteFile(p, []byte("#!/bin/sh\n"), 0o755); err != nil {
		t.Fatal(err)
	}
	return p
}

func TestGuardFindsTheRealToolPastTheShims(t *testing.T) {
	shims, bin := t.TempDir(), t.TempDir()
	guardTool(t, shims, "go")
	real := guardTool(t, bin, "go")
	path := shims + string(os.PathListSeparator) + bin
	if got := guardFindReal("go", path, shims); got != real {
		t.Fatalf("got %q, want %q", got, real)
	}
	if got := guardFindReal("go", shims, shims); got != "" {
		t.Fatalf("only the shim on PATH: got %q, want nothing", got)
	}
}

func TestGuardFindsTheToolItselfPastOtherWrappers(t *testing.T) {
	root := t.TempDir()
	put := func(dir, text string) string {
		p := filepath.Join(root, dir, "go")
		if err := os.MkdirAll(filepath.Dir(p), 0o755); err != nil {
			t.Fatal(err)
		}
		if err := os.WriteFile(p, []byte(text), 0o755); err != nil {
			t.Fatal(err)
		}
		return p
	}
	shims := []string{
		put("guard", "#!/bin/sh\n"),
		put("tman/shims", "#!/bin/sh\n"),                                    // tman's, by its directory
		put("copied", "#!/usr/bin/env bash\nexport TMAN_SHIM_PASS=x\n"),     // tman's, put elsewhere
		put("other-instance", "#!/bin/sh\n# BeagleTerm's hub step guard\n"), // another instance's guard
	}
	own := put("wrapped", "#!/bin/sh\nexec /opt/go/bin/go \"$@\"\n") // a version manager's script is the tool
	var dirs []string
	for _, p := range append(shims, own) {
		dirs = append(dirs, filepath.Dir(p))
	}
	path := strings.Join(dirs, string(os.PathListSeparator))
	if got := guardFindReal("go", path, dirs[0]); got != shims[1] {
		t.Fatalf("real %q, want the next on PATH %q", got, shims[1])
	}
	if got := guardFindBare("go", path, dirs[0]); got != own {
		t.Fatalf("bare %q, want %q", got, own)
	}
}

type guardCall struct {
	argv     []string
	ran      bool
	failOpen error
}

func guardHarness(t *testing.T, answer *guardAnswer, askErr error) (int, *guardCall, map[string]any, string) {
	t.Helper()
	shims, bin := t.TempDir(), t.TempDir()
	guardTool(t, shims, "go")
	real := guardTool(t, bin, "go")
	tman := guardTool(t, bin, "tman")
	env := map[string]string{"PATH": shims + string(os.PathListSeparator) + bin, guardDirEnv: shims}
	var asked map[string]any
	call := &guardCall{}
	var stderr bytes.Buffer
	code := guardRun("go", []string{"test", "./..."}, func(k string) string { return env[k] },
		func(p map[string]any) (*guardAnswer, error) { asked = p; return answer, askErr },
		func(argv []string, _ []string) error { call.argv, call.ran = argv, true; return nil },
		func(_ string, err error) { call.failOpen = err }, &stderr)
	if asked != nil && (asked["real"] != real || asked["bare"] != real || asked["tman"] != tman || asked["tool"] != "go") {
		t.Fatalf("asked %v: want the real go %q and tman %q", asked, real, tman)
	}
	return code, call, asked, stderr.String()
}

func TestGuardExecsWhatTheDaemonAnswers(t *testing.T) {
	code, call, _, _ := guardHarness(t, &guardAnswer{Action: "capped", Exec: []string{"/t/tman", "run", "--queue", "hub-steps", "--", "/b/go", "test"}}, nil)
	if code != 0 || !call.ran || strings.Join(call.argv, " ") != "/t/tman run --queue hub-steps -- /b/go test" {
		t.Fatalf("code %d, ran %v %v", code, call.ran, call.argv)
	}
}

func TestGuardPrintsARefusalAndRunsNothing(t *testing.T) {
	exit := 126
	code, call, _, stderr := guardHarness(t, &guardAnswer{Action: "refuse", Message: "run it elsewhere: build-elsewhere 'go test ./...'", ExitCode: &exit}, nil)
	if code != 126 || call.ran || !strings.Contains(stderr, "build-elsewhere 'go test ./...'") {
		t.Fatalf("code %d, ran %v, stderr %q", code, call.ran, stderr)
	}
}

func TestGuardRunsTheToolWhenNoDaemonAnswers(t *testing.T) {
	code, call, asked, _ := guardHarness(t, nil, errors.New("no daemon"))
	if code != 0 || !call.ran || len(call.argv) != 3 || filepath.Base(call.argv[0]) != "go" || call.argv[1] != "test" {
		t.Fatalf("code %d, ran %v %v", code, call.ran, call.argv)
	}
	if asked == nil {
		t.Fatal("the daemon was never asked")
	}
	if call.failOpen == nil || call.failOpen.Error() != "no daemon" {
		t.Fatalf("a step run without the daemon's answer must be logged; logged %v", call.failOpen)
	}
}

func TestGuardLogsNothingWhenTheDaemonAnswers(t *testing.T) {
	_, call, _, _ := guardHarness(t, &guardAnswer{Action: "run", Exec: []string{"/b/go", "test"}}, nil)
	if call.failOpen != nil {
		t.Fatalf("answered, yet logged %v", call.failOpen)
	}
}

func TestGuardFailOpenLogIsOneJSONLineAndBounded(t *testing.T) {
	dir := t.TempDir()
	at := time.Date(2026, 12, 21, 6, 0, 0, 0, time.UTC)
	if err := guardLogFailOpen(dir, "go", []string{"test", "./..."}, errors.New("the session server did not answer"), at, 1<<20); err != nil {
		t.Fatal(err)
	}
	raw, err := os.ReadFile(filepath.Join(dir, guardFailOpenLog))
	if err != nil {
		t.Fatal(err)
	}
	var line map[string]any
	if err := json.Unmarshal(bytes.TrimSpace(raw), &line); err != nil || bytes.Count(raw, []byte("\n")) != 1 {
		t.Fatalf("want one JSON line, got %q (%v)", raw, err)
	}
	if line["tool"] != "go" || line["step"] != "test" || line["error"] != "the session server did not answer" || line["at"] != "2026-12-21T06:00:00Z" {
		t.Fatalf("line %v", line)
	}
	// past the bound the file is moved aside whole (one older generation), never truncated in place
	for i := 0; i < 50; i++ {
		if err := guardLogFailOpen(dir, "go", []string{"test"}, errors.New("x"), at, 512); err != nil {
			t.Fatal(err)
		}
	}
	fi, err := os.Stat(filepath.Join(dir, guardFailOpenLog))
	if err != nil || fi.Size() > 512+256 {
		t.Fatalf("live log %v bytes (%v): want it bounded", fi.Size(), err)
	}
	if _, err := os.Stat(filepath.Join(dir, guardFailOpenLog+".1")); err != nil {
		t.Fatalf("the older generation is kept: %v", err)
	}
}

// ---- the guard and tman's shim on one PATH: a step runs once, whoever is asked first ---------------------------------

// guardChainShim models tman's PATH shim (tman-wrap.sh): it hands the step to the next tool on PATH that is not itself, a
// `test` through `tman run`, and notes in TMAN_SHIM_PASS whom it handed to, under its pid, or "run" for the child of its
// own `tman run`. With GUARD_TEST_FORGETS it keeps no such note, as before 2026-12-22. It gives up after a dozen starts, so
// a loop fails the test instead of hanging it.
const guardChainShim = `#!/bin/sh
echo x >> "$GUARD_TEST_DIR/shim-starts"
[ "$(wc -l < "$GUARD_TEST_DIR/shim-starts")" -le 12 ] || { echo "the step goes round" >&2; exit 98; }
[ -z "$GUARD_TEST_FORGETS" ] || unset TMAN_SHIM_PASS
tool=${0##*/} skip=":${0%/*}:" back=
case "${TMAN_SHIM_PASS:-}" in "$$ $tool "*) back=exec ;; "run $tool "*) back=run ;; esac
[ -z "$back" ] || skip=":${TMAN_SHIM_PASS#* * }:"
unset TMAN_SHIM_PASS
real= IFS=:
for d in $PATH; do
    case "$skip" in *":$d:"*) continue ;; esac
    if [ -x "$d/$tool" ]; then real=$d/$tool; break; fi
done
unset IFS
[ -n "$real" ] || exit 127
passed="$tool ${skip#:}${real%/*}"
if [ "$back" != run ] && [ "$1" = test ]; then
    export TMAN_SHIM_PASS="run $passed"
    exec tman run -- "$real" "$@"
fi
[ "$back" = run ] || export TMAN_SHIM_PASS="$$ $passed"
exec "$real" "$@"
`

// guardChainTman models `tman run [options] -- cmd`: the command is its child, under a pid of its own.
const guardChainTman = `#!/bin/sh
while [ "$1" != -- ]; do shift; done
shift
GUARD_TEST_IN_TMAN=1 "$@"
exit $?
`

// TestGuardClientProcess is not a test: the guard shim of guardChain runs this test binary as `bctl guard run`, with the
// daemon's answer modelled from GUARD_TEST_DAEMON.
func TestGuardClientProcess(t *testing.T) {
	daemon := os.Getenv("GUARD_TEST_DAEMON")
	if daemon == "" {
		t.Skip("run by guardChain's shim only")
	}
	args := os.Args
	for len(args) > 0 && args[0] != "--" {
		args = args[1:]
	}
	ask := func(p map[string]any) (*guardAnswer, error) {
		real := p["real"].(string)
		bare, ok := p["bare"].(string)
		if !ok || daemon == "older" { // a daemon from before bare
			bare = real
		}
		step := p["args"].([]string)
		capped := append([]string{p["tman"].(string), "run", "--queue", "hub-steps", "--", bare}, step...)
		inTman := os.Getenv("GUARD_TEST_IN_TMAN") != ""
		switch {
		case daemon == "none":
			return nil, errors.New("no daemon")
		case daemon == "caps-always" || daemon == "older": // it does not see the `tman run` above the step
			return &guardAnswer{Action: "capped", Exec: capped}, nil
		case inTman:
			return &guardAnswer{Action: "run", Exec: append([]string{bare}, step...)}, nil
		case daemon == "agent":
			return &guardAnswer{Action: "capped", Exec: capped}, nil
		default: // the user's step
			return &guardAnswer{Action: "run", Exec: append([]string{real}, step...)}, nil
		}
	}
	os.Exit(guardRun(args[1], args[2:], os.Getenv, ask, guardExec, func(string, error) {}, os.Stderr))
}

func TestGuardAndTmanShimRunAStepExactlyOnce(t *testing.T) {
	if runtime.GOOS == "windows" {
		t.Skip("the guard's shims are sh scripts")
	}
	self, err := os.Executable()
	if err != nil {
		t.Fatal(err)
	}
	for _, first := range []string{"guard", "shim"} {
		for _, daemon := range []string{"agent", "user", "caps-always", "older", "none"} {
			for _, step := range []string{"vet", "test"} {
				for _, forgets := range []string{"", "1"} {
					t.Run(fmt.Sprintf("%s first/%s/%s/forgets=%s", first, daemon, step, forgets), func(t *testing.T) {
						root := t.TempDir()
						guard, shims, bin := filepath.Join(root, "hub-guard"), filepath.Join(root, "tman", "shims"), filepath.Join(root, "bin")
						for p, text := range map[string]string{
							filepath.Join(guard, "go"): "#!/bin/sh\nexec '" + self + "' -test.run='^TestGuardClientProcess$' -- go \"$@\"\n",
							filepath.Join(shims, "go"): guardChainShim,
							filepath.Join(bin, "tman"): guardChainTman,
							filepath.Join(bin, "go"):   "#!/bin/sh\necho \"$*\" >> \"$GUARD_TEST_DIR/go-runs\"\n",
						} {
							if err := os.MkdirAll(filepath.Dir(p), 0o755); err != nil {
								t.Fatal(err)
							}
							if err := os.WriteFile(p, []byte(text), 0o755); err != nil {
								t.Fatal(err)
							}
						}
						dirs := []string{guard, shims, shims, shims} // the hub's PATH names the shims hundreds of times
						if first == "shim" {
							dirs = []string{shims, guard, shims, shims}
						}
						path := strings.Join(append(dirs, bin, "/usr/bin", "/bin"), ":")
						ctx, cancel := context.WithTimeout(context.Background(), 30*time.Second)
						defer cancel()
						cmd := exec.CommandContext(ctx, filepath.Join(dirs[0], "go"), step, ".")
						cmd.Env = []string{"PATH=" + path, guardDirEnv + "=" + guard, "HOME=" + root,
							"GUARD_TEST_DIR=" + root, "GUARD_TEST_DAEMON=" + daemon, "GUARD_TEST_FORGETS=" + forgets}
						cmd.WaitDelay = time.Second
						out, err := cmd.CombinedOutput()
						runs, _ := os.ReadFile(filepath.Join(root, "go-runs"))
						if err != nil || string(runs) != step+" .\n" {
							t.Fatalf("the real go ran with %q (want once, %q): %v\n%s", runs, step+" .", err, out)
						}
					})
				}
			}
		}
	}
}
