package main

import (
	"net"
	"os"
	"path/filepath"
	"reflect"
	"testing"
)

func TestWebStartArgsBecomeTheServeCommandLine(t *testing.T) {
	port, hosts, err := parseWebStartArgs([]string{"--port", "6001", "--allow-host", "box.tail1.ts.net:8443"})
	if err != nil {
		t.Fatal(err)
	}
	got := webStartCommandArgs(port, hosts)
	want := []string{"--serve", "--port", "6001", "--allow-host", "box.tail1.ts.net:8443"}
	if !reflect.DeepEqual(got, want) {
		t.Fatalf("got %v, want %v", got, want)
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
	l.Close()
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

