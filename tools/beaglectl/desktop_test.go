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

// fakeDesktopDaemon answers desktop.list with the listing and records every other call.
type fakeDesktopDaemon struct {
	mu    sync.Mutex
	calls []map[string]any
	err   string // a JSON-RPC error object returned for every non-list call, when set
}

func (f *fakeDesktopDaemon) handle(req map[string]any) []string {
	if req["method"] == "desktop.list" {
		// One frame per line: the readable constant above is multi-line.
		return reply(req, strings.ReplaceAll(listing, "\n", ""))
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

func TestDesktopMove_ToAnotherHostsDesktop_IsForwardedThroughTheWindow(t *testing.T) {
	f := &fakeDesktopDaemon{}
	if _, err := runDesktop(t, f, "move", "proc-1", "win"); err != nil {
		t.Fatal(err)
	}
	m, p := f.last(t)
	if m != "desktop.forward" || p["method"] != "desktop.moveProcess" || p["desktop"] != "win" || p["process"] != "proc-1" {
		t.Fatalf("%s %v", m, p)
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
	if len(f.calls) != 0 {
		t.Fatal("nothing may be sent for an ambiguous reference")
	}
}

func TestDesktopShutdown_IsNotForwarded(t *testing.T) {
	f := &fakeDesktopDaemon{}
	if _, err := runDesktop(t, f, "shutdown", "win"); err == nil {
		t.Fatal("shutting down another host's desktop from here must be refused")
	}
	if len(f.calls) != 0 {
		t.Fatal("nothing may be sent")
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
	if _, p := f.last(t); p["desktop"] != "Fleet" {
		t.Fatalf("%v", p)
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

func TestResolveRef_PrefixNeedsFourCharacters(t *testing.T) {
	items := []string{"abcd1234", "abce9999"}
	id := func(s string) string { return s }
	if m, _ := resolveRef(items, "abc", id, id, nil); m != matchNone {
		t.Fatal("a 3-character prefix must not match")
	}
	if m, i := resolveRef(items, "abcd", id, id, nil); m != matchOne || i != 0 {
		t.Fatal("a unique 4-character prefix must match")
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
