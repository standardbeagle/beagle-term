package main

import (
	"crypto/sha256"
	"encoding/base64"
	"encoding/hex"
	"encoding/json"
	"errors"
	"fmt"
	"io"
	"os"
	"path/filepath"
	"regexp"
	"runtime"
	"strconv"
	"strings"
	"time"
)

// cmdResume implements `bctl resume set|clear|claude-hook` — OSC 7577, program resume
// (https://www.superlogical.com/rex/docs/build/program-resume.md). A report tells the terminal how to
// start a program again after the session server restarts; the daemon judges it (owner, MAC, time,
// fields) and keeps the record. This side only writes the sequence to the controlling terminal.
//
// The token ($OSC7577_TOKEN) is a secret: it is used for the MAC and never printed, logged or put
// in an error. With no token the terminal does not offer resume, and every verb does nothing and
// succeeds (unless --strict), so a hook installed everywhere is harmless outside BeagleTerm.
func cmdResume(args []string) {
	const usage = "Usage: bctl resume set [--pid N] [--cwd DIR] [--strict] -- PROGRAM [ARGS...]\n" +
		"       bctl resume clear [--pid N] [--strict]\n" +
		"       bctl resume claude-hook [--debug]   (a Claude Code SessionStart hook; reads its JSON on stdin)"
	if len(args) == 0 {
		fatal(usage)
	}
	switch args[0] {
	case "set", "clear":
		opts, argv, err := parseResumeArgs(args[1:], args[0] == "set")
		if err != nil {
			fatal(err.Error() + "\n" + usage)
		}
		token := os.Getenv(osc7577TokenEnv)
		if token == "" {
			if opts.strict {
				fatal("this terminal offers no program resume (OSC7577_TOKEN is not set)")
			}
			return
		}
		var seq string
		if args[0] == "set" {
			seq, err = osc7577Set(opts.pid, time.Now().Unix(), argv, opts.cwd, token)
		} else {
			seq, err = osc7577Clear(opts.pid, time.Now().Unix(), token)
		}
		if err != nil {
			fatal(err.Error())
		}
		if err := writeTTY(seq); err != nil {
			if opts.strict {
				fatal("could not write to the terminal: " + err.Error())
			}
		}
	case "claude-hook":
		debug := hasFlag(args[1:], "--debug")
		var errOut io.Writer = io.Discard
		if debug {
			errOut = os.Stderr
		}
		// Always succeeds and never writes to stdout: a SessionStart hook's stdout becomes the
		// model's context.
		seq, err := claudeHookSequence(os.Stdin, os.Getenv(osc7577TokenEnv), os.Getppid(), procReader{}, time.Now().Unix())
		if err != nil {
			fmt.Fprintln(errOut, "bctl resume claude-hook:", err)
			return
		}
		if seq == "" {
			return
		}
		if err := writeTTY(seq); err != nil {
			// Claude Code starts its hooks with no controlling terminal (2.1.3xx: a session of their own, stdin a
			// socket), so /dev/tty fails with ENXIO and the report never reached the terminal — no PTY claude was
			// resumable. Claude's own stdio still is the terminal: the report goes there.
			if ownerErr := writeOwnerTTY(seq, os.Getppid()); ownerErr != nil {
				fmt.Fprintln(errOut, "bctl resume claude-hook: could not write to the terminal:", err, "; nor to claude's:", ownerErr)
			}
		}
	default:
		fatal(usage)
	}
}

const (
	osc7577TokenEnv = "OSC7577_TOKEN"
	// The daemon keeps sequences up to this many bytes, opener and terminator included (Osc7577.Limit).
	osc7577Limit   = 8192
	osc7577MaxArgs = 64
)

type resumeOpts struct {
	pid    int
	cwd    string
	strict bool
}

// parseResumeArgs reads `[--pid N] [--cwd DIR] [--strict] [-- PROGRAM ARGS...]`. For set, the argv
// after `--` (or the first non-option word) is required.
func parseResumeArgs(args []string, set bool) (resumeOpts, []string, error) {
	opts := resumeOpts{pid: os.Getppid()}
	i := 0
loop:
	for ; i < len(args); i++ {
		a := args[i]
		switch {
		case a == "--":
			i++
			break loop
		case a == "--strict":
			opts.strict = true
		case a == "--pid" || a == "--cwd":
			if i+1 >= len(args) {
				return opts, nil, fmt.Errorf("%s needs a value", a)
			}
			if err := setResumeOpt(&opts, a, args[i+1]); err != nil {
				return opts, nil, err
			}
			i++
		case strings.HasPrefix(a, "--pid=") || strings.HasPrefix(a, "--cwd="):
			k, v, _ := strings.Cut(a, "=")
			if err := setResumeOpt(&opts, k, v); err != nil {
				return opts, nil, err
			}
		case strings.HasPrefix(a, "-"):
			return opts, nil, fmt.Errorf("unknown option %s", a)
		default:
			break loop
		}
	}
	argv := args[i:]
	if !set {
		if len(argv) > 0 {
			return opts, nil, errors.New("clear takes no program")
		}
		return opts, nil, nil
	}
	if len(argv) == 0 {
		return opts, nil, errors.New("set needs the program to resume, after --")
	}
	if opts.cwd != "" && !strings.HasPrefix(opts.cwd, "/") {
		return opts, nil, errors.New("--cwd must be an absolute path")
	}
	return opts, argv, nil
}

func setResumeOpt(opts *resumeOpts, key, value string) error {
	switch key {
	case "--pid":
		n, err := strconv.Atoi(value)
		if err != nil || n <= 0 {
			return fmt.Errorf("--pid must be a positive number")
		}
		opts.pid = n
	case "--cwd":
		opts.cwd = value
	}
	return nil
}

// isResumeCommand is the daemon's rule for argv[0] (Osc7577.IsCommand): an absolute path, or a bare
// name — not empty, not an option, not "." or "..", no path separator. A relative path is refused:
// it would mean something else in whatever directory the resume runs in.
func isResumeCommand(s string) bool {
	if strings.HasPrefix(s, "/") {
		return true
	}
	return s != "" && s[0] != '-' && s != "." && s != ".." && !strings.ContainsAny(s, `/\`)
}

// hasControl reports a C0, DEL or C1 control character, which the daemon refuses in a decoded field.
func hasControl(s string) bool {
	for _, r := range s {
		if r < 0x20 || (r >= 0x7f && r <= 0x9f) {
			return true
		}
	}
	return false
}

// osc7577Mac is sha256(body + ":" + token) in lowercase hex — a plain hash, not an HMAC (the spec's).
func osc7577Mac(body, token string) string {
	sum := sha256.Sum256([]byte(body + ":" + token))
	return hex.EncodeToString(sum[:])
}

func osc7577Frame(body, token string) (string, error) {
	seq := "\x1b]7577;" + body + ":mac=" + osc7577Mac(body, token) + "\x1b\\"
	if len(seq) > osc7577Limit {
		return "", fmt.Errorf("the report is %d bytes; the terminal keeps at most %d (send clear instead)", len(seq), osc7577Limit)
	}
	return seq, nil
}

// osc7577Set is the whole sequence that records argv (and cwd) for pid. Keys in the spec's order:
// pid, time, argv, cwd, mac. Each argument is one standard, padded base64 element — never a line.
func osc7577Set(pid int, now int64, argv []string, cwd, token string) (string, error) {
	if pid <= 0 {
		return "", errors.New("pid must be positive")
	}
	if len(argv) == 0 || !isResumeCommand(argv[0]) {
		return "", errors.New("the program must be a bare command name or an absolute path (a relative path is refused)")
	}
	if len(argv) > osc7577MaxArgs {
		return "", fmt.Errorf("at most %d arguments", osc7577MaxArgs)
	}
	enc := make([]string, len(argv))
	for i, a := range argv {
		if hasControl(a) {
			return "", errors.New("an argument holds a control character")
		}
		enc[i] = base64.StdEncoding.EncodeToString([]byte(a))
	}
	body := fmt.Sprintf("pid=%d:time=%d:argv=%s", pid, now, strings.Join(enc, ","))
	if cwd != "" {
		if !strings.HasPrefix(cwd, "/") || hasControl(cwd) {
			return "", errors.New("cwd must be an absolute path")
		}
		body += ":cwd=" + base64.StdEncoding.EncodeToString([]byte(cwd))
	}
	return osc7577Frame(body, token)
}

func osc7577Clear(pid int, now int64, token string) (string, error) {
	if pid <= 0 {
		return "", errors.New("pid must be positive")
	}
	return osc7577Frame(fmt.Sprintf("pid=%d:time=%d:clear=1", pid, now), token)
}

// writeTTY writes to the controlling terminal, never stdout: hooks have their stdout captured.
// A variable so tests do not write to a real terminal.
var writeTTY = writeControllingTTY

func writeControllingTTY(s string) error {
	f, err := os.OpenFile("/dev/tty", os.O_WRONLY, 0)
	if err != nil {
		return err
	}
	defer f.Close()
	_, err = io.WriteString(f, s)
	return err
}

// ── Claude Code ──────────────────────────────────────────────────────────────────────────────

var uuidRe = regexp.MustCompile(`^[0-9a-fA-F]{8}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{12}$`)

var claudeValueOptions = map[string]bool{
	"--model": true, "--effort": true, "--permission-mode": true, "--fallback-model": true, "--output-format": true,
	"--input-format": true, "--max-turns": true, "--append-system-prompt": true, "--system-prompt": true,
	"--system-prompt-file": true, "--append-system-prompt-file": true, "--settings": true,
	"--setting-sources": true, "--agents": true, "--agent": true, "--permission-prompt-tool": true,
	"--max-budget-usd": true, "--json-schema": true, "--debug-file": true,
}

var claudeVariadicOptions = map[string]bool{
	"--add-dir": true, "--allowedTools": true, "--allowed-tools": true, "--disallowedTools": true,
	"--disallowed-tools": true, "--mcp-config": true, "--plugin-dir": true, "--betas": true, "--tools": true,
}

// claudeProgramName is argv[0]'s basename, lowercased, without .exe.
func claudeProgramName(argv0 string) string {
	base := argv0
	if i := strings.LastIndexAny(base, `/\`); i >= 0 {
		base = base[i+1:]
	}
	return strings.TrimSuffix(strings.ToLower(base), ".exe")
}

func isAbsoluteAnyOS(p string) bool {
	if strings.HasPrefix(p, "/") || strings.HasPrefix(p, `\\`) {
		return true
	}
	return len(p) >= 3 && ((p[0] >= 'A' && p[0] <= 'Z') || (p[0] >= 'a' && p[0] <= 'z')) && p[1] == ':' && (p[2] == '\\' || p[2] == '/')
}

// claudeResumeArgv is the command that resumes Claude Code conversation sessionID, from the argv claude
// ran with: its own options kept, the ones that choose a conversation replaced by --resume <id>, its
// prompt not sent again. The rule and its cases are tests/fixtures/claude-resume-vectors.json, which the
// daemon's ClaudeResumeArgv.Build is held to as well. Nil when argv is not claude or the id not a UUID.
func claudeResumeArgv(argv []string, sessionID string, keepPrint bool) []string {
	if len(argv) == 0 || claudeProgramName(argv[0]) != "claude" || !uuidRe.MatchString(sessionID) {
		return nil
	}
	program := argv[0]
	if !isAbsoluteAnyOS(program) && strings.ContainsAny(program, `/\`) {
		program = "claude"
	}
	out := []string{program}
	for i := 1; i < len(argv); i++ {
		a := argv[i]
		if a == "--" {
			break
		}
		name, _, hasEq := strings.Cut(a, "=")
		switch {
		case a == "--continue" || a == "-c" || a == "--fork-session":
		case a == "--resume" || a == "-r" || a == "--session-id":
			if i+1 < len(argv) && !strings.HasPrefix(argv[i+1], "-") {
				i++
			}
		case hasEq && (name == "--resume" || name == "--session-id"):
		case a == "-p" || a == "--print":
			if keepPrint {
				out = append(out, a)
			}
		case claudeValueOptions[a]:
			out = append(out, a)
			if i+1 < len(argv) {
				i++
				out = append(out, argv[i])
			}
		case claudeVariadicOptions[a]:
			out = append(out, a)
			for i+1 < len(argv) && !strings.HasPrefix(argv[i+1], "-") {
				i++
				out = append(out, argv[i])
			}
		case strings.HasPrefix(a, "-"):
			out = append(out, a)
		default:
			// A prompt or a subcommand: not sent again.
		}
	}
	return append(out, "--resume", sessionID)
}

// processReader is what the hook needs to know about a process: its parent and its argv.
type processReader interface {
	parent(pid int) (int, bool)
	cmdline(pid int) ([]string, bool)
}

// procReader reads /proc (Linux, WSL). Elsewhere it knows nothing and the hook falls back to its parent.
type procReader struct{}

func (procReader) parent(pid int) (int, bool) {
	data, err := os.ReadFile(fmt.Sprintf("/proc/%d/stat", pid))
	if err != nil {
		return 0, false
	}
	s, ok := parseProcStat(string(data), os.Getpagesize())
	if !ok {
		return 0, false
	}
	return s.PPid, true
}

func (procReader) cmdline(pid int) ([]string, bool) {
	data, err := os.ReadFile(fmt.Sprintf("/proc/%d/cmdline", pid))
	if err != nil || len(data) == 0 {
		return nil, false
	}
	return strings.Split(strings.TrimRight(string(data), "\x00"), "\x00"), true
}

// writeOwnerTTY writes s to the terminal the claude process that started this hook runs on: the hook's
// own fallback when it has no controlling terminal. A variable so tests can see what was written.
var writeOwnerTTY = func(s string, start int) error {
	if runtime.GOOS != "linux" {
		return errors.New("no /proc on this host")
	}
	owner, _ := findClaudeOwner(start, procReader{})
	dev := ownerTerminal(owner, os.Readlink)
	if dev == "" {
		return fmt.Errorf("process %d is not on a terminal", owner)
	}
	return writeTerminalDevice(dev, s)
}

// ownerTerminal is the terminal device pid's stdin, stdout or stderr is open on (/dev/pts/N, /dev/ttyN), or "".
// Never /dev/tty itself: that names the CALLER's controlling terminal, which is what the hook lacks.
func ownerTerminal(pid int, readlink func(string) (string, error)) string {
	if pid <= 1 {
		return ""
	}
	for fd := 0; fd <= 2; fd++ {
		target, err := readlink(fmt.Sprintf("/proc/%d/fd/%d", pid, fd))
		if err != nil {
			continue
		}
		if strings.HasPrefix(target, "/dev/pts/") || (strings.HasPrefix(target, "/dev/tty") && target != "/dev/tty") {
			return target
		}
	}
	return ""
}

var hookShells = map[string]bool{"sh": true, "bash": true, "dash": true, "zsh": true, "fish": true, "busybox": true}

// claudeArgvOf is argv as claude itself sees it when the process is claude: the program directly, or a
// node/bun interpreter running Claude Code's cli script. Nil otherwise.
func claudeArgvOf(argv []string) []string {
	if len(argv) == 0 {
		return nil
	}
	name := claudeProgramName(argv[0])
	if name == "claude" {
		return argv
	}
	if (name == "node" || name == "bun") && len(argv) >= 2 {
		script := strings.ReplaceAll(argv[1], `\`, "/")
		base := filepath.Base(script)
		if claudeProgramName(script) == "claude" ||
			(strings.Contains(script, "claude-code") && (base == "cli.js" || base == "cli.mjs")) {
			return append([]string{"claude"}, argv[2:]...)
		}
	}
	return nil
}

// findClaudeOwner walks up from start (the hook's parent) through shells to the claude process: the
// record's owner, so the daemon clears it when claude exits. Not found: start, as plain `claude`.
func findClaudeOwner(start int, procs processReader) (int, []string) {
	pid := start
	for hop := 0; hop < 8 && pid > 1; hop++ {
		argv, ok := procs.cmdline(pid)
		if !ok {
			break
		}
		if c := claudeArgvOf(argv); c != nil {
			return pid, c
		}
		if !hookShells[claudeProgramName(argv[0])] && hop > 0 {
			break
		}
		next, ok := procs.parent(pid)
		if !ok {
			break
		}
		pid = next
	}
	return start, []string{"claude"}
}

// claudeHookSequence is the OSC 7577 report a SessionStart hook writes: `claude <its flags> --resume
// <session_id>` for the claude process, in the session's directory. Empty when there is no token.
func claudeHookSequence(stdin io.Reader, token string, ppid int, procs processReader, now int64) (string, error) {
	if token == "" {
		return "", nil
	}
	var in struct {
		SessionID string `json:"session_id"`
		Cwd       string `json:"cwd"`
	}
	data, err := readHookInput(stdin, 1<<20)
	if err != nil {
		return "", err
	}
	if err := json.Unmarshal(data, &in); err != nil {
		return "", fmt.Errorf("hook input is not JSON: %w", err)
	}
	owner, ownerArgv := ppid, []string{"claude"}
	if runtime.GOOS == "linux" {
		owner, ownerArgv = findClaudeOwner(ppid, procs)
	}
	argv := claudeResumeArgv(ownerArgv, in.SessionID, false)
	if argv == nil {
		// The owner ran claude under a name the rule does not know: resume it by the bare name.
		argv = claudeResumeArgv([]string{"claude"}, in.SessionID, false)
	}
	if argv == nil {
		return "", errors.New("no usable session_id")
	}
	cwd := ""
	if strings.HasPrefix(in.Cwd, "/") {
		cwd = in.Cwd
	}
	seq, err := osc7577Set(owner, now, argv, cwd, token)
	if err != nil {
		// A report holds one line per argument and 8 KB in all, which a long system prompt does not fit (the brief of
		// "Plan work" has several KB). The conversation comes back without it, rather than not at all.
		return osc7577Set(owner, now, withoutAppendedPrompt(argv), cwd, token)
	}
	return seq, nil
}

// withoutAppendedPrompt is argv without --append-system-prompt and its text.
func withoutAppendedPrompt(argv []string) []string {
	const option = "--append-system-prompt"
	out := []string{}
	for i := 0; i < len(argv); i++ {
		if argv[i] == option {
			i++
		} else if !strings.HasPrefix(argv[i], option+"=") {
			out = append(out, argv[i])
		}
	}
	return out
}
