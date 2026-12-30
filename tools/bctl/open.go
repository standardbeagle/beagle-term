package main

import (
	"encoding/json"
	"errors"
	"fmt"
	"io"
	"net/url"
	"os"
	"strings"
)

// The daemon puts this binary in every terminal's $BROWSER (PtyEnvironment.SetBrowser), so a program on
// a WSL or SSH host that opens a web page — xdg-open, a dev server's --open, a CLI's login flow — runs
// `bctl <url>`. The address goes to the session-server daemon (process.openUrl), which hands it to
// the window holding this terminal; the window forwards a localhost port of this host when it has to and
// opens the page on the machine the user is sitting at.

// maxOpenURL mirrors ProcessRpcHandler.MaxOpenUrlChars.
const maxOpenURL = 8192

// openURLFileVar names a file the address goes into instead of a window: the daemon sets it for a sign-in it runs
// itself (claudeacct.login), so it can have the page opened in that account's own browser profile.
const openURLFileVar = "BEAGLE_OPEN_URL_FILE"

// handURLToFile writes raw where openURLFileVar says, whole or not at all: the daemon reads the file once it exists.
func handURLToFile(raw, path string) error {
	if err := validOpenURL(raw); err != nil {
		return err
	}
	tmp := path + ".new"
	if err := os.WriteFile(tmp, []byte(raw), 0o600); err != nil {
		return err
	}
	return os.Rename(tmp, path)
}

// looksLikeURL is how a bare `bctl <url>` ($BROWSER's calling convention) is told from a command.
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
// "Open web pages in" setting (browser.openPagesIn); openPanel and "system" (--system) are an explicit
// request that the setting never overrides. The daemon carries the target through unchanged and decides nothing.
const (
	openDefault = "default"
	openPanel   = "panel"
)

// openOptions is one `open` invocation.
type openOptions struct {
	target  string // openDefault, openPanel or "system" (--system)
	address string
	asJSON  bool // print the result as one JSON line (always, with --panel)
	fresh   bool // --new: a panel of its own, even when one already shows the site
	help    bool
}

const openUsage = `Usage: bctl open [--panel [--new] | --system] [--json] <url>

Open a page on the machine the BeagleTerm window is on. A localhost port of this host (WSL, SSH) is
forwarded first, so the page loads where the user is.

  (no flag)   where Settings > General > "Open web pages in" says (the system browser unless changed)
  --system    always the user's own browser
  --panel     always a BeagleTerm browser panel, beside this terminal. A panel this terminal (or
              another terminal in its project) opened for the same site takes the page and
              reloads, instead of a second panel; --new always opens another. Prints one JSON line:
                {"target":"panel","panelId":"browser-…","url":"<what the panel loaded>",
                 "originalUrl":"<the address given>","reused":false,"forwarded":true,
                 "desktopId":"…","title":"","notes":["Port 5173 is forwarded from the host."]}
              url differs from originalUrl when the host's port was forwarded to another local port.
              Point the panel somewhere else later: bctl browser navigate --panel <panelId> <url>
  --json      print the result for the other targets too: {"target":"system","originalUrl":"…","delivered":1}

Exits 1, printing the address on stderr, when no window took it (a $BROWSER list then tries its next entry).
Terminals get BROWSER=bctl on Linux hosts, so "bctl <url>" is a bare open.`

// parseOpenArgs reads `open [--panel [--new] | --system] [--json] <url>`.
func parseOpenArgs(args []string) (openOptions, error) {
	o := openOptions{target: openDefault}
	for _, a := range args {
		switch {
		case a == "--help" || a == "-h" || a == "help" && o.address == "":
			o.help = true
			return o, nil
		case a == "--panel" || a == "--system":
			want := strings.TrimPrefix(a, "--")
			if o.target != openDefault && o.target != want {
				return o, errors.New("open takes --panel or --system, not both")
			}
			o.target = want
		case a == "--json":
			o.asJSON = true
		case a == "--new":
			o.fresh = true
		case strings.HasPrefix(a, "--"):
			return o, fmt.Errorf("open does not take %s (bctl open --help)", a)
		case o.address == "":
			o.address = a
		default:
			return o, errors.New("open takes one address")
		}
	}
	if o.fresh && o.target != openPanel {
		return o, errors.New("--new is for --panel")
	}
	return o, validOpenURL(o.address)
}

// openResult is what `open` prints. For a panel every field is the window's answer; a field the window
// did not give (an older window or session server) is null rather than guessed.
type openResult struct {
	Target      string   `json:"target"`
	PanelID     *string  `json:"panelId,omitempty"`
	URL         *string  `json:"url,omitempty"`
	OriginalURL string   `json:"originalUrl"`
	Reused      *bool    `json:"reused,omitempty"`
	Forwarded   *bool    `json:"forwarded,omitempty"`
	DesktopID   *string  `json:"desktopId,omitempty"`
	Title       *string  `json:"title,omitempty"`
	Notes       []string `json:"notes,omitempty"`
	Delivered   *int     `json:"delivered,omitempty"`
}

// panelResult reads the window's answer to `browser open` into what `open --panel` prints. The panel
// keys are always present (null when the window did not say), so a client can read them unconditionally.
func panelResult(original string, raw json.RawMessage) openResult {
	var w struct {
		ID          *string  `json:"id"`
		PanelID     *string  `json:"panelId"`
		URL         *string  `json:"url"`
		OriginalURL *string  `json:"originalUrl"`
		Reused      *bool    `json:"reused"`
		Forwarded   *bool    `json:"forwarded"`
		DesktopID   *string  `json:"desktopId"`
		Title       *string  `json:"title"`
		Notes       []string `json:"notes"`
	}
	_ = json.Unmarshal(raw, &w)
	r := openResult{Target: openPanel, OriginalURL: original, PanelID: w.PanelID, URL: w.URL, Reused: w.Reused,
		Forwarded: w.Forwarded, DesktopID: w.DesktopID, Title: w.Title, Notes: w.Notes}
	if r.PanelID == nil {
		r.PanelID = w.ID
	}
	if w.OriginalURL != nil && *w.OriginalURL != "" {
		r.OriginalURL = *w.OriginalURL
	}
	return r
}

// writeOpenResult prints r as one JSON line. A panel's identifying keys are printed as null when unknown.
func writeOpenResult(out io.Writer, r openResult) {
	data, _ := json.Marshal(r)
	if r.Target == openPanel {
		var m map[string]any
		_ = json.Unmarshal(data, &m)
		for _, k := range []string{"panelId", "url", "reused", "forwarded"} {
			if _, ok := m[k]; !ok {
				m[k] = nil
			}
		}
		data, _ = json.Marshal(m)
	}
	fmt.Fprintln(out, string(data))
}

// daemonOpenURL asks the daemon to hand the address to the window holding this terminal.
func daemonOpenURL(address, target string) (json.RawMessage, error) {
	c, err := ConnectDaemon()
	if err != nil {
		return nil, err
	}
	defer c.Close()
	return openURLCall(c, address, target)
}

func openURLCall(c caller, address, target string) (json.RawMessage, error) {
	params := map[string]any{"url": address, "target": target}
	if id := os.Getenv("BEAGLE_PROCESS_ID"); id != "" {
		params["processId"] = id
	}
	return c.Call("process.openUrl", params)
}

// openPanelTimeoutMs is how long the window may take: forwarding an SSH host's port is a round trip
// of its own (forward:ensure allows 30 s) before the panel loads.
const openPanelTimeoutMs = 60000

// runOpen performs an open through c (this host's daemon) and prints the result. A panel goes through
// window.call {domain:"browser"}: the daemon proves which terminal asked (its token), the window opens
// the panel on that terminal's desktop, forwards the host's port, and answers with the panel. A
// session server too old for window.call (or with no window subscribed) takes the address the old way
// (process.openUrl), which answers nothing about the panel: those keys print as null.
func runOpen(c caller, o openOptions, out, errOut io.Writer) int {
	failed := func(err error) int {
		fmt.Fprintf(errOut, "bctl: no BeagleTerm window took the address (%s)\nOpen it yourself: %s\n", openErrorText(err), o.address)
		return 1
	}
	if o.target == openPanel {
		raw, err := windowCall(c, "browser", "open", map[string]any{"url": o.address, "reuse": !o.fresh}, openPanelTimeoutMs)
		// A session server without window.call, or one no window subscribed to, may still reach the
		// terminal's window the old way.
		if err != nil && browserFallsBack(err) {
			if _, oerr := openURLCall(c, o.address, openPanel); oerr == nil {
				writeOpenResult(out, openResult{Target: openPanel, OriginalURL: o.address})
				return 0
			}
		}
		if err != nil {
			return failed(err)
		}
		writeOpenResult(out, panelResult(o.address, raw))
		return 0
	}
	raw, err := openURLCall(c, o.address, o.target)
	if err != nil {
		return failed(err)
	}
	if o.asJSON {
		var reply struct {
			Delivered *int `json:"delivered"`
		}
		_ = json.Unmarshal(raw, &reply)
		writeOpenResult(out, openResult{Target: o.target, OriginalURL: o.address, Delivered: reply.Delivered})
	}
	return 0
}

// openErrorText is a refusal as the daemon said it (window.call's fixed text and reason).
func openErrorText(err error) string {
	var rpcErr *RPCError
	if errors.As(err, &rpcErr) {
		msg, _ := describeWindowError(err)
		return msg
	}
	return err.Error()
}

// cmdOpen implements `bctl open [--panel [--new] | --system] [--json] <url>` and the bare
// `bctl <url>`. Without a flag the page opens where the window's setting says (the system browser
// unless the user chose the BeagleTerm browser); --panel and --system always open there. It exits
// nonzero when no window took the address, printing it, so a $BROWSER list falls through to its next
// entry and a person can still open it by hand.
func cmdOpen(args []string) {
	o, err := parseOpenArgs(args)
	if o.help {
		fmt.Println(openUsage)
		return
	}
	if err != nil {
		fatal(err.Error())
	}
	c, err := ConnectDaemon()
	if err != nil {
		fmt.Fprintf(os.Stderr, "bctl: no BeagleTerm window took the address (%s)\nOpen it yourself: %s\n", err, o.address)
		os.Exit(1)
	}
	code := runOpen(c, o, os.Stdout, os.Stderr)
	c.Close()
	os.Exit(code)
}
