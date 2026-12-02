package main

import (
	"encoding/json"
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
