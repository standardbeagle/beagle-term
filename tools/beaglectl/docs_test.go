package main

import (
	"bytes"
	"os"
	"path/filepath"
	"strings"
	"testing"
	"time"
)

var reviewDay = time.Date(2026, 11, 25, 12, 0, 0, 0, time.UTC)

func TestParseDocReadsTitleStatusAndDate(t *testing.T) {
	d := parseDoc("docs/plans/2026-11-15-x.md", "# Plan: X\n\n**Status:** Draft\nDate: 2026-11-16\n\n## A\nStatus: not this one\n")
	if d.Title != "Plan: X" || d.Status != "Draft" || d.Date != "2026-11-16" {
		t.Fatalf("%+v", d)
	}
	d = parseDoc("docs/plans/2026-11-15-y.md", "no title here\n")
	if d.Title != "2026-11-15-y" || d.Date != "2026-11-15" || d.Status != "" {
		t.Fatalf("%+v", d)
	}
}

func TestSetDocStatusReplacesTheLineInTheDocsOwnSpelling(t *testing.T) {
	got := setDocStatus("# T\n\n**Status:** Draft\n\nbody\n", "Approved", "", reviewDay)
	if !strings.Contains(got, "**Status:** Approved (2026-11-25)") || strings.Contains(got, "Draft") {
		t.Fatalf("%q", got)
	}
	got = setDocStatus("---\nstatus: draft\n---\n# T\n", "Approved", "", reviewDay)
	if !strings.HasPrefix(got, "---\nstatus: Approved (2026-11-25)\n---") {
		t.Fatalf("%q", got)
	}
}

func TestSetDocStatusAddsALineUnderTheTitle_AndLogsTheComment(t *testing.T) {
	got := setDocStatus("# T\nDate: 2026-11-01\n\nbody\n", "Changes requested", "split step 3\nand test it", reviewDay)
	if !strings.HasPrefix(got, "# T\n\n**Status:** Changes requested (2026-11-25)\nDate:") {
		t.Fatalf("%q", got)
	}
	if !strings.HasSuffix(got, "## Review notes\n\n- 2026-11-25, changes requested: split step 3\n  and test it\n") {
		t.Fatalf("%q", got)
	}
	again := setDocStatus(got, "Approved", "ok now", reviewDay)
	if strings.Count(again, "## Review notes") != 1 || !strings.HasSuffix(again, "- 2026-11-25, approved: ok now\n") {
		t.Fatalf("%q", again)
	}
}

func TestSplitDocBlocksTakesOutChartAndHtmlFencesOnly(t *testing.T) {
	body, blocks := splitDocBlocks("a\n```chart\n{\"series\":[]}\n```\n```go\nx := 1\n```\n~~~html\n<p>hi</p>\n~~~\nz")
	if len(blocks) != 2 || blocks[0].Lang != "chart" || blocks[1].Body != "<p>hi</p>" {
		t.Fatalf("%+v", blocks)
	}
	if !strings.Contains(body, "```go\nx := 1\n```") || !strings.Contains(body, "*[chart 1, shown beside this doc]*") || strings.Contains(body, "<p>hi</p>") {
		t.Fatalf("%q", body)
	}
}

func docsTestApp(t *testing.T, c *fakeCaller, files map[string]string) (*docsApp, *bytes.Buffer) {
	t.Helper()
	out := &bytes.Buffer{}
	return &docsApp{c: c, getenv: func(k string) string { return map[string]string{"BEAGLE_PROCESS_ID": "p1"}[k] },
		out: out, errOut: &bytes.Buffer{}, now: func() time.Time { return reviewDay },
		readFile:  func(p string) ([]byte, error) { return []byte(files[p]), nil },
		writeFile: func(p string, b []byte) error { files[p] = string(b); return nil }}, out
}

func TestDocsReviewWritesTheVerdictBack(t *testing.T) {
	files := map[string]string{"p.md": "# P\n\n**Status:** Draft\n\n```chart\n{\"series\":[{\"name\":\"a\",\"points\":[[0,1]]}]}\n```\n"}
	c := &fakeCaller{answers: map[string][]string{"surface.waitEvent": {`{"events":[]}`,
		`{"events":[{"type":"action","surfaceId":"review","actionId":"changes","values":{"comment":"needs tests"}}]}`}}}
	d, out := docsTestApp(t, c, files)
	if code := d.run("review", []string{"p.md", "--wait", "30"}); code != exitChangesRequested {
		t.Fatalf("exit %d", code)
	}
	if out.String() != "changes-requested\nneeds tests\n" {
		t.Fatalf("%q", out.String())
	}
	if !strings.Contains(files["p.md"], "**Status:** Changes requested (2026-11-25)") || !strings.Contains(files["p.md"], "needs tests") {
		t.Fatalf("%q", files["p.md"])
	}
	var posted []string
	for _, call := range c.calls {
		if call.method == "surface.post" {
			posted = append(posted, call.params["id"].(string)+":"+call.params["kind"].(string))
		}
	}
	if strings.Join(posted, ",") != "review:form,review-chart-1:chart" {
		t.Fatalf("posted %v", posted)
	}
	if c.last("surface.close") == nil {
		t.Fatal("the review's surfaces must be closed when it ends")
	}
}

func TestDocsReviewNoWriteLeavesTheFile(t *testing.T) {
	files := map[string]string{"p.md": "# P\n"}
	c := &fakeCaller{answers: map[string][]string{"surface.waitEvent": {`{"events":[]}`,
		`{"events":[{"type":"action","surfaceId":"review","actionId":"approve"}]}`}}}
	d, _ := docsTestApp(t, c, files)
	if code := d.run("review", []string{"p.md", "--no-write"}); code != 0 || files["p.md"] != "# P\n" {
		t.Fatalf("exit %d %q", code, files["p.md"])
	}
}

func TestFindDocsSortsNewestFirstAndSkipsHiddenDirs(t *testing.T) {
	dir := t.TempDir()
	for name, body := range map[string]string{
		"2026-01-01-old.md": "# Old\n", "2026-11-01-new.md": "# New\n", ".git/x.md": "# hidden\n", "notes.txt": "x",
	} {
		p := filepath.Join(dir, name)
		_ = os.MkdirAll(filepath.Dir(p), 0o755)
		_ = os.WriteFile(p, []byte(body), 0o644)
	}
	docs, err := findDocs([]string{dir})
	if err != nil || len(docs) != 2 || docs[0].Title != "New" {
		t.Fatalf("%v %+v", err, docs)
	}
}
