package main

import (
	"encoding/json"
	"errors"
	"os"
	"path/filepath"
	"regexp"
	"strings"
	"testing"
)

// scriptedCaller answers each method with a fixed result or error, and records what it was asked.
type scriptedCaller struct {
	results map[string]string
	errs    map[string]error
	calls   []fakeCall
}

func (s *scriptedCaller) Call(method string, params any) (json.RawMessage, error) {
	raw, _ := json.Marshal(params)
	var p map[string]any
	_ = json.Unmarshal(raw, &p)
	s.calls = append(s.calls, fakeCall{method, p})
	if err := s.errs[method]; err != nil {
		return nil, err
	}
	if r, ok := s.results[method]; ok {
		return json.RawMessage(r), nil
	}
	return nil, &RPCError{Code: -32601, Message: "Method '" + method + "' not found"}
}

const daemonCapsReply = `{"version":"1.4.0+abc123","instanceId":"inst-1","instance":"dev","pid":4242,"window":true,
	"methods":["events.subscribe","msg.send","process.watch","server.capabilities","window.call"],
	"features":["msg.send.whenReady"]}`

func reportJSON(t *testing.T, r capabilitiesReport) map[string]any {
	t.Helper()
	data, err := json.Marshal(r)
	if err != nil {
		t.Fatal(err)
	}
	var m map[string]any
	if err := json.Unmarshal(data, &m); err != nil {
		t.Fatal(err)
	}
	return m
}

// The shape agnt reads: top-level version/verbs/mcpTools/daemon/window/features, the daemon's identity
// and its own method and feature lists, and each feature evaluated against them.
func TestCapabilitiesReportsTheDaemonsAnswerAndEvaluatesEachFeature(t *testing.T) {
	c := &scriptedCaller{results: map[string]string{"server.capabilities": daemonCapsReply}}
	m := reportJSON(t, buildCapabilities(c, nil, ""))

	for _, k := range []string{"version", "verbs", "mcpTools", "daemon", "window", "features"} {
		if _, ok := m[k]; !ok {
			t.Fatalf("report has no %q: %v", k, m)
		}
	}
	if m["version"] != version {
		t.Errorf("version = %v", m["version"])
	}
	d := m["daemon"].(map[string]any)
	if d["reachable"] != true || d["version"] != "1.4.0+abc123" || d["instanceId"] != "inst-1" || d["instance"] != "dev" || d["pid"] != 4242.0 {
		t.Errorf("daemon = %v", d)
	}
	if len(d["methods"].([]any)) != 5 || d["features"].([]any)[0] != "msg.send.whenReady" {
		t.Errorf("daemon lists = %v %v", d["methods"], d["features"])
	}
	if _, has := d["error"]; has {
		t.Errorf("a reachable daemon carries no error: %v", d)
	}
	if m["window"].(map[string]any)["reachable"] != true {
		t.Errorf("window = %v", m["window"])
	}
	f := m["features"].(map[string]any)
	for _, name := range []string{"term.watch", "msg.send.whenReady", "open.panel.json", "browser.navigate", "events.watch"} {
		if f[name] != true {
			t.Errorf("feature %s = %v, want true", name, f[name])
		}
	}
	if len(f) != len(cliFeatures) {
		t.Errorf("features = %v, want one per cliFeature", f)
	}
}

// A feature is only as available as what the daemon serves: a method it lacks, or an option it never
// declared, is false — never assumed from beaglectl's own version.
func TestCapabilitiesAFeatureNeedsWhatTheDaemonServes(t *testing.T) {
	c := &scriptedCaller{results: map[string]string{"server.capabilities": `{"version":"1","instanceId":"i","instance":"default","pid":1,
		"window":false,"methods":["msg.send","server.capabilities"],"features":[]}`}}
	r := buildCapabilities(c, nil, "")
	if r.Features["msg.send.whenReady"] {
		t.Error("msg.send without the whenReady feature must not report msg.send.whenReady")
	}
	if r.Features["term.watch"] || r.Features["open.panel.json"] {
		t.Errorf("features without their methods: %v", r.Features)
	}
	if r.Window.Reachable {
		t.Error("window reachable must be the daemon's answer")
	}
	if m := reportJSON(t, r); len(m["daemon"].(map[string]any)["features"].([]any)) != 0 {
		t.Error("an empty feature list is [], not null")
	}
}

func TestCapabilitiesUnreachableDaemonIsAnAnswerNotAFailure(t *testing.T) {
	m := reportJSON(t, buildCapabilities(nil, errors.New("no running session server found"), "wsl://Ubuntu"))
	d := m["daemon"].(map[string]any)
	if d["reachable"] != false || !strings.Contains(d["error"].(string), "no running session server") || d["host"] != "wsl://Ubuntu" {
		t.Fatalf("daemon = %v", d)
	}
	for _, k := range []string{"version", "instanceId", "instance", "pid", "methods", "features"} {
		if v, ok := d[k]; !ok || v != nil {
			t.Errorf("daemon.%s = %v (present %v), want null", k, v, ok)
		}
	}
	if m["window"].(map[string]any)["reachable"] != false {
		t.Error("no daemon, no window through it")
	}
	for name, ok := range m["features"].(map[string]any) {
		if ok != false {
			t.Errorf("feature %s available with no daemon", name)
		}
	}
	if len(m["verbs"].([]any)) == 0 || len(m["mcpTools"].([]any)) == 0 {
		t.Error("beaglectl's own verbs and tools are known without a daemon")
	}
}

// A daemon from before server.capabilities is reachable and identified from health, and every feature
// that needs it is false (unknown is not "yes").
func TestCapabilitiesAnOlderDaemonFallsBackToHealth(t *testing.T) {
	c := &scriptedCaller{results: map[string]string{"health": `{"status":"ok","pid":7,"instanceId":"old-1"}`}}
	r := buildCapabilities(c, nil, "")
	if !r.Daemon.Reachable || r.Daemon.InstanceID == nil || *r.Daemon.InstanceID != "old-1" || *r.Daemon.PID != 7 {
		t.Fatalf("daemon = %+v", r.Daemon)
	}
	if r.Daemon.Methods != nil || r.Daemon.Version != nil || !strings.Contains(r.Daemon.Error, "older") {
		t.Fatalf("an old daemon's lists are unknown: %+v", r.Daemon)
	}
	for name, ok := range r.Features {
		if ok {
			t.Errorf("feature %s reported for a daemon that cannot say", name)
		}
	}
}

// The verbs are the dispatch table itself: every command, nothing hidden, no aliases.
func TestCapabilitiesVerbsAreTheDispatchTable(t *testing.T) {
	verbs := commandNames()
	has := set(verbs)
	for _, v := range []string{"open", "term", "msg", "browser", "capabilities", "events"} {
		if !has[v] {
			t.Errorf("verbs lack %s: %v", v, verbs)
		}
	}
	if has["wait"] || has["template"] || has["--help"] {
		t.Errorf("hidden commands and aliases are not verbs: %v", verbs)
	}
	for _, f := range cliFeatures {
		if findCommand(f.verb) == nil {
			t.Errorf("feature %s rides verb %s, which beaglectl does not dispatch", f.name, f.verb)
		}
	}
}

// Every method and daemon feature a cliFeature needs is one the daemon's source registers or declares,
// so a renamed RPC fails here instead of silently reporting the feature unavailable forever.
func TestCapabilitiesFeaturesNameWhatTheDaemonRegisters(t *testing.T) {
	root := filepath.Join("..", "..", "src", "BeagleTerm.SessionServer")
	if _, err := os.Stat(root); err != nil {
		t.Skip("no daemon source beside this checkout")
	}
	methods, features := map[string]bool{}, map[string]bool{}
	reg := regexp.MustCompile(`Register\("([a-zA-Z.]+)"`)
	feat := regexp.MustCompile(`Feature\("([a-zA-Z.]+)"\)`)
	_ = filepath.Walk(root, func(p string, info os.FileInfo, err error) error {
		if err != nil || info.IsDir() || !strings.HasSuffix(p, ".cs") {
			return nil
		}
		src, _ := os.ReadFile(p)
		for _, m := range reg.FindAllStringSubmatch(string(src), -1) {
			methods[m[1]] = true
		}
		for _, m := range feat.FindAllStringSubmatch(string(src), -1) {
			features[m[1]] = true
		}
		return nil
	})
	if len(methods) == 0 {
		t.Fatal("found no Register calls in the daemon source")
	}
	for _, f := range cliFeatures {
		if !methods[f.method] {
			t.Errorf("feature %s needs daemon method %s, which no handler registers", f.name, f.method)
		}
		if f.daemonFeature != "" && !features[f.daemonFeature] {
			t.Errorf("feature %s needs daemon feature %s, which no handler declares", f.name, f.daemonFeature)
		}
	}
}

func TestCapabilitiesMCPToolAnswersTheSameReport(t *testing.T) {
	sock := serveMany(t, func(req map[string]any) []string {
		if req["method"] == "server.capabilities" {
			return reply(req, strings.Join(strings.Fields(daemonCapsReply), "")) // one line on the wire
		}
		return reply(req, `{}`)
	})
	r := runMCP(t, sock, call(1, "beagleterm_capabilities", `{}`))
	text, isErr := toolText(t, r["1"])
	if isErr {
		t.Fatalf("tool failed: %s", text)
	}
	var m map[string]any
	if err := json.Unmarshal([]byte(text), &m); err != nil {
		t.Fatalf("not JSON: %s", text)
	}
	if m["daemon"].(map[string]any)["instanceId"] != "inst-1" || m["features"].(map[string]any)["term.watch"] != true {
		t.Fatalf("report = %s", text)
	}
	found := false
	for _, n := range m["mcpTools"].([]any) {
		found = found || n == "beagleterm_capabilities"
	}
	if !found {
		t.Error("the report lists the tool itself")
	}
}

func TestCapabilitiesTextSaysWhatIsReachable(t *testing.T) {
	var b strings.Builder
	writeCapabilitiesText(&b, buildCapabilities(nil, errors.New("no socket"), ""))
	if !strings.Contains(b.String(), "NOT REACHABLE (no socket)") || !strings.Contains(b.String(), "term.watch") {
		t.Fatalf("text = %s", b.String())
	}
}

// browser watch is available with the daemon's method; its --bodies opt-in only when the daemon declares it.
func TestCapabilitiesBrowserWatchAndItsBodiesOption(t *testing.T) {
	c := &scriptedCaller{results: map[string]string{"server.capabilities": `{"version":"1","instanceId":"i","instance":"default","pid":1,
		"window":true,"methods":["browser.watch","server.capabilities"],"features":[]}`}}
	r := buildCapabilities(c, nil, "")
	if !r.Features["browser.watch"] || r.Features["browser.watch.bodies"] {
		t.Errorf("method without the bodies feature: %v", r.Features)
	}
	c = &scriptedCaller{results: map[string]string{"server.capabilities": `{"version":"1","instanceId":"i","instance":"default","pid":1,
		"window":true,"methods":["browser.watch","server.capabilities"],"features":["browser.watch.bodies"]}`}}
	if r = buildCapabilities(c, nil, ""); !r.Features["browser.watch.bodies"] {
		t.Errorf("declared bodies feature not reported: %v", r.Features)
	}
}
