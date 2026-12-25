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

const serveDetectReply = `{"path":"/w/app","directory":"/w/app","isDirectory":true,"notes":[],
	"static":{"id":"static","label":"static","command":"python3","args":["-m","http.server","8123"],"display":"python3 -m http.server 8123","title":"static","port":8123,"url":"http://127.0.0.1:8123/"},
	"commands":[{"id":"package.json:dev","label":"dev","source":"package.json","command":"pnpm","args":["dev"],"display":"pnpm dev","title":"pnpm dev · app","serveLike":true,"running":null},
	{"id":"package.json:preview","label":"preview","source":"package.json","command":"pnpm","args":["preview"],"display":"pnpm preview","title":"preview","running":{"processId":"p7","ports":[4173]}}]}`

func TestServeRunStartsTheEntryInItsFolderAndWaitsForItToListen(t *testing.T) {
	c := &scriptedCaller{results: map[string]string{
		"serve.detect":        serveDetectReply,
		"sm.connect":          `{"sessionManagerId":"sm1"}`,
		"process.spawn":       `{"processId":"p9"}`,
		"serve.waitListening": `{"listening":true,"ports":[5173]}`,
	}}
	r, err := serveRun(c, "/w/app", "dev", true, 30)
	if err != nil {
		t.Fatal(err)
	}
	if r["url"] != "http://localhost:5173/" || r["operationId"] != "op-p9" || r["processId"] != "p9" || r["listening"] != true {
		t.Fatalf("result %v", r)
	}
	var spawn, wait map[string]any
	for _, call := range c.calls {
		switch call.Method {
		case "process.spawn":
			spawn = call.Params
		case "serve.waitListening":
			wait = call.Params
		}
	}
	if spawn["cwd"] != "/w/app" || spawn["command"] != "pnpm" || spawn["sessionManagerId"] != "sm1" {
		t.Fatalf("spawn %v", spawn)
	}
	// A served folder or dev server never ends: the daemon books it as a service only because it is told so.
	if spawn["longLived"] != true {
		t.Fatalf("a serve entry must be started long-lived: %v", spawn)
	}
	if wait["entryId"] != "package.json:dev" || wait["timeoutMs"] != float64(30000) {
		t.Fatalf("wait %v", wait)
	}
}

// Only a server asks to be run again after the session server stopped. serve.detect lists the project's other scripts
// too, and those are commands: a deploy must never repeat because it was started from the same list.
func TestServeRunAsksForARerunOnlyForAServer(t *testing.T) {
	const detect = `{"path":"/w/app","directory":"/w/app","isDirectory":true,"notes":[],
	"static":{"id":"static","label":"static","command":"python3","args":["-m","http.server","8123"],"port":8123,"url":"http://127.0.0.1:8123/"},
	"commands":[{"id":"package.json:dev","label":"dev","command":"pnpm","args":["dev"],"serveLike":true},
	{"id":"package.json:build","label":"build","command":"pnpm","args":["run","build"],"serveLike":false},
	{"id":"package.json:deploy","label":"deploy","command":"pnpm","args":["run","deploy"]}]}`
	for entry, want := range map[string]bool{"dev": true, "static": true, "build": false, "deploy": false} {
		c := &scriptedCaller{results: map[string]string{
			"serve.detect": detect, "sm.connect": `{"sessionManagerId":"sm1"}`, "process.spawn": `{"processId":"p9"}`,
		}}
		if _, err := serveRun(c, "/w/app", entry, false, 30); err != nil {
			t.Fatalf("%s: %v", entry, err)
		}
		if _, sent := lastSpawn(c)["rerun"]; sent != want {
			t.Errorf("%s: rerun sent = %v, want %v", entry, sent, want)
		}
	}
	// A command line is no entry: serve never starts one, with or without a re-run.
	c := &scriptedCaller{results: map[string]string{"serve.detect": detect}}
	if _, err := serveRun(c, "/w/app", "pnpm dev", false, 30); err == nil || lastSpawn(c) != nil {
		t.Fatalf("serve started something the daemon did not list: %v", err)
	}
}

func TestServeRunNeverStartsOneAlreadyRunning(t *testing.T) {
	c := &scriptedCaller{results: map[string]string{"serve.detect": serveDetectReply}}
	r, err := serveRun(c, "/w/app", "preview", true, 30)
	if err != nil {
		t.Fatal(err)
	}
	if r["alreadyRunning"] != true || r["url"] != "http://localhost:4173/" || r["processId"] != "p7" {
		t.Fatalf("result %v", r)
	}
	for _, call := range c.calls {
		if call.Method == "process.spawn" {
			t.Fatal("an entry already running was started again")
		}
	}
}

func TestServeRunNoWaitReturnsOnceStarted(t *testing.T) {
	c := &scriptedCaller{results: map[string]string{
		"serve.detect": serveDetectReply, "sm.connect": `{"sessionManagerId":"sm1"}`, "process.spawn": `{"processId":"p9"}`,
	}}
	r, err := serveRun(c, "/w/app", "static", false, 30)
	if err != nil || r["processId"] != "p9" || r["url"] != nil {
		t.Fatalf("%v %v", r, err)
	}
	for _, call := range c.calls {
		if call.Method == "serve.waitListening" {
			t.Fatal("no_wait still waited")
		}
	}
}

func TestServeMCPToolsAreListedAndRequireAPath(t *testing.T) {
	have := map[string]mcpTool{}
	for _, tool := range mcpTools() {
		have[tool.Name] = tool
	}
	list, ok := have["serve_list"]
	if !ok {
		t.Fatal("bctl mcp does not list serve_list")
	}
	if req, _ := list.InputSchema["required"].([]string); strings.Join(req, ",") != "path" {
		t.Errorf("serve_list requires %v", req)
	}
	run, ok := have["serve_run"]
	if !ok {
		t.Fatal("bctl mcp does not list serve_run")
	}
	if req, _ := run.InputSchema["required"].([]string); strings.Join(req, ",") != "path,entry" {
		t.Errorf("serve_run requires %v", req)
	}
	if _, err := run.handler(nil, map[string]any{"path": "/w", "entry": "dev", "timeout": float64(500)}); err == nil {
		t.Error("serve_run accepted a 500s timeout")
	}
	if _, err := list.handler(nil, map[string]any{}); err == nil {
		t.Error("serve_list ran with no path")
	}
}
