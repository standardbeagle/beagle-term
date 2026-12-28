package main

import (
	"net"
	"os"
	"path/filepath"
	"reflect"
	"strings"
	"testing"
)

func TestWebStartArgsBecomeTheServeCommandLine(t *testing.T) {
	port, hosts, err := parseWebStartArgs([]string{"--port", "6001", "--allow-host", "box.tail1.ts.net:8443"})
	if err != nil {
		t.Fatal(err)
	}
	got := webStartCommandArgs(port, hosts, "")
	want := []string{"--port", "6001", "--allow-host", "box.tail1.ts.net:8443"}
	if !reflect.DeepEqual(got, want) {
		t.Fatalf("got %v, want %v", got, want)
	}
	if got := webStartCommandArgs(port, nil, "default"); !reflect.DeepEqual(got, []string{"--port", "6001"}) {
		t.Fatalf("the default instance is not said: %v", got)
	}
	// A named instance rides on the command line, so a restart from it comes back in the same instance.
	if got := webStartCommandArgs(port, nil, "Dev"); !reflect.DeepEqual(got, []string{"--port", "6001", "--instance", normalizeInstance("Dev")}) {
		t.Fatalf("named instance: %v", got)
	}
	if p, _, _ := parseWebStartArgs(nil); p != webDefaultPort {
		t.Fatalf("default port %d", p)
	}
	for _, bad := range [][]string{{"--port"}, {"--port", "0"}, {"--port", "x"}, {"--allow-host"}, {"--bind", "0.0.0.0"}} {
		if _, _, err := parseWebStartArgs(bad); err == nil {
			t.Errorf("%v: accepted", bad)
		}
	}
}

func TestWebInfoIsInTheInstancesStateDirectory(t *testing.T) {
	t.Setenv("XDG_STATE_HOME", filepath.Join(t.TempDir(), "state"))
	t.Setenv("BEAGLETERM_INSTANCE", "dev")
	s := currentPathSettings()
	dev := webInfoPath(s)
	if want := filepath.Join(stateDir(s), "web.json"); dev != want {
		t.Fatalf("got %s, want %s", dev, want)
	}
	t.Setenv("BEAGLETERM_INSTANCE", "e2e")
	if webInfoPath(currentPathSettings()) == dev {
		t.Fatal("two instances share a web.json")
	}
}

func TestWebStateNeedsALivePidAndAnAnsweringPort(t *testing.T) {
	dir := t.TempDir()
	path := filepath.Join(dir, "web.json")
	if webState(readWebInfo(path)) != "stopped" {
		t.Fatal("no file is stopped")
	}

	l, err := net.Listen("tcp", "127.0.0.1:0")
	if err != nil {
		t.Fatal(err)
	}
	defer l.Close()
	port := l.Addr().(*net.TCPAddr).Port
	write := func(body string) {
		if err := os.WriteFile(path, []byte(body), 0o600); err != nil {
			t.Fatal(err)
		}
	}

	write(`{"pid":` + itoa(os.Getpid()) + `,"port":` + itoa(port) + `,"url":"http://127.0.0.1/"}`)
	if got := webState(readWebInfo(path)); got != "running" {
		t.Fatalf("live pid + answering port: %s", got)
	}
	// Not the port just closed: another program may be given it before this asks. Nothing is ever given port 1.
	write(`{"pid":` + itoa(os.Getpid()) + `,"port":1,"url":"http://127.0.0.1/"}`)
	if got := webState(readWebInfo(path)); got != "stale" {
		t.Fatalf("nothing on the port: %s", got)
	}
	write(`{"pid":0,"port":1}`)
	if readWebInfo(path) != nil {
		t.Fatal("pid 0 read as info")
	}
	write(`not json`)
	if readWebInfo(path) != nil {
		t.Fatal("garbage read as info")
	}
}

func TestLocateWebFindsTheAddonBesideBctlOrSaysItIsMissing(t *testing.T) {
	none := func(string) string { return "" }
	dir := filepath.Join("pkg")
	has := func(names ...string) func(string) bool {
		return func(p string) bool {
			for _, n := range names {
				if p == filepath.Join(dir, n) {
					return true
				}
			}
			return false
		}
	}
	if got, ok := locateWeb(none, dir, "linux", has("beagle-web", "beagle-web.dll")); !ok || got.file != filepath.Join(dir, "beagle-web") || got.args != nil {
		t.Fatalf("apphost: %+v %v", got, ok)
	}
	if got, ok := locateWeb(none, dir, "windows", has("beagle-web.exe")); !ok || got.file != filepath.Join(dir, "beagle-web.exe") {
		t.Fatalf("windows apphost: %+v %v", got, ok)
	}
	if got, ok := locateWeb(none, dir, "linux", has("beagle-web.dll")); !ok || got.file != "dotnet" || got.args[0] != filepath.Join(dir, "beagle-web.dll") {
		t.Fatalf("dll: %+v %v", got, ok)
	}
	if _, ok := locateWeb(none, dir, "linux", has()); ok {
		t.Fatal("found an add-on that is not there")
	}
	env := func(k string) string {
		if k == "BEAGLE_WEB" {
			return "/opt/web/beagle-web.dll"
		}
		return ""
	}
	if got, ok := locateWeb(env, dir, "linux", func(p string) bool { return p == "/opt/web/beagle-web.dll" }); !ok || got.file != "dotnet" {
		t.Fatalf("BEAGLE_WEB: %+v %v", got, ok)
	}
}

func TestAnEarlyExitIsExplainedPlainly(t *testing.T) {
	for code, says := range map[int]string{
		0x96:                   "ASP.NET Core runtime",
		int(int64(0x80008096)): "ASP.NET Core runtime",
		2:                      "already running",
		1:                      "could not start",
	} {
		if got := explainWebExit(code); !strings.Contains(got, says) {
			t.Errorf("%d: %q lacks %q", code, got, says)
		}
	}
}

// The window starts a host whose web.json was left behind again, so a stop must not leave one, and must not
// remove the file of a host that has started since.
func TestForgetWebInfoRemovesOnlyTheStoppedHostsFile(t *testing.T) {
	path := filepath.Join(t.TempDir(), "web.json")
	if err := os.WriteFile(path, []byte(`{"pid":41,"port":5290}`), 0o600); err != nil {
		t.Fatal(err)
	}
	forgetWebInfo(path, 40)
	if readWebInfo(path) == nil {
		t.Fatal("removed another host's web.json")
	}
	forgetWebInfo(path, 41)
	if _, err := os.Stat(path); !os.IsNotExist(err) {
		t.Fatal("the stopped host's web.json is still there")
	}
}
