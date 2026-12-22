package main

import (
	"crypto/rand"
	"encoding/hex"
	"encoding/json"
	"errors"
	"fmt"
	"io"
	"os"
	"os/signal"
	"strconv"
	"syscall"
	"time"
)

const portUsage = `Usage: bctl port forward <port> [--json]

Bring a localhost port of this host to the same port on the computer the BeagleTerm window is on, for as
long as this runs. For a sign-in whose page returns to localhost:<port> and is opened some other way than
"bctl open", which forwards by itself.

Works where the host's sshd forbids forwarding (AllowTcpForwarding no): BeagleTerm carries it. Prints one
line once the port is up ("--json": {"port":4000}), then holds it until its input closes or it is
interrupted. Exits 1, saying why, when the port is in use there or no window is attached.`

// portRenewEvery is well inside the window's lease (PortLeases.Term, 15 minutes).
const portRenewEvery = 5 * time.Minute

func parsePort(args []string) (port int, asJSON bool, err error) {
	if len(args) == 0 || args[0] != "forward" {
		return 0, false, errors.New("port takes one verb: forward")
	}
	for _, a := range args[1:] {
		switch {
		case a == "--json":
			asJSON = true
		case port == 0:
			if port, err = strconv.Atoi(a); err != nil || port < 1 || port > 65535 {
				return 0, false, fmt.Errorf("%q is not a port (1 to 65535)", a)
			}
		default:
			return 0, false, fmt.Errorf("unexpected argument %q", a)
		}
	}
	if port == 0 {
		return 0, false, errors.New("port forward needs a port")
	}
	return port, asJSON, nil
}

// holdPort takes the window's lease on port, renews it until done, and gives it back.
func holdPort(c caller, port int, holder string, up func(), done <-chan struct{}, renew <-chan time.Time) error {
	args := map[string]any{"port": port, "holder": holder}
	if _, err := windowCall(c, "window", "forwardPort", args, 20_000); err != nil {
		return err
	}
	defer func() { _, _ = windowCall(c, "window", "releasePort", args, 5_000) }()
	up()
	for {
		select {
		case <-done:
			return nil
		case <-renew:
			if _, err := windowCall(c, "window", "forwardPort", args, 20_000); err != nil {
				return err
			}
		}
	}
}

func cmdPort(args []string) {
	if len(args) == 0 || args[0] == "help" || args[0] == "--help" || args[0] == "-h" {
		fmt.Println(portUsage)
		return
	}
	port, asJSON, err := parsePort(args)
	if err != nil {
		fatal(err.Error())
	}
	c, err := ConnectDaemon()
	if err != nil {
		fatal(err.Error())
	}
	defer c.Close()
	id := make([]byte, 8)
	_, _ = rand.Read(id)
	done := make(chan struct{})
	stop := make(chan os.Signal, 1)
	signal.Notify(stop, os.Interrupt, syscall.SIGTERM)
	ended := make(chan struct{}, 1)
	go func() { _, _ = io.Copy(io.Discard, os.Stdin); ended <- struct{}{} }()
	go func() {
		select {
		case <-stop:
		case <-ended:
		}
		close(done)
	}()
	renew := time.NewTicker(portRenewEvery)
	defer renew.Stop()
	err = holdPort(c, port, hex.EncodeToString(id), func() {
		if asJSON {
			line, _ := json.Marshal(map[string]int{"port": port})
			fmt.Println(string(line))
		} else {
			fmt.Printf("localhost:%d on the window's computer is this host's port %d until this ends\n", port, port)
		}
	}, done, renew.C)
	if err != nil {
		msg, code := describeWindowError(err)
		fmt.Fprintln(os.Stderr, "bctl: "+msg)
		os.Exit(code)
	}
}
