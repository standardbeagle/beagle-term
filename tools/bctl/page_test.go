package main

import (
	"crypto/sha256"
	"encoding/base64"
	"encoding/hex"
	"encoding/json"
	"os"
	"path/filepath"
	"strings"
	"testing"
)

// pageDaemon takes pages in parts, as the daemon does. lose drops the first finished upload, as a daemon replaced meanwhile.
type pageDaemon struct {
	t      *testing.T
	old    bool
	lose   bool
	begun  int
	sha    string
	html   []byte
	posted map[string]any
	method string
}

func (d *pageDaemon) Call(method string, params any) (json.RawMessage, error) {
	b, _ := json.Marshal(params)
	var p map[string]any
	_ = json.Unmarshal(b, &p)
	switch method {
	case "page.begin":
		if d.old {
			return nil, &RPCError{Code: -32601, Message: "Method not found"}
		}
		d.begun++
		d.html, d.sha = nil, p["sha256"].(string)
		return json.RawMessage(`{"page":"pg-1","partBytes":100000,"maxBytes":16777216}`), nil
	case "page.part":
		if int(p["offset"].(float64)) != len(d.html) {
			d.t.Fatalf("part at %v, have %d", p["offset"], len(d.html))
		}
		part, err := base64.StdEncoding.DecodeString(p["data"].(string))
		if err != nil || len(part) > 100000 {
			d.t.Fatalf("bad part: %v, %d bytes", err, len(part))
		}
		d.html = append(d.html, part...)
		return json.RawMessage(`{}`), nil
	case "surface.waitEvent":
		return json.RawMessage(`{"events":[{"type":"action","actionId":"approve"}]}`), nil
	}
	if p["page"] != nil && d.lose {
		d.lose = false
		return nil, &RPCError{Code: -32602, Message: "No such page upload", Data: json.RawMessage(`{"reason":"no-upload"}`)}
	}
	d.method, d.posted = method, p
	return json.RawMessage(`{}`), nil
}

func (d *pageDaemon) check(want string) {
	d.t.Helper()
	sum := sha256.Sum256(d.html)
	if string(d.html) != want || hex.EncodeToString(sum[:]) != d.sha || d.posted["page"] != "pg-1" {
		d.t.Fatalf("the page did not arrive whole: %d bytes of %d, posted %v", len(d.html), len(want), d.posted["page"])
	}
}

func writeTestPage(t *testing.T, html string, files map[string][]byte) string {
	t.Helper()
	dir := t.TempDir()
	for name, b := range files {
		if err := os.WriteFile(filepath.Join(dir, name), b, 0o600); err != nil {
			t.Fatal(err)
		}
	}
	p := filepath.Join(dir, "page.html")
	if err := os.WriteFile(p, []byte(html), 0o600); err != nil {
		t.Fatal(err)
	}
	return p
}

func TestAPageFileGoesInPartsForEveryKindOfPost(t *testing.T) {
	html := "<h1>Report</h1><p>" + strings.Repeat("é", 700_000) + "</p>"
	file := writeTestPage(t, html, nil)
	noInput := func() (string, error) { return "", nil }
	var out, errOut strings.Builder

	d := &pageDaemon{t: t, lose: true}
	if code := runSurface(d, "post", []string{"r", "--html-file", file, "--title", "R"}, false, noInput, &out, &errOut); code != 0 {
		t.Fatal(errOut.String())
	}
	d.check(html)
	if d.posted["kind"] != "frame" || d.posted["data"].(map[string]any)["html"] != nil || d.begun != 2 {
		t.Fatalf("kind %v, begun %d (a lost upload is sent once more)", d.posted["kind"], d.begun)
	}

	d = &pageDaemon{t: t}
	if code := runSurface(d, "ask", []string{"r", "--html-file", file}, false, noInput, &out, &errOut); code != 0 {
		t.Fatal(errOut.String())
	}
	d.check(html)
	fields := d.posted["data"].(map[string]any)["fields"].([]any)
	if d.posted["kind"] != "frame" || fields[0].(map[string]any)["name"] != ownWords {
		t.Fatalf("a page that asks ends with the user's own words: %v %v", d.posted["kind"], fields)
	}

	d = &pageDaemon{t: t}
	env := noticeTestEnv("", nil)
	env.readFile = os.ReadFile
	if code := runNotice(d, "post", []string{"--html-file", file, "--title", "Which?", "--option", "a=A", "--option", "b=B"}, false, env, &out, &errOut); code != 0 {
		t.Fatal(errOut.String())
	}
	d.check(html)
	if d.posted["question"] == nil || d.posted["html"] != nil {
		t.Fatal("the question goes with the page")
	}
}

func TestAnInterviewKeepsItsReportThroughLaterRounds(t *testing.T) {
	html := "<h1>Report</h1>" + strings.Repeat("x", 300_000)
	d := &pageDaemon{t: t}
	if err := publish(d, interviewRequest{ID: "iv", Page: html}, map[string]any{"round": 1}, false); err != nil {
		t.Fatal(err)
	}
	d.check(html)
	data := d.posted["data"].(map[string]any)
	if data["report"] != true || data["app"] != interviewApp {
		t.Fatalf("%v", data)
	}
	if err := publish(d, interviewRequest{ID: "iv"}, data, true); err != nil {
		t.Fatal(err)
	}
	if d.method != "surface.update" || d.posted["page"] != nil || d.posted["data"].(map[string]any)["html"] != nil {
		t.Fatal("a later round leaves the page that is up alone")
	}
	if err := publish(d, interviewRequest{ID: "iv2"}, map[string]any{}, false); err != nil || d.posted["data"].(map[string]any)["html"] != interviewHTML {
		t.Fatal("an interview without a report is as it was")
	}
}

func TestAPagesPicturesArePutIn_AndWhatCannotShowIsNamed(t *testing.T) {
	png := []byte("\x89PNG\r\n\x1a\nxxxx")
	file := writeTestPage(t, `<img alt="a" src="shot.png"><img src=shot.png><img src='https://example.invalid/x.png'><img src="notes.txt">`+
		`<img src="data:image/png;base64,AAAA"><script src="app.js"></script><img src="/etc/hostname">`,
		map[string][]byte{"shot.png": png, "notes.txt": []byte("secret")})
	html, missing, err := readPage(os.ReadFile, file)
	if err != nil {
		t.Fatal(err)
	}
	want := `src="data:image/png;base64,` + base64.StdEncoding.EncodeToString(png) + `"`
	if strings.Count(html, want) != 2 || strings.Contains(html, base64.StdEncoding.EncodeToString([]byte("secret"))) {
		t.Fatalf("pictures: %s", html)
	}
	if got := strings.Join(missing, " "); got != "https://example.invalid/x.png notes.txt app.js /etc/hostname" {
		t.Fatalf("missing: %s", got)
	}
	if _, _, err := readPage(os.ReadFile, writeTestPage(t, "caf\xe9", nil)); err == nil || !strings.Contains(err.Error(), "UTF-8") {
		t.Fatalf("not UTF-8: %v", err)
	}
	if _, _, err := readPage(os.ReadFile, writeTestPage(t, strings.Repeat("x", maxPageBytes+1), nil)); err == nil || !strings.Contains(err.Error(), "16 MB") {
		t.Fatalf("too large: %v", err)
	}
}

func TestPicturesAreFoundWhereABrowserLooksForThem(t *testing.T) {
	png := []byte("\x89PNG\r\n\x1a\nxxxx")
	data := "data:image/png;base64," + base64.StdEncoding.EncodeToString(png)
	script := `<script>const a = '<img src="shot.png">';</script><!-- <img src="shot.png"> --><textarea><img src="shot.png"></textarea>`
	file := writeTestPage(t, script+`<IMG SRC = "a&amp;b.png" data-src="lazy.png" title="a > b"><img srcset="shot.png 1x, gone.png 2x">`+
		`<style>body{background:url('shot.png')}</style><p style="background:url(shot.png)">x</p><video poster="shot.png"></video>`+
		`<svg><image xlink:href="shot.png"/><use href="#part"/></svg><img src="shots">`,
		map[string][]byte{"shot.png": png, "a&b.png": png})
	if err := os.Mkdir(filepath.Join(filepath.Dir(file), "shots"), 0o700); err != nil {
		t.Fatal(err)
	}
	html, missing, err := readPage(os.ReadFile, file)
	if err != nil {
		t.Fatal(err)
	}
	want := script + `<IMG SRC = "` + data + `" data-src="lazy.png" title="a > b"><img srcset="` + data + ` 1x, gone.png 2x">` +
		`<style>body{background:url(` + data + `)}</style><p style="background:url(` + data + `)">x</p><video poster="` + data + `"></video>` +
		`<svg><image xlink:href="` + data + `"/><use href="#part"/></svg><img src="shots">`
	if html != want {
		t.Fatalf("got  %s\nwant %s", html, want)
	}
	if got := strings.Join(missing, " "); got != "gone.png shots" {
		t.Fatalf("missing: %s", got)
	}
}

func TestAPageThatEndsInTheMiddleOfATagIsLeftAsItIs(t *testing.T) {
	for _, page := range []string{"<", "<img src=", `<img src="a.png`, "<!-- <img src=a.png>", "a < b", "<script>", "<img srcset"} {
		got := rewritePictures(page, func(string) (string, bool) { return "X", true }, func(string) {})
		if got != page {
			t.Errorf("%q became %q", page, got)
		}
	}
}

func TestAnOlderHostTakesWhatFitsOneRequest_AndSaysItsLimit(t *testing.T) {
	d := &pageDaemon{t: t, old: true}
	params := func(n int) map[string]any {
		return map[string]any{"id": "r", "kind": "frame", "data": map[string]any{"html": strings.Repeat("x", n)}}
	}
	if _, err := callWithPage(d, "surface.post", params(400*1024)); err != nil || d.posted["data"].(map[string]any)["html"] == nil {
		t.Fatalf("400 KB: %v", err)
	}
	if _, err := callWithPage(d, "surface.post", params(600*1024)); err == nil || !strings.Contains(err.Error(), "600 KB") || !strings.Contains(err.Error(), "512 KB") {
		t.Fatalf("600 KB: %v", err)
	}
}
