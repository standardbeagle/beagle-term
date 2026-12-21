package main

import (
	"bufio"
	"encoding/json"
	"net"
	"path/filepath"
	"testing"
	"time"
)

// A fleet command's socket to its daemon can break mid-lease (the daemon restarted, the relay dropped).
// The renew or release that hits it dials again and is answered, instead of failing for the rest of the run.
func TestRedialConn_ABrokenSocketIsDialledAgain(t *testing.T) {
	sock := filepath.Join(privateTempDir(t), "d.sock")
	ln, err := net.Listen("unix", sock)
	if err != nil {
		t.Fatal(err)
	}
	defer ln.Close()
	go func() {
		for n := 0; ; n++ {
			conn, err := ln.Accept()
			if err != nil {
				return
			}
			go func(conn net.Conn, first bool) {
				defer conn.Close()
				r := bufio.NewReader(conn)
				for {
					line, err := r.ReadBytes('\n')
					if err != nil {
						return
					}
					if first {
						return // the first connection breaks on its first request
					}
					var req struct {
						ID int64 `json:"id"`
					}
					_ = json.Unmarshal(line, &req)
					out, _ := json.Marshal(map[string]any{"jsonrpc": "2.0", "id": req.ID, "result": map[string]any{"ok": true}})
					conn.Write(append(out, '\n'))
				}
			}(conn, n == 0)
		}
	}()
	dial := func() (*Client, error) { return Connect(sock) }
	c, err := dial()
	if err != nil {
		t.Fatal(err)
	}
	r := &redialConn{c: c, dial: dial}
	defer r.Close()
	done := make(chan error, 1)
	go func() {
		_, err := r.Call("fleet.renew", map[string]any{"leaseId": "l1"})
		done <- err
	}()
	select {
	case err := <-done:
		if err != nil {
			t.Fatalf("renew over a broken socket: %v", err)
		}
	case <-time.After(10 * time.Second):
		t.Fatal("renew over a broken socket did not return")
	}
}

// fleet.lease is not repeated on a broken socket: its first request may already have queued.
func TestRedialConn_ALeaseRequestIsNotRepeated(t *testing.T) {
	sock := filepath.Join(privateTempDir(t), "d.sock")
	ln, err := net.Listen("unix", sock)
	if err != nil {
		t.Fatal(err)
	}
	defer ln.Close()
	accepted := make(chan struct{}, 4)
	go func() {
		for {
			conn, err := ln.Accept()
			if err != nil {
				return
			}
			accepted <- struct{}{}
			go func() { bufio.NewReader(conn).ReadBytes('\n'); conn.Close() }()
		}
	}()
	dials := 0
	dial := func() (*Client, error) { dials++; return Connect(sock) }
	c, err := dial()
	if err != nil {
		t.Fatal(err)
	}
	r := &redialConn{c: c, dial: dial}
	defer r.Close()
	if _, err := r.Call("fleet.lease", map[string]any{"target": "x"}); err == nil {
		t.Fatal("a lease over a broken socket reported success")
	}
	if dials != 1 {
		t.Fatalf("dialled %d times for a lease", dials)
	}
}
