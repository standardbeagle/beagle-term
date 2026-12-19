package main

import (
	"encoding/json"
	"errors"
	"strings"
	"sync"
	"testing"
)

const listing = `{"daemonInstanceId":"d","rev":3,"desktops":[
 {"id":"aaaa1111","name":"main","processes":[{"id":"t-1","name":"shell","daemonProcessId":"proc-1"},{"id":"t-2","name":"claude","daemonProcessId":"proc-2"}]},
 {"id":"bbbb2222","name":"Fleet","processes":[{"id":"t-3","name":"claude","daemonProcessId":"proc-3"}]}
],"elsewhere":[{"id":"cccc3333","name":"win","owner":"WINBOX","detached":false,"processes":[]}]}`

// The daemon's answers to desktop.resolve for the references these tests type, as the daemon would
// give them over the listing above (its own desktops and the "elsewhere" ones together). The rule
// itself is the daemon's (DesktopReference, tested in C#); the CLI only acts on the verdict.
var desktopAnswers = map[string]string{
	"fleet":      `{"match":"one","id":"bbbb2222","name":"Fleet","local":true}`,
	"Fleet":      `{"match":"one","id":"bbbb2222","name":"Fleet","local":true}`,
	"aaaa":       `{"match":"one","id":"aaaa1111","name":"main","local":true}`,
	"main":       `{"match":"one","id":"aaaa1111","name":"main","local":true}`,
	"win":        `{"match":"one","id":"cccc3333","name":"win","owner":"WINBOX","local":false}`,
	"buildhost2": `{"match":"ambiguous","candidates":[{"id":"dddd4444","name":"buildhost2","local":true},{"id":"eeee5555","name":"buildhost2","owner":"WINBOX","local":false}]}`,
}

var processAnswers = map[string]string{
	"proc-1":  `{"match":"one","id":"t-1","name":"shell","desktopId":"aaaa1111","local":true}`,
	"shell":   `{"match":"one","id":"t-1","name":"shell","desktopId":"aaaa1111","local":true}`,
	"t-1":     `{"match":"one","id":"t-1","name":"shell","desktopId":"aaaa1111","local":true}`,
	"proc-3":  `{"match":"one","id":"t-3","name":"claude","desktopId":"bbbb2222","local":true}`,
	"claude":  `{"match":"ambiguous","candidates":[{"id":"t-2","name":"claude","desktopName":"main","local":true},{"id":"t-3","name":"claude","desktopName":"Fleet","local":true}]}`,
	"winterm": `{"match":"one","id":"w-1","name":"winterm","desktopId":"cccc3333","owner":"WINBOX","local":false}`,
}

func answerFor(table map[string]string, ref any) string {
	r, ok := ref.(string)
	if !ok {
		return ""
	}
	if a, ok := table[r]; ok {
		return a
	}
	return `{"match":"none","candidates":[]}`
}

// fakeDesktopDaemon answers desktop.list and desktop.resolve and records every other call.
type fakeDesktopDaemon struct {
	mu       sync.Mutex
	calls    []map[string]any
	resolves int
	err      string // a JSON-RPC error object returned for every other call, when set
}

func (f *fakeDesktopDaemon) handle(req map[string]any) []string {
	if req["method"] == "desktop.list" {
		// One frame per line: the readable constant above is multi-line.
		return reply(req, strings.ReplaceAll(listing, "\n", ""))
	}
	if req["method"] == "desktop.resolve" {
		f.mu.Lock()
		f.resolves++
		f.mu.Unlock()
		p, _ := req["params"].(map[string]any)
		parts := []string{}
		if d := answerFor(desktopAnswers, p["desktop"]); d != "" {
			parts = append(parts, `"desktop":`+d)
		}
		if pr := answerFor(processAnswers, p["process"]); pr != "" {
			parts = append(parts, `"process":`+pr)
		}
		return reply(req, "{"+strings.Join(parts, ",")+"}")
	}
	f.mu.Lock()
	f.calls = append(f.calls, req)
	f.mu.Unlock()
	if f.err != "" {
		b, _ := json.Marshal(req["id"])
		return []string{`{"jsonrpc":"2.0","id":` + string(b) + `,"error":` + f.err + `}`}
	}
	return reply(req, `{"ok":true,"rev":4}`)
}

func (f *fakeDesktopDaemon) last(t *testing.T) (string, map[string]any) {
	t.Helper()
	f.mu.Lock()
	defer f.mu.Unlock()
	if len(f.calls) == 0 {
		t.Fatal("no call was made")
	}
	c := f.calls[len(f.calls)-1]
	p, _ := c["params"].(map[string]any)
	return c["method"].(string), p
}

func runDesktop(t *testing.T, f *fakeDesktopDaemon, sub string, args ...string) (json.RawMessage, error) {
	t.Helper()
	sock := serveMany(t, f.handle)
	c, err := Connect(sock)
	if err != nil {
		t.Fatal(err)
	}
	defer c.Close()
	return desktopRun(c, sub, args)
}

func TestDesktopNew_CreatesOnThisHostsDaemon(t *testing.T) {
	f := &fakeDesktopDaemon{}
	if _, err := runDesktop(t, f, "new", "my", "fleet"); err != nil {
		t.Fatal(err)
	}
	m, p := f.last(t)
	if m != "desktop.create" || p["name"] != "my fleet" {
		t.Fatalf("%s %v", m, p)
	}
}

func TestDesktopRename_ResolvesANameToTheId(t *testing.T) {
	f := &fakeDesktopDaemon{}
	if _, err := runDesktop(t, f, "rename", "fleet", "The", "Fleet"); err != nil {
		t.Fatal(err)
	}
	m, p := f.last(t)
	if m != "desktop.rename" || p["id"] != "bbbb2222" || p["name"] != "The Fleet" {
		t.Fatalf("%s %v", m, p)
	}
}

func TestDesktopCloseAndAttach_AreDetachAndReattach(t *testing.T) {
	f := &fakeDesktopDaemon{}
	if _, err := runDesktop(t, f, "close", "aaaa"); err != nil {
		t.Fatal(err)
	}
	if m, p := f.last(t); m != "desktop.detach" || p["id"] != "aaaa1111" {
		t.Fatalf("%s %v", m, p)
	}
	if _, err := runDesktop(t, f, "attach", "main"); err != nil {
		t.Fatal(err)
	}
	if m, _ := f.last(t); m != "desktop.reattach" {
		t.Fatalf("got %s", m)
	}
}

func TestDesktopMove_ByDaemonProcessIdAndDesktopName(t *testing.T) {
	f := &fakeDesktopDaemon{}
	if _, err := runDesktop(t, f, "move", "proc-1", "Fleet"); err != nil {
		t.Fatal(err)
	}
	m, p := f.last(t)
	if m != "desktop.moveProcess" || p["processId"] != "t-1" || p["toDesktopId"] != "bbbb2222" {
		t.Fatalf("%s %v", m, p)
	}
}

func TestDesktopMove_ToAnotherHostsDesktop_IsForwardedThroughTheWindow_ByTheResolvedIds(t *testing.T) {
	f := &fakeDesktopDaemon{}
	if _, err := runDesktop(t, f, "move", "proc-1", "win"); err != nil {
		t.Fatal(err)
	}
	m, p := f.last(t)
	if m != "desktop.forward" || p["method"] != "desktop.moveProcess" || p["desktop"] != "cccc3333" || p["process"] != "t-1" {
		t.Fatalf("%s %v", m, p)
	}
}

// A reference the daemon knows nothing of is forwarded as typed: the window may reach a host this
// daemon was never told about, and resolves it by the same rule.
func TestDesktopRename_AnUnknownReference_IsForwardedAsTyped(t *testing.T) {
	f := &fakeDesktopDaemon{}
	if _, err := runDesktop(t, f, "rename", "somewhere", "x"); err != nil {
		t.Fatal(err)
	}
	m, p := f.last(t)
	if m != "desktop.forward" || p["desktop"] != "somewhere" {
		t.Fatalf("%s %v", m, p)
	}
}

// "buildhost2" is a desktop on this host AND on another. The CLI used to resolve this host's desktops
// first and silently act on the local one; the daemon now calls it ambiguous over both, and every
// verb refuses, naming each candidate and its host.
func TestDesktop_ANameOnTwoHosts_IsAmbiguousForEveryVerb_AndNamesTheHosts(t *testing.T) {
	for _, argv := range [][]string{
		{"close", "buildhost2"}, {"rename", "buildhost2", "x"}, {"shutdown", "buildhost2"}, {"attach", "buildhost2"},
		{"move", "proc-1", "buildhost2"}, {"focus", "buildhost2"},
	} {
		f := &fakeDesktopDaemon{}
		_, err := runDesktop(t, f, argv[0], argv[1:]...)
		var usage *desktopUsageError
		if !errors.As(err, &usage) || !strings.Contains(usage.msg, "more than one desktop") {
			t.Fatalf("%v: want an ambiguity error, got %v", argv, err)
		}
		if !strings.Contains(usage.msg, "dddd4444  buildhost2  (this host)") || !strings.Contains(usage.msg, "eeee5555  buildhost2  (WINBOX)") {
			t.Fatalf("%v: want both candidates with their hosts, got %q", argv, usage.msg)
		}
		if len(f.calls) != 0 {
			t.Fatalf("%v: nothing may be sent for an ambiguous reference: %v", argv, f.calls)
		}
	}
}

func TestDesktopDockUndockPin_SetPlacement(t *testing.T) {
	f := &fakeDesktopDaemon{}
	if _, err := runDesktop(t, f, "dock", "shell", "--size", "30"); err != nil {
		t.Fatal(err)
	}
	m, p := f.last(t)
	if m != "desktop.setPlacement" || p["processId"] != "t-1" || p["placement"] != "drawer" || p["size"] != float64(30) {
		t.Fatalf("%s %v", m, p)
	}
	if _, err := runDesktop(t, f, "undock", "t-1"); err != nil {
		t.Fatal(err)
	}
	if _, p := f.last(t); p["placement"] != "pane" {
		t.Fatalf("%v", p)
	}
	if _, err := runDesktop(t, f, "pin", "t-1", "--off"); err != nil {
		t.Fatal(err)
	}
	if _, p := f.last(t); p["pinned"] != false {
		t.Fatalf("%v", p)
	}
}

func TestDesktopDock_Column_IsSentForTheDaemonToResolve(t *testing.T) {
	f := &fakeDesktopDaemon{}
	if _, err := runDesktop(t, f, "dock", "shell", "--column", "compact"); err != nil {
		t.Fatal(err)
	}
	if m, p := f.last(t); m != "desktop.setPlacement" || p["placement"] != "drawer" || p["column"] != "compact" {
		t.Fatalf("%s %v", m, p)
	}
	if _, err := runDesktop(t, f, "undock", "shell", "--column", "2"); err == nil {
		t.Fatal("--column on undock should be refused")
	}
}

func TestDesktopDock_AnotherHostsProcess_IsForwardedByItsId(t *testing.T) {
	f := &fakeDesktopDaemon{}
	if _, err := runDesktop(t, f, "dock", "winterm"); err != nil {
		t.Fatal(err)
	}
	if m, p := f.last(t); m != "desktop.forward" || p["process"] != "w-1" {
		t.Fatalf("%s %v", m, p)
	}
}

func TestDesktopDock_AProcessThisHostDoesNotHave_IsForwarded(t *testing.T) {
	f := &fakeDesktopDaemon{}
	if _, err := runDesktop(t, f, "dock", "proc-77"); err != nil {
		t.Fatal(err)
	}
	m, p := f.last(t)
	if m != "desktop.forward" || p["method"] != "desktop.setPlacement" || p["process"] != "proc-77" {
		t.Fatalf("%s %v", m, p)
	}
	params := p["params"].(map[string]any)
	if params["placement"] != "drawer" {
		t.Fatalf("params %v", params)
	}
}

func TestDesktop_AnAmbiguousName_IsAnError_NotAGuess(t *testing.T) {
	f := &fakeDesktopDaemon{}
	_, err := runDesktop(t, f, "dock", "claude")
	var usage *desktopUsageError
	if !errors.As(err, &usage) || !strings.Contains(usage.msg, "more than one") {
		t.Fatalf("want an ambiguity error, got %v", err)
	}
	if !strings.Contains(usage.msg, "t-2  claude  (main on this host)") || !strings.Contains(usage.msg, "t-3  claude  (Fleet on this host)") {
		t.Fatalf("want each candidate named, got %q", usage.msg)
	}
	if len(f.calls) != 0 {
		t.Fatal("nothing may be sent for an ambiguous reference")
	}
}

func TestDesktopShutdown_IsNotForwarded(t *testing.T) {
	f := &fakeDesktopDaemon{}
	_, err := runDesktop(t, f, "shutdown", "win")
	if err == nil || !strings.Contains(err.Error(), "WINBOX") {
		t.Fatalf("shutting down another host's desktop from here must be refused, naming its host: %v", err)
	}
	if len(f.calls) != 0 {
		t.Fatal("nothing may be sent")
	}
	var nf *desktopNotFound
	if _, err := runDesktop(t, f, "shutdown", "nowhere"); !errors.As(err, &nf) {
		t.Fatalf("an unknown desktop is not found: %v", err)
	}
}

// The daemon decides what a shutdown ends; the CLI only reports it: the verdict on success as the
// daemon sent it, and on a kept desktop each record it could not end, with the daemon's reason.
func TestDesktopShutdown_ReportsTheDaemonsVerdict(t *testing.T) {
	f := &fakeDesktopDaemon{}
	if _, err := runDesktop(t, f, "shutdown", "Fleet"); err != nil {
		t.Fatal(err)
	}
	if m, p := f.last(t); m != "desktop.shutdown" || p["id"] != "bbbb2222" || len(p) != 1 {
		t.Fatalf("the CLI passes the id and nothing it decided: %s %v", m, p)
	}

	f = &fakeDesktopDaemon{err: `{"code":-32602,"message":"Could not stop all desktop work; the desktop was kept","data":{"reason":"work-running","kept":true,"failures":[{"id":"t-3","kind":"powershell","reason":"It runs on another host"}]}}`}
	_, err := runDesktop(t, f, "shutdown", "Fleet")
	var rpcErr *RPCError
	if !errors.As(err, &rpcErr) {
		t.Fatalf("want the daemon's refusal, got %v", err)
	}
	msg := describeDesktopError(rpcErr)
	if !strings.Contains(msg, "desktop was kept") || !strings.Contains(msg, "t-3 (powershell): It runs on another host") {
		t.Fatalf("want each failure named, got %q", msg)
	}
	if !strings.Contains(desktopErr(err).Error(), "t-3 (powershell)") {
		t.Fatalf("the MCP tool reports the same: %v", desktopErr(err))
	}
}

func TestDesktopFocus_SaysWhetherItIsAProcess(t *testing.T) {
	f := &fakeDesktopDaemon{}
	if _, err := runDesktop(t, f, "focus", "proc-3"); err != nil {
		t.Fatal(err)
	}
	if m, p := f.last(t); m != "desktop.focus" || p["process"] != "t-3" {
		t.Fatalf("%s %v", m, p)
	}
	if _, err := runDesktop(t, f, "focus", "Fleet"); err != nil {
		t.Fatal(err)
	}
	if _, p := f.last(t); p["desktop"] != "bbbb2222" {
		t.Fatalf("%v", p)
	}
	if _, err := runDesktop(t, f, "focus", "unknown"); err != nil {
		t.Fatal(err)
	}
	if _, p := f.last(t); p["desktop"] != "unknown" {
		t.Fatalf("an unresolved reference goes to the window as typed: %v", p)
	}
}

func TestDesktopSplit_PassesDirectionAndBeside(t *testing.T) {
	f := &fakeDesktopDaemon{}
	if _, err := runDesktop(t, f, "split", "proc-2", "--beside", "proc-1", "--down"); err != nil {
		t.Fatal(err)
	}
	m, p := f.last(t)
	if m != "desktop.split" || p["process"] != "proc-2" || p["beside"] != "proc-1" || p["dir"] != "down" {
		t.Fatalf("%s %v", m, p)
	}
}

func TestDesktop_ARefusalNamesTheOwner(t *testing.T) {
	f := &fakeDesktopDaemon{err: `{"code":-32000,"message":"That desktop is not on this host, and no BeagleTerm window is attached to forward the edit","data":{"reason":"no-window","owner":"WINBOX"}}`}
	_, err := runDesktop(t, f, "rename", "win", "x")
	if err == nil || !strings.Contains(desktopErr(err).Error(), "owned by WINBOX") {
		t.Fatalf("want the owner named, got %v", err)
	}
}

func TestDesktop_AnOlderDaemonWithoutResolve_SaysSo(t *testing.T) {
	sock := serveMany(t, func(req map[string]any) []string {
		b, _ := json.Marshal(req["id"])
		return []string{`{"jsonrpc":"2.0","id":` + string(b) + `,"error":{"code":-32601,"message":"Method not found"}}`}
	})
	c, err := Connect(sock)
	if err != nil {
		t.Fatal(err)
	}
	defer c.Close()
	_, err = desktopRun(c, "close", []string{"main"})
	if err == nil || !strings.Contains(err.Error(), "too old") {
		t.Fatalf("want a clear refusal, got %v", err)
	}
}

func TestMCPDesktopTools_AreListed_AndDockCallsSetPlacement(t *testing.T) {
	f := &fakeDesktopDaemon{}
	sock := serveMany(t, f.handle)
	r := runMCP(t, sock, call(1, "desktop_dock", `{"process":"t-1"}`))
	if _, isErr := toolText(t, r["1"]); isErr {
		t.Fatalf("dock failed: %v", r["1"])
	}
	if m, p := f.last(t); m != "desktop.setPlacement" || p["placement"] != "drawer" {
		t.Fatalf("%s %v", m, p)
	}
	names := map[string]bool{}
	for _, tool := range mcpTools() {
		names[tool.Name] = true
	}
	for _, want := range []string{"desktop_list", "desktop_new", "desktop_move", "desktop_dock", "desktop_focus", "desktop_split"} {
		if !names[want] {
			t.Errorf("missing tool %s", want)
		}
	}
}
