package main

import (
	"bytes"
	"encoding/json"
	"errors"
	"fmt"
	"io"
	"os"
	"path/filepath"
	"strconv"
	"strings"
	"time"
)

// Checks (docs/features/checks.md): the daemon recognises builds, test runs and lints in its terminals
// and keeps their outcome — counts, diagnostics with file:line, failed tests by name. These commands read
// that record instead of scraping a screen, and let a tool or agent report a run the daemon could not see.

const checkUsage = `Usage:
  beaglectl check list [--repo <dir>] [--history] [--json|--pretty]
        The latest build/test/lint run per tool in each repository (and any still running). --repo narrows
        to the repository holding <dir> ("." for here).
  beaglectl check get <check-id> [--json|--pretty]
        One run: state, counts, every diagnostic (file:line) and failed test.
  beaglectl check report --kind build|test|lint --tool <name> [--state running|passed|failed|cancelled]
        [--passed N] [--failed N] [--skipped N] [--errors N] [--warnings N] [--exit-code N]
        [--file <report.trx|junit.xml|vitest.json|eslint.json>] [--cwd <dir>] [--command <line>] [--id <check-id>]
        Tell the daemon what a run found. --file is parsed by the daemon (TRX, JUnit XML, vitest/jest JSON,
        eslint JSON). --state running starts a run; report again with --id to finish it.
  beaglectl check report --format beagle-json --file -|<path> [--cwd <dir>]
        Report one check record written as JSON - the check.report params: {"kind","tool","state","id",
        "passed","failed","skipped","errors","warnings","exitCode","cwd","command","diagnostics":[{"file",
        "line","col","severity":"error|warning|info","code","message"}],"failedTests":[{"name","message",
        "file","line"} | "name"]} (failed_tests is accepted too). kind and tool are required unless id is
        given; cwd defaults to --cwd, else this directory. At most 1 MB. Prints the daemon's reply as JSON
        (its "id" finishes a running report); a refusal exits 1 naming the field.
  All take --host wsl://[Distro] | ssh://[user@]host[:port] (or BEAGLE_HOST).`

type checkRun struct {
	ID        string `json:"id"`
	Kind      string `json:"kind"`
	Tool      string `json:"tool"`
	Command   string `json:"command"`
	Cwd       string `json:"cwd"`
	RepoRoot  string `json:"repoRoot"`
	ProcessID string `json:"processId"`
	State     string `json:"state"`
	ExitCode  *int   `json:"exitCode"`
	// How it ended, as the daemon classified it (RunOutcome): failing tests are a verdict ("findings"), not a
	// failure; only an outcome that alerts is the machinery's. Absent while running and from an older daemon.
	Outcome *runOutcome `json:"outcome"`
	StartedAt string `json:"startedAt"`
	EndedAt   string `json:"endedAt"`
	Counts    struct {
		Errors   int `json:"errors"`
		Warnings int `json:"warnings"`
		Passed   int `json:"passed"`
		Failed   int `json:"failed"`
		Skipped  int `json:"skipped"`
	} `json:"counts"`
	Diagnostics []struct {
		File     string `json:"file"`
		Line     *int   `json:"line"`
		Col      *int   `json:"col"`
		Severity string `json:"severity"`
		Code     string `json:"code"`
		Message  string `json:"message"`
	} `json:"diagnostics"`
	FailedTests []struct {
		Name    string `json:"name"`
		Message string `json:"message"`
		File    string `json:"file"`
		Line    *int   `json:"line"`
	} `json:"failedTests"`
	DurationMs *int64 `json:"durationMs"`
	Truncated  bool   `json:"truncated"`
	Recovered  bool   `json:"recovered"`
}

func init() {
	declareTargets("check", map[string]int{"get": 1}, "--id")
}

func cmdCheck(args []string) {
	if len(args) == 0 {
		fatal("check requires a subcommand\n" + checkUsage)
	}
	sub, rest := args[0], args[1:]
	host, rest := takeHostFlag(rest)
	rest, pretty, _ := parseFlagsAndArgs(rest)
	asJSON := pretty || hasFlag(rest, "--json")
	if f, _ := checkFlag(rest, "--format"); sub == "report" && f == checkFormatBeagleJSON {
		asJSON = true // a tool reporting a record reads the reply, id included, as JSON
	}

	switch sub {
	case "list", "get", "report":
	case "help", "--help", "-h":
		fmt.Println(checkUsage)
		return
	default:
		fatal(fmt.Sprintf("unknown check subcommand %q\n%s", sub, checkUsage))
	}

	var method string
	var params map[string]any
	var err error
	switch sub {
	case "list":
		method, params, err = "check.list", checkListParams(rest), nil
	case "get":
		ids := positional(rest)
		if len(ids) == 0 {
			fatal("check get requires a check id")
		}
		method, params = "check.get", map[string]any{"id": ids[0]}
	case "report":
		method = "check.report"
		params, err = checkReportParams(rest)
	}
	if err != nil {
		fatal(err.Error())
	}

	client, err := connectForOp(host)
	if err != nil {
		fatal(err.Error())
	}
	defer client.Close()
	result, err := client.Call(method, params)
	if err != nil {
		fatal(errText(err))
	}
	if asJSON {
		outputJSON(json.RawMessage(result), pretty)
		return
	}
	switch sub {
	case "list":
		var r struct {
			Runs []checkRun `json:"runs"`
		}
		_ = json.Unmarshal(result, &r)
		fmt.Print(formatCheckList(r.Runs))
	default:
		var r struct {
			Run *checkRun `json:"run"`
		}
		_ = json.Unmarshal(result, &r)
		if r.Run == nil {
			fatal("the daemon returned no run")
		}
		fmt.Print(formatCheckRun(*r.Run))
	}
}

// positional returns the args that are not flags (flags here never take values in `get`).
func positional(args []string) []string {
	var out []string
	for _, a := range args {
		if !strings.HasPrefix(a, "--") {
			out = append(out, a)
		}
	}
	return out
}

func checkFlag(args []string, name string) (string, bool) {
	for i := 0; i < len(args); i++ {
		if args[i] == name && i+1 < len(args) {
			return args[i+1], true
		}
		if strings.HasPrefix(args[i], name+"=") {
			return strings.TrimPrefix(args[i], name+"="), true
		}
	}
	return "", false
}

func absPath(p string) string {
	if a, err := filepath.Abs(p); err == nil {
		return a
	}
	return p
}

func checkListParams(args []string) map[string]any {
	params := map[string]any{"history": hasFlag(args, "--history")}
	if repo, ok := checkFlag(args, "--repo"); ok {
		// The daemon decides which repository holds it; a directory is all we pass.
		params["cwd"] = absPath(repo)
	}
	return params
}

// checkFormatBeagleJSON is a check record written as JSON: exactly the daemon's check.report params.
const checkFormatBeagleJSON = "beagle-json"

// maxCheckRecordBytes bounds what is read from a check record; the daemon refuses params over the same 1 MB.
const maxCheckRecordBytes = 1024 * 1024

func checkReportParams(args []string) (map[string]any, error) {
	return checkReportParamsFrom(args, os.Stdin)
}

func checkReportParamsFrom(args []string, stdin io.Reader) (map[string]any, error) {
	switch format, _ := checkFlag(args, "--format"); format {
	case checkFormatBeagleJSON:
		return checkRecordParams(args, stdin)
	case "", "auto":
	default:
		return nil, fmt.Errorf("unknown --format %q: use beagle-json for a check record, or leave it out for a report file the daemon recognises", format)
	}
	if f, _ := checkFlag(args, "--file"); f == "-" {
		return nil, fmt.Errorf("--file - (stdin) needs --format beagle-json")
	}
	params := map[string]any{}
	for _, name := range []string{"kind", "tool", "state", "command", "id"} {
		if v, ok := checkFlag(args, "--"+name); ok {
			params[name] = v
		}
	}
	for _, name := range []string{"passed", "failed", "skipped", "errors", "warnings", "exit-code"} {
		v, ok := checkFlag(args, "--"+name)
		if !ok {
			continue
		}
		n, err := strconv.Atoi(v)
		if err != nil || n < 0 {
			return nil, fmt.Errorf("--%s must be a whole number, got %q", name, v)
		}
		key := name
		if name == "exit-code" {
			key = "exitCode"
		}
		params[key] = n
	}
	if f, ok := checkFlag(args, "--file"); ok {
		params["file"] = absPath(f)
	}
	cwd, ok := checkFlag(args, "--cwd")
	if !ok {
		cwd, _ = os.Getwd()
	}
	if cwd != "" {
		params["cwd"] = absPath(cwd)
	}
	if params["id"] == nil && (params["kind"] == nil || params["tool"] == nil) {
		return nil, fmt.Errorf("check report needs --kind and --tool (or --id of a running report)\n%s", checkUsage)
	}
	return params, nil
}

// checkRecordParams reads one check record (--format beagle-json) from --file - or --file <path>. The record IS
// the params: the daemon validates every field and names the one it refuses. Here: the JSON is one object, the
// MCP spelling failed_tests becomes failedTests, and a missing cwd is this directory, so the repository is found.
func checkRecordParams(args []string, stdin io.Reader) (map[string]any, error) {
	for _, name := range []string{"kind", "tool", "state", "command", "id", "passed", "failed", "skipped", "errors", "warnings", "exit-code"} {
		if _, ok := checkFlag(args, "--"+name); ok {
			return nil, fmt.Errorf("--%s cannot be combined with --format beagle-json: put it in the record", name)
		}
	}
	src, ok := checkFlag(args, "--file")
	if !ok || src == "" {
		return nil, fmt.Errorf("--format beagle-json needs --file - (stdin) or --file <path>")
	}
	var r io.Reader
	name := "stdin"
	if src == "-" {
		r = stdin
	} else {
		f, err := os.Open(src)
		if err != nil {
			return nil, fmt.Errorf("check record %s: %v", src, err)
		}
		defer f.Close()
		r, name = f, src
	}
	data, err := io.ReadAll(io.LimitReader(r, maxCheckRecordBytes+1))
	if err != nil {
		return nil, fmt.Errorf("reading the check record from %s: %v", name, err)
	}
	if len(data) > maxCheckRecordBytes {
		return nil, fmt.Errorf("the check record on %s is over 1 MB (the limit is %d bytes)", name, maxCheckRecordBytes)
	}
	params, err := decodeCheckRecord(data)
	if err != nil {
		return nil, fmt.Errorf("the check record on %s %v", name, err)
	}
	if _, has := params["failedTests"]; !has {
		if t, alias := params["failed_tests"]; alias {
			params["failedTests"] = t
		}
	}
	delete(params, "failed_tests")
	if c, _ := params["cwd"].(string); c == "" {
		cwd, ok := checkFlag(args, "--cwd")
		if !ok {
			cwd, _ = os.Getwd()
		}
		if cwd != "" {
			params["cwd"] = absPath(cwd)
		}
	} else if !filepath.IsAbs(c) {
		params["cwd"] = absPath(c) // relative to where the reporter ran, which is here
	}
	if params["id"] == nil {
		for _, field := range []string{"kind", "tool"} {
			if v, _ := params[field].(string); strings.TrimSpace(v) == "" {
				return nil, fmt.Errorf("the check record needs %q (or the \"id\" of a running report)", field)
			}
		}
	}
	return params, nil
}

// decodeCheckRecord parses exactly one JSON object, keeping numbers as written so the daemon judges them.
func decodeCheckRecord(data []byte) (map[string]any, error) {
	if len(bytes.TrimSpace(data)) == 0 {
		return nil, fmt.Errorf("is empty: expected one JSON object")
	}
	dec := json.NewDecoder(bytes.NewReader(data))
	dec.UseNumber()
	var v any
	if err := dec.Decode(&v); err != nil {
		var syn *json.SyntaxError
		if errors.As(err, &syn) {
			return nil, fmt.Errorf("is not valid JSON: %v (at byte %d)", err, syn.Offset)
		}
		return nil, fmt.Errorf("is not valid JSON: %v", err)
	}
	obj, ok := v.(map[string]any)
	if !ok {
		return nil, fmt.Errorf("must be one JSON object, not %s", jsonKind(v))
	}
	if _, err := dec.Token(); err != io.EOF {
		return nil, fmt.Errorf("must be one JSON object; more follows it")
	}
	return obj, nil
}

func jsonKind(v any) string {
	switch v.(type) {
	case []any:
		return "an array"
	case string:
		return "a string"
	case json.Number:
		return "a number"
	case bool:
		return "a boolean"
	case nil:
		return "null"
	}
	return "something else"
}

func checkCounts(r checkRun) string {
	var parts []string
	c := r.Counts
	if c.Errors > 0 {
		parts = append(parts, fmt.Sprintf("%d error(s)", c.Errors))
	}
	if c.Warnings > 0 {
		parts = append(parts, fmt.Sprintf("%d warning(s)", c.Warnings))
	}
	if c.Failed > 0 {
		parts = append(parts, fmt.Sprintf("%d failed", c.Failed))
	}
	if c.Passed > 0 {
		parts = append(parts, fmt.Sprintf("%d passed", c.Passed))
	}
	if c.Skipped > 0 {
		parts = append(parts, fmt.Sprintf("%d skipped", c.Skipped))
	}
	return strings.Join(parts, ", ")
}

func checkDuration(r checkRun) string {
	if r.DurationMs == nil {
		return ""
	}
	return (time.Duration(*r.DurationMs) * time.Millisecond).Round(100 * time.Millisecond).String()
}

// runOutcome is the daemon's outcome of a finished run: passed, failed-verdict, infra-failed, cancelled, unknown.
type runOutcome struct {
	Outcome     string `json:"outcome"`
	Cause       string `json:"cause"`
	CancelledBy string `json:"cancelledBy"`
	Alerts      bool   `json:"alerts"`
}

// checkStateWord is a run's state as shown: the daemon's outcome when it sent one, so failing tests read as
// "findings" (the run did its job) and only the machinery's fault reads "failed". An older daemon's state as is.
func checkStateWord(r checkRun) string {
	if r.State == "running" || r.Outcome == nil {
		return r.State
	}
	switch {
	case r.Outcome.Alerts:
		return "failed"
	case r.Outcome.Outcome == "failed-verdict":
		return "findings"
	case r.Outcome.Outcome == "unknown":
		return "unknown"
	default:
		return r.State
	}
}

// checkOutcomeNote says why, after the state: "(tests-failed)", "(the machinery: tool-missing)".
func checkOutcomeNote(r checkRun) string {
	if r.Outcome == nil || r.Outcome.Cause == "" || r.State == "running" || r.Outcome.Outcome == "passed" {
		return ""
	}
	if r.Outcome.Alerts {
		return " (the machinery: " + r.Outcome.Cause + ")"
	}
	return " (" + r.Outcome.Cause + ")"
}

func formatCheckList(runs []checkRun) string {
	if len(runs) == 0 {
		return "No checks recorded.\n"
	}
	var b strings.Builder
	for _, r := range runs {
		fmt.Fprintf(&b, "%-16s %-5s %-14s %-9s %-8s %s  %s\n", r.ID, r.Kind, r.Tool, checkStateWord(r), checkDuration(r), r.RepoRoot, checkCounts(r))
	}
	return b.String()
}

func formatCheckRun(r checkRun) string {
	var b strings.Builder
	fmt.Fprintf(&b, "%s %s (%s): %s%s", r.Kind, r.Tool, r.ID, checkStateWord(r), checkOutcomeNote(r))
	if d := checkDuration(r); d != "" {
		fmt.Fprintf(&b, " in %s", d)
	}
	if c := checkCounts(r); c != "" {
		fmt.Fprintf(&b, " — %s", c)
	}
	b.WriteString("\n")
	if r.Command != "" {
		fmt.Fprintf(&b, "  command: %s\n", r.Command)
	}
	if r.Cwd != "" {
		fmt.Fprintf(&b, "  cwd: %s\n", r.Cwd)
	}
	for _, d := range r.Diagnostics {
		loc := d.File
		if d.Line != nil {
			loc += ":" + strconv.Itoa(*d.Line)
			if d.Col != nil {
				loc += ":" + strconv.Itoa(*d.Col)
			}
		}
		code := ""
		if d.Code != "" {
			code = " " + d.Code
		}
		fmt.Fprintf(&b, "  %s%s %s: %s\n", d.Severity, code, loc, d.Message)
	}
	for _, t := range r.FailedTests {
		fmt.Fprintf(&b, "  FAILED %s", t.Name)
		if t.Message != "" {
			fmt.Fprintf(&b, " — %s", t.Message)
		}
		b.WriteString("\n")
	}
	if r.Truncated {
		b.WriteString("  (more than were kept; counts include them)\n")
	}
	return b.String()
}

// checkMCPTools are the agent's way to read and report checks without scraping a terminal.
func checkMCPTools() []mcpTool {
	return []mcpTool{
		{
			Name: "checks_get",
			Description: "Build/test/lint results BeagleTerm recognised in its terminals: state, counts, diagnostics " +
				"(file, line, col, severity, code, message) and failed tests by name. With id: one run in full. " +
				"Without: the latest run per tool in the repository holding repo (a directory), or every repository. Use it instead of scraping a build or test log.",
			InputSchema: schema(map[string]map[string]any{
				"id":      str("A check id from an earlier checks_get."),
				"repo":    str("A directory in the repository to look at (absolute)."),
				"history": flag("Every kept run, not only the latest per tool."),
			}),
			Annotations: readOnly,
			handler: func(s *mcpServer, a map[string]any) (string, error) {
				return s.withClient(a, func(c *Client) (string, error) {
					if id := strArg(a, "id"); id != "" {
						r, err := c.Call("check.get", map[string]any{"id": id})
						return string(r), err
					}
					params := map[string]any{"history": boolArg(a, "history")}
					if repo := strArg(a, "repo"); repo != "" {
						params["cwd"] = repo
					}
					r, err := c.Call("check.list", params)
					return string(r), err
				})
			},
		},
		{
			Name: "check_report",
			Description: "Tell BeagleTerm what a build/test/lint run found, so the user's Checks panel shows it: kind, tool, " +
				"state, counts, and either a report file the daemon parses (TRX, JUnit XML, vitest/jest JSON, eslint JSON) " +
				"or explicit diagnostics. state running starts a run; report again with its id to finish it.",
			InputSchema: schema(map[string]map[string]any{
				"kind":         {"type": "string", "enum": []string{"build", "test", "lint"}, "description": "What kind of check."},
				"tool":         str("The tool's name (dotnet, vitest, eslint, …)."),
				"state":        {"type": "string", "enum": []string{"running", "passed", "failed", "cancelled"}, "description": "Default passed."},
				"id":           str("Finish or update a run reported earlier as running."),
				"passed":       num("Tests passed."),
				"failed":       num("Tests failed."),
				"skipped":      num("Tests skipped."),
				"errors":       num("Errors."),
				"warnings":     num("Warnings."),
				"file":         str("Absolute path of a report file on the daemon's host."),
				"cwd":          str("Absolute directory the run happened in (its repository is found from it)."),
				"command":      str("The command line that ran."),
				"diagnostics":  {"type": "array", "description": "[{file, line, col, severity, code, message}]", "items": map[string]any{"type": "object"}},
				"failed_tests": {"type": "array", "description": "[{name, message, file, line}] or names", "items": map[string]any{}},
			}),
			handler: func(s *mcpServer, a map[string]any) (string, error) {
				params := map[string]any{}
				for _, k := range []string{"kind", "tool", "state", "id", "file", "cwd", "command"} {
					if v := strArg(a, k); v != "" {
						params[k] = v
					}
				}
				for _, k := range []string{"passed", "failed", "skipped", "errors", "warnings"} {
					if v := numArg(a, k, -1); v >= 0 {
						params[k] = int(v)
					}
				}
				if d, ok := a["diagnostics"].([]any); ok {
					params["diagnostics"] = d
				}
				if t, ok := a["failed_tests"].([]any); ok {
					params["failedTests"] = t
				}
				if params["id"] == nil && (params["kind"] == nil || params["tool"] == nil) {
					return "", fmt.Errorf("kind and tool are required (or the id of a running report)")
				}
				return s.withClient(a, func(c *Client) (string, error) {
					r, err := c.Call("check.report", params)
					return string(r), err
				})
			},
		},
	}
}
