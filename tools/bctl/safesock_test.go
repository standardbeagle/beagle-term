//go:build !windows

package main

import (
	"bufio"
	"net"
	"os"
	"path/filepath"
	"strings"
	"sync"
	"testing"
)

// plantedListener serves socketPath, records every line it is sent and answers nothing: what a socket another user
// planted in a predictable directory would do.
type plantedListener struct {
	mu   sync.Mutex
	got  strings.Builder
	ln   net.Listener
	done chan struct{}
}

func plant(t *testing.T, socketPath string) *plantedListener {
	t.Helper()
	ln, err := net.Listen("unix", socketPath)
	if err != nil {
		t.Fatal(err)
	}
	p := &plantedListener{ln: ln, done: make(chan struct{})}
	go func() {
		defer close(p.done)
		for {
			c, err := ln.Accept()
			if err != nil {
				return
			}
			go func() {
				defer c.Close()
				sc := bufio.NewScanner(c)
				for sc.Scan() {
					p.mu.Lock()
					p.got.WriteString(sc.Text() + "\n")
					p.mu.Unlock()
				}
			}()
		}
	}()
	t.Cleanup(func() { ln.Close(); <-p.done })
	return p
}

func (p *plantedListener) received() string {
	p.mu.Lock()
	defer p.mu.Unlock()
	return p.got.String()
}

// shortDir is a directory short enough for a Unix socket path (about 100 bytes), removed at the end.
func shortDir(t *testing.T, mode os.FileMode) string {
	t.Helper()
	dir, err := os.MkdirTemp("", "bs")
	if err != nil {
		t.Fatal(err)
	}
	t.Cleanup(func() { os.RemoveAll(dir) })
	if err := os.Chmod(dir, mode); err != nil {
		t.Fatal(err)
	}
	return dir
}

func TestConnect_RefusesASocketInADirectoryOthersCanWriteIn(t *testing.T) {
	dir := shortDir(t, 0o777)
	sock := filepath.Join(dir, "s.sock")
	planted := plant(t, sock)

	c, err := Connect(sock)
	if err == nil {
		c.Authenticate("secret-key")
		c.Close()
		t.Fatalf("connected to a socket in a world-writable directory; it was sent %q", planted.received())
	}
	if !strings.Contains(err.Error(), "0700") {
		t.Fatalf("the refusal should say which check failed: %v", err)
	}
}

func TestConnect_StillConnectsInAPrivateDirectory(t *testing.T) {
	dir := shortDir(t, 0o700)
	sock := filepath.Join(dir, "s.sock")
	plant(t, sock)

	c, err := Connect(sock)
	if err != nil {
		t.Fatalf("a socket of this user's in a 0700 directory: %v", err)
	}
	c.Close()
}

func TestDiscover_RefusesAControlFileOthersCanRead(t *testing.T) {
	state := shortDir(t, 0o700)
	t.Setenv("BEAGLE_CONTROL_SOCKET", "")
	t.Setenv("BEAGLE_CONTROL_KEY", "")
	t.Setenv("BEAGLE_STATE_DIR", state)
	t.Setenv("BEAGLETERM_INSTANCE", "")
	info := filepath.Join(state, "control.json")
	if err := os.WriteFile(info, []byte(`{"socketPath":"/x/control.sock","authKey":"k","pid":1}`), 0o644); err != nil {
		t.Fatal(err)
	}
	if err := os.Chmod(info, 0o644); err != nil {
		t.Fatal(err)
	}

	if sock, _, err := Discover(); err == nil {
		t.Fatalf("took %s from a control file others can read and write", sock)
	}
}
