package main

import (
	"encoding/json"
	"os"
	"strings"
	"testing"
)

func TestCheckReportParamsNeedKindAndToolUnlessFinishingARun(t *testing.T) {
	if _, err := checkReportParams([]string{"--state", "passed"}); err == nil {
		t.Fatal("a report with neither kind/tool nor id must be refused")
	}
	p, err := checkReportParams([]string{"--id", "c1", "--state", "failed", "--failed", "2", "--exit-code", "1"})
	if err != nil {
		t.Fatal(err)
	}
	if p["id"] != "c1" || p["state"] != "failed" || p["failed"] != 2 || p["exitCode"] != 1 {
		t.Fatalf("params = %v", p)
	}
	if _, err := checkReportParams([]string{"--kind", "test", "--tool", "x", "--passed", "-3"}); err == nil {
		t.Fatal("a negative count must be refused")
	}
}

func TestCheckReportFileIsSentAbsolute(t *testing.T) {
	p, err := checkReportParams([]string{"--kind", "test", "--tool", "pytest", "--file", "report.xml", "--cwd", "/repo"})
	if err != nil {
		t.Fatal(err)
	}
	f, _ := p["file"].(string)
	if !strings.HasSuffix(f, "report.xml") || !strings.HasPrefix(f, "/") && !strings.Contains(f, ":") {
		t.Fatalf("file must be absolute: %q", f)
	}
	if p["cwd"] != "/repo" && !strings.HasSuffix(p["cwd"].(string), "repo") {
		t.Fatalf("cwd = %v", p["cwd"])
	}
}

func TestCheckListRepoIsADirectoryTheDaemonResolves(t *testing.T) {
	p := checkListParams([]string{"--repo", "/src/app", "--history"})
	if p["cwd"] == nil || p["history"] != true || p["repoRoot"] != nil {
		t.Fatalf("params = %v", p)
	}
}

func TestFormatCheckRunShowsDiagnosticsAndFailedTests(t *testing.T) {
	var r checkRun
	raw := `{"id":"c9","kind":"build","tool":"dotnet","state":"failed","durationMs":2500,
		"counts":{"errors":1,"warnings":0,"passed":0,"failed":0,"skipped":0},
		"diagnostics":[{"file":"src/A.cs","line":10,"col":5,"severity":"error","code":"CS1002","message":"; expected"}],
		"failedTests":[{"name":"Suite.Test","message":"boom"}]}`
	if err := json.Unmarshal([]byte(raw), &r); err != nil {
		t.Fatal(err)
	}
	out := formatCheckRun(r)
	for _, want := range []string{"build dotnet (c9): failed", "1 error(s)", "error CS1002 src/A.cs:10:5: ; expected", "FAILED Suite.Test — boom"} {
		if !strings.Contains(out, want) {
			t.Errorf("missing %q in:\n%s", want, out)
		}
	}
	if list := formatCheckList([]checkRun{r}); !strings.Contains(list, "c9") || !strings.Contains(list, "failed") {
		t.Errorf("list = %q", list)
	}
	if formatCheckList(nil) != "No checks recorded.\n" {
		t.Error("an empty list must say so")
	}
}

func TestCheckRecordFromStdinIsTheReportParams(t *testing.T) {
	in := `{"kind":"lint","tool":"kw","state":"failed","errors":1,"cwd":"/repo","command":"kw check",
		"diagnostics":[{"file":"a.go","line":3,"col":1,"severity":"error","code":"K1","message":"bad"}]}`
	p, err := checkReportParamsFrom([]string{"--format", "beagle-json", "--file", "-"}, strings.NewReader(in))
	if err != nil {
		t.Fatal(err)
	}
	if p["kind"] != "lint" || p["tool"] != "kw" || p["cwd"] != "/repo" || p["command"] != "kw check" {
		t.Fatalf("params = %v", p)
	}
	if n, _ := p["errors"].(json.Number); n.String() != "1" {
		t.Fatalf("errors must pass through as written: %#v", p["errors"])
	}
	d, _ := p["diagnostics"].([]any)
	if len(d) != 1 {
		t.Fatalf("diagnostics = %v", p["diagnostics"])
	}
	// What goes on the wire is the record, numbers as numbers.
	wire, _ := json.Marshal(p)
	if !strings.Contains(string(wire), `"errors":1`) || !strings.Contains(string(wire), `"line":3`) {
		t.Fatalf("wire = %s", wire)
	}
}

func TestCheckRecordFromAFile(t *testing.T) {
	path := t.TempDir() + "/record.json"
	if err := os.WriteFile(path, []byte(`{"kind":"test","tool":"kw","passed":4,"cwd":"/r"}`), 0o600); err != nil {
		t.Fatal(err)
	}
	p, err := checkReportParamsFrom([]string{"--format=beagle-json", "--file", path}, strings.NewReader("not read"))
	if err != nil {
		t.Fatal(err)
	}
	if p["tool"] != "kw" || p["kind"] != "test" {
		t.Fatalf("params = %v", p)
	}
	if _, err := checkReportParamsFrom([]string{"--format", "beagle-json", "--file", path + ".missing"}, nil); err == nil {
		t.Fatal("a missing record file must be refused")
	}
}

func TestCheckRecordAcceptsFailedTestsAliasAndDefaultsCwd(t *testing.T) {
	in := `{"kind":"test","tool":"kw","state":"failed","failed_tests":["A.b",{"name":"C.d","message":"boom"}]}`
	p, err := checkReportParamsFrom([]string{"--format", "beagle-json", "--file", "-"}, strings.NewReader(in))
	if err != nil {
		t.Fatal(err)
	}
	if _, still := p["failed_tests"]; still {
		t.Fatal("the alias must be sent under its wire name only")
	}
	if ft, _ := p["failedTests"].([]any); len(ft) != 2 {
		t.Fatalf("failedTests = %v", p["failedTests"])
	}
	wd, _ := os.Getwd()
	if p["cwd"] != absPath(wd) {
		t.Fatalf("a record without cwd reports from here: cwd = %v, want %v", p["cwd"], wd)
	}
	p, err = checkReportParamsFrom([]string{"--format", "beagle-json", "--file", "-", "--cwd", "/elsewhere"}, strings.NewReader(`{"kind":"test","tool":"kw"}`))
	if err != nil || !strings.HasSuffix(p["cwd"].(string), "elsewhere") {
		t.Fatalf("--cwd is the default cwd: %v %v", p["cwd"], err)
	}
}

func TestCheckRecordNeedsKindAndToolUnlessFinishingARun(t *testing.T) {
	for _, tc := range []struct{ in, field string }{
		{`{"tool":"kw"}`, `"kind"`},
		{`{"kind":"lint"}`, `"tool"`},
		{`{"kind":"lint","tool":"  "}`, `"tool"`},
	} {
		_, err := checkReportParamsFrom([]string{"--format", "beagle-json", "--file", "-"}, strings.NewReader(tc.in))
		if err == nil || !strings.Contains(err.Error(), tc.field) {
			t.Errorf("%s: err = %v, want it to name %s", tc.in, err, tc.field)
		}
	}
	if _, err := checkReportParamsFrom([]string{"--format", "beagle-json", "--file", "-"}, strings.NewReader(`{"id":"chk-1","state":"passed"}`)); err != nil {
		t.Fatalf("finishing a running report needs only its id: %v", err)
	}
}

func TestCheckRecordRefusesWhatIsNotOneJSONObject(t *testing.T) {
	for _, in := range []string{``, `   `, `{"kind":`, `[{"kind":"lint"}]`, `"x"`, `{"kind":"lint","tool":"kw"} {}`} {
		_, err := checkReportParamsFrom([]string{"--format", "beagle-json", "--file", "-"}, strings.NewReader(in))
		if err == nil || !strings.Contains(err.Error(), "stdin") {
			t.Errorf("%q: err = %v, want a refusal naming stdin", in, err)
		}
	}
	big := `{"kind":"lint","tool":"kw","command":"` + strings.Repeat("x", maxCheckRecordBytes) + `"}`
	if _, err := checkReportParamsFrom([]string{"--format", "beagle-json", "--file", "-"}, strings.NewReader(big)); err == nil || !strings.Contains(err.Error(), "1 MB") {
		t.Errorf("an oversized record: err = %v", err)
	}
}

func TestCheckReportFormatFlagKeepsTheReportFilePath(t *testing.T) {
	if _, err := checkReportParamsFrom([]string{"--format", "sarif", "--file", "-"}, nil); err == nil {
		t.Fatal("an unknown format must be refused")
	}
	if _, err := checkReportParamsFrom([]string{"--kind", "test", "--tool", "x", "--file", "-"}, nil); err == nil {
		t.Fatal("stdin is a check record only with --format beagle-json")
	}
	if _, err := checkReportParamsFrom([]string{"--format", "beagle-json", "--file", "-", "--kind", "test"}, strings.NewReader(`{}`)); err == nil {
		t.Fatal("record flags must not be mixed with a record")
	}
	if _, err := checkReportParamsFrom([]string{"--format", "beagle-json"}, strings.NewReader(`{}`)); err == nil {
		t.Fatal("a record needs --file")
	}
	p, err := checkReportParamsFrom([]string{"--format", "auto", "--kind", "test", "--tool", "pytest", "--file", "report.xml"}, nil)
	if err != nil || !strings.HasSuffix(p["file"].(string), "report.xml") {
		t.Fatalf("a report file still goes to the daemon to detect: %v %v", p, err)
	}
}

func TestCheckOutcomeReadsFailingTestsAsFindingsAndTheMachineryAsFailed(t *testing.T) {
	var verdict, infra checkRun
	if err := json.Unmarshal([]byte(`{"id":"v","kind":"test","tool":"vitest","state":"failed",
		"counts":{"failed":2},"outcome":{"outcome":"failed-verdict","cause":"tests-failed","alerts":false}}`), &verdict); err != nil {
		t.Fatal(err)
	}
	if err := json.Unmarshal([]byte(`{"id":"i","kind":"test","tool":"testwalk","state":"failed","exitCode":2,
		"outcome":{"outcome":"infra-failed","cause":"harness-unreadable","alerts":true}}`), &infra); err != nil {
		t.Fatal(err)
	}
	if got := formatCheckRun(verdict); !strings.Contains(got, "test vitest (v): findings (tests-failed)") {
		t.Errorf("verdict = %q", got)
	}
	if got := formatCheckRun(infra); !strings.Contains(got, "test testwalk (i): failed (the machinery: harness-unreadable)") {
		t.Errorf("infra = %q", got)
	}
	if list := formatCheckList([]checkRun{verdict}); !strings.Contains(list, " findings ") {
		t.Errorf("list = %q", list)
	}
}
