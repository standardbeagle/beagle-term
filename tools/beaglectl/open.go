package main

import (
	"encoding/json"
	"errors"
	"fmt"
	"net/url"
	"os"
	"strings"
)

// The daemon puts this binary in every terminal's $BROWSER (PtyEnvironment.SetBrowser), so a program on
// a WSL or SSH host that opens a web page — xdg-open, a dev server's --open, a CLI's login flow — runs
// `beaglectl <url>`. The address goes to the session-server daemon (process.openUrl), which hands it to
// the window holding this terminal; the window forwards a localhost port of this host when it has to and
// opens the page on the machine the user is sitting at.

// maxOpenURL mirrors ProcessRpcHandler.MaxOpenUrlChars.
const maxOpenURL = 8192

// looksLikeURL is how a bare `beaglectl <url>` ($BROWSER's calling convention) is told from a command.
func looksLikeURL(arg string) bool { return strings.Contains(arg, "://") }

// validOpenURL accepts what the daemon and the window accept: an absolute http or https address.
func validOpenURL(raw string) error {
	if raw == "" {
		return errors.New("open needs an address")
	}
	if len(raw) > maxOpenURL {
		return fmt.Errorf("address is longer than %d characters", maxOpenURL)
	}
	u, err := url.Parse(raw)
	if err != nil || (u.Scheme != "http" && u.Scheme != "https") || u.Host == "" {
		return fmt.Errorf("only http and https addresses can be opened: %s", raw)
	}
	return nil
}

// The targets an open can name. openDefault leaves the choice to the window, which owns the user's
// "Open web pages in" setting (browser.openPagesIn); the other two are an explicit request that the
// setting never overrides. The daemon carries the target through unchanged and decides nothing.
const (
	openDefault = "default"
	openSystem  = "system"
	openPanel   = "panel"
)

// parseOpenArgs reads `open [--panel | --system] <url>`.
func parseOpenArgs(args []string) (target, address string, err error) {
	target = openDefault
	for _, a := range args {
		switch {
		case a == "--panel" || a == "--system":
			want := strings.TrimPrefix(a, "--")
			if target != openDefault && target != want {
				return "", "", errors.New("open takes --panel or --system, not both")
			}
			target = want
		case strings.HasPrefix(a, "--"):
			return "", "", fmt.Errorf("open does not take %s", a)
		case address == "":
			address = a
		default:
			return "", "", errors.New("open takes one address")
		}
	}
	return target, address, validOpenURL(address)
}

// daemonOpenURL asks the daemon to hand the address to the window holding this terminal.
func daemonOpenURL(address, target string) (json.RawMessage, error) {
	c, err := ConnectDaemon()
	if err != nil {
		return nil, err
	}
	defer c.Close()
	params := map[string]any{"url": address, "target": target}
	if id := os.Getenv("BEAGLE_PROCESS_ID"); id != "" {
		params["processId"] = id
	}
	return c.Call("process.openUrl", params)
}

// cmdOpen implements `beaglectl open [--panel | --system] <url>` and the bare `beaglectl <url>`. Without
// a flag the page opens where the window's setting says (the system browser unless the user chose the
// BeagleTerm browser); --panel and --system always open there. It exits nonzero
// when no window took the address, printing it, so a $BROWSER list falls through to its next entry and
// a person can still open it by hand.
func cmdOpen(args []string) {
	target, address, err := parseOpenArgs(args)
	if err != nil {
		fatal(err.Error())
	}
	if _, err := daemonOpenURL(address, target); err != nil {
		fmt.Fprintf(os.Stderr, "beaglectl: no BeagleTerm window took the address (%s)\nOpen it yourself: %s\n", err, address)
		os.Exit(1)
	}
}
