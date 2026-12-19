package main

import (
	"bytes"
	"encoding/json"
	"strings"
	"testing"
)

const serveAnswer = `{
  "path": "/w/web", "directory": "/w/web", "isDirectory": true,
  "static": {"id": "static", "label": "Serve folder (static)", "command": "python3",
             "args": ["-m","http.server","8123","--bind","127.0.0.1"], "display": "python3 -m http.server 8123 --bind 127.0.0.1",
             "title": "static · web", "port": 8123, "url": "http://127.0.0.1:8123/"},
  "commands": [
    {"id": "package.json:dev", "label": "dev", "source": "package.json", "command": "pnpm", "args": ["dev"],
     "display": "pnpm dev", "title": "pnpm dev · web", "serveLike": true,
     "running": {"processId": "p-7", "name": "pnpm dev · web", "ports": [5173]}},
    {"id": "deno.json:dev", "label": "dev", "source": "deno.json", "command": "deno", "args": ["task","dev"],
     "display": "deno task dev", "title": "deno task dev · web", "serveLike": true},
    {"id": "package.json:build", "label": "build", "source": "package.json", "command": "pnpm", "args": ["run","build"],
     "display": "pnpm run build", "title": "pnpm run build · web"}
  ],
  "notes": ["Procfile is a link and was not followed"]
}`

func decodeServe(t *testing.T) serveDetect {
	t.Helper()
	var d serveDetect
	if err := json.Unmarshal([]byte(serveAnswer), &d); err != nil {
		t.Fatal(err)
	}
	return d
}

func TestParseServeArgsDefaultsToListingHere(t *testing.T) {
	o, err := parseServeArgs(nil)
	if err != nil || o.sub != "list" || o.path != "" || o.timeoutSec != 60 {
		t.Fatalf("got %+v, %v", o, err)
	}
	o, err = parseServeArgs([]string{"/srv/site", "--json"})
	if err != nil || o.sub != "list" || o.path != "/srv/site" || !o.json {
		t.Fatalf("got %+v, %v", o, err)
	}
}

func TestParseServeArgsRunNeedsAnEntryAndTakesOnePath(t *testing.T) {
	o, err := parseServeArgs([]string{"run", "dev", "/w/web", "--no-wait", "--timeout", "20"})
	if err != nil || o.sub != "run" || o.entry != "dev" || o.path != "/w/web" || !o.noWait || o.timeoutSec != 20 {
		t.Fatalf("got %+v, %v", o, err)
	}
	if _, err := parseServeArgs([]string{"run"}); err == nil {
		t.Fatal("run with no entry must be refused")
	}
	if _, err := parseServeArgs([]string{"run", "dev", "a", "b"}); err == nil {
		t.Fatal("two paths must be refused")
	}
	if _, err := parseServeArgs([]string{"--timeout", "0"}); err == nil {
		t.Fatal("a zero timeout must be refused")
	}
	if _, err := parseServeArgs([]string{"--bogus"}); err == nil {
		t.Fatal("an unknown flag must be refused")
	}
}

func TestPickServeEntryByIdLabelOrStatic(t *testing.T) {
	d := decodeServe(t)
	if e, err := pickServeEntry(d, "build"); err != nil || e.ID != "package.json:build" {
		t.Fatalf("by label: %+v, %v", e, err)
	}
	if e, err := pickServeEntry(d, "deno.json:dev"); err != nil || e.Display != "deno task dev" {
		t.Fatalf("by id: %+v, %v", e, err)
	}
	if e, err := pickServeEntry(d, "static"); err != nil || e.URL != "http://127.0.0.1:8123/" {
		t.Fatalf("static: %+v, %v", e, err)
	}
	// Two configs both name "dev": the user is told which ids to choose from, never given the first.
	if _, err := pickServeEntry(d, "dev"); err == nil || !strings.Contains(err.Error(), "package.json:dev") || !strings.Contains(err.Error(), "deno.json:dev") {
		t.Fatalf("ambiguous label: %v", err)
	}
	if _, err := pickServeEntry(d, "storybook"); err == nil {
		t.Fatal("an unknown entry must be refused")
	}
}

func TestPickServeEntryStaticUnavailableSaysWhy(t *testing.T) {
	d := serveDetect{Directory: "/x", Static: &serveEntry{ID: "static", Reason: "install Python 3"}}
	if _, err := pickServeEntry(d, "static"); err == nil || err.Error() != "install Python 3" {
		t.Fatalf("got %v", err)
	}
}

func TestWriteServeListShowsCommandsRunningStateAndNotes(t *testing.T) {
	var b bytes.Buffer
	writeServeList(&b, decodeServe(t))
	out := b.String()
	for _, want := range []string{
		"/w/web",
		"static", "python3 -m http.server 8123 --bind 127.0.0.1  -> http://127.0.0.1:8123/",
		"package.json:dev", "pnpm dev  [running p-7 :5173]",
		"pnpm run build",
		"note: Procfile is a link",
	} {
		if !strings.Contains(out, want) {
			t.Errorf("list lacks %q:\n%s", want, out)
		}
	}
	b.Reset()
	writeServeList(&b, serveDetect{Directory: "/empty"})
	if !strings.Contains(b.String(), "nothing to serve here") {
		t.Errorf("empty folder: %s", b.String())
	}
}

func TestServePathIsAbsoluteHereAndRequiredForAHost(t *testing.T) {
	if p, err := servePath("", ""); err != nil || !strings.HasPrefix(p, "/") && !strings.Contains(p, ":\\") {
		t.Fatalf("here: %q, %v", p, err)
	}
	if _, err := servePath("", "wsl://Ubuntu"); err == nil {
		t.Fatal("a host with no path must be refused")
	}
	if p, _ := servePath("/srv/site", "ssh://box"); p != "/srv/site" {
		t.Fatalf("a host's path is sent as given: %q", p)
	}
}

func TestServeURLPrefersTheStaticPageElseTheFirstPort(t *testing.T) {
	if u := serveURL(serveEntry{URL: "http://127.0.0.1:9/a.html"}, []int{3000}); u != "http://127.0.0.1:9/a.html" {
		t.Fatal(u)
	}
	if u := serveURL(serveEntry{}, []int{3000, 3001}); u != "http://localhost:3000/" {
		t.Fatal(u)
	}
	if u := serveURL(serveEntry{}, nil); u != "" {
		t.Fatal(u)
	}
}
