package main

import (
	"bufio"
	"bytes"
	"encoding/json"
	"errors"
	"fmt"
	"io"
	"os"
	"os/signal"
	"syscall"
	"time"
)

// bctl widget pick: publish a table with a tick column and wait for the rows the user sends back (`tbl
// -PassThru` in PowerShell, docs/features/tbl.md). For programs: every step is one JSON line on stdout. The daemon decides
// whether the wait stands (surface.waitPick); this only asks, and asks again after a live upgrade or a lost connection.

const (
	// pickPoll is one long poll. The daemon answers earlier when the wait ends or the window comes or goes.
	pickPoll = 5 * time.Minute
	// pickRedial is how long a wait outlives its connection: past it the daemon gives an unattended wait up too (45 s).
	pickRedial = 30 * time.Second
	// pickCancelTime bounds telling the daemon that we give up. Ctrl+C ends the command at once whether or not it hears.
	pickCancelTime = 2 * time.Second
)

type pickLine struct {
	State   string   `json:"state"`
	Window  *bool    `json:"window,omitempty"`
	Rows    []string `json:"rows,omitempty"`
	Reason  string   `json:"reason,omitempty"`
	Message string   `json:"message,omitempty"`
}

type callCloser interface {
	caller
	Close() error
}

type picker struct {
	dial   func() (callCloser, error)
	cancel <-chan struct{}
	out    io.Writer
	redial time.Duration // how long to go on dialling
	pause  time.Duration // the first pause between two dials
}

func cmdWidgetPick(host string, args []string) int {
	if len(args) != 1 {
		fmt.Fprintln(os.Stderr, "bctl: usage: bctl widget pick <name>   (the document is one line on stdin)")
		return 1
	}
	in := bufio.NewReader(os.Stdin)
	line, err := in.ReadBytes('\n')
	if err != nil && !errors.Is(err, io.EOF) {
		fmt.Fprintln(os.Stderr, "bctl: "+err.Error())
		return 1
	}
	line = withoutBOM(line)
	stop := make(chan os.Signal, 1)
	signal.Notify(stop, os.Interrupt, syscall.SIGTERM)
	ended := make(chan struct{})
	go func() { _, _ = io.Copy(io.Discard, in); close(ended) }()
	cancel := make(chan struct{})
	go func() {
		select {
		case <-stop:
		case <-ended:
		}
		close(cancel)
	}()
	p := &picker{cancel: cancel, out: os.Stdout, redial: pickRedial, pause: 200 * time.Millisecond,
		dial: func() (callCloser, error) { return connectForOp(host) }}
	return p.run(args[0], line)
}

// withoutBOM drops the mark .NET Framework puts first on a child's standard input when the console is set to UTF-8.
func withoutBOM(b []byte) []byte { return bytes.TrimPrefix(b, []byte("\xef\xbb\xbf")) }

func (p *picker) say(l pickLine) {
	b, _ := json.Marshal(l)
	fmt.Fprintln(p.out, string(b))
}

func (p *picker) refused(err error) int {
	l := pickLine{State: "refused", Reason: "no-daemon", Message: msgRefusalText(err)}
	var rpc *RPCError
	if errors.As(err, &rpc) {
		l.Reason = rpc.Reason()
	}
	p.say(l)
	return 1
}

func (p *picker) run(name string, document []byte) int {
	if !json.Valid(document) {
		p.say(pickLine{State: "refused", Reason: "bad-document", Message: "the document must be one line of JSON"})
		return 1
	}
	c, err := p.dial()
	if err != nil {
		return p.refused(err)
	}
	raw, err := c.Call("surface.publish", map[string]any{"name": name, "carrier": "prompt", "document": json.RawMessage(document), "pick": true})
	if err != nil {
		_ = c.Close()
		return p.refused(err)
	}
	var published struct {
		Surface struct {
			Pick *struct {
				ID string `json:"id"`
			} `json:"pick"`
		} `json:"surface"`
		Window bool `json:"window"`
	}
	if json.Unmarshal(raw, &published) != nil || published.Surface.Pick == nil {
		// A session server from before tick columns drew an ordinary table: nothing would ever come back.
		_ = c.Close()
		p.say(pickLine{State: "refused", Reason: "old-daemon", Message: "this session server cannot wait for ticked rows yet"})
		return 1
	}
	pick, window := published.Surface.Pick.ID, published.Window
	p.say(pickLine{State: "waiting", Window: &window})

	ended := make(chan pickLine, 1)
	go func() { ended <- p.wait(c, name, pick, window) }()
	select {
	case l := <-ended:
		if l.State == "gone" && (l.Reason == "no-daemon" || l.Reason == "bad-reply") {
			// The daemon may still hold the wait and offer its button, with nobody left to give the rows to.
			p.giveUp(name, pick)
		}
		p.say(l)
	case <-p.cancel:
		p.giveUp(name, pick)
		p.say(pickLine{State: "cancelled", Reason: "cancelled"})
	}
	return 0
}

// giveUp tells the daemon on a connection of its own: the first one is busy with the wait.
func (p *picker) giveUp(name, pick string) {
	told := make(chan struct{})
	go func() {
		defer close(told)
		c, err := p.dial()
		if err != nil {
			return // the daemon gives the wait up by itself
		}
		defer c.Close()
		_, _ = c.Call("surface.cancelPick", map[string]any{"name": name, "pickId": pick})
	}()
	select {
	case <-told:
	case <-time.After(pickCancelTime):
	}
}

// wait asks until the wait is over. Window changes on the way are printed.
func (p *picker) wait(c callCloser, name, pick string, window bool) pickLine {
	defer func() { _ = c.Close() }()
	lost, pause := time.Time{}, p.pause
	for {
		raw, err := c.Call("surface.waitPick", map[string]any{"name": name, "pickId": pick, "window": window, "waitMs": pickPoll.Milliseconds()})
		if err != nil {
			var rpc *RPCError
			if errors.As(err, &rpc) && !notDone(err) {
				// It does not know this terminal: another session server than the one that was asked.
				return pickLine{State: "gone", Reason: rpc.Reason(), Message: rpc.Message}
			}
			if lost.IsZero() {
				lost = time.Now()
			}
			for {
				if time.Since(lost) > p.redial {
					return pickLine{State: "gone", Reason: "no-daemon", Message: err.Error()}
				}
				time.Sleep(pause)
				pause = min(2*pause, 2*time.Second)
				if next, dialErr := p.dial(); dialErr == nil {
					_ = c.Close()
					c = next
					break
				}
			}
			continue
		}
		lost, pause = time.Time{}, p.pause
		var now struct {
			State  string   `json:"state"`
			Rows   []string `json:"rows"`
			Reason string   `json:"reason"`
			Window bool     `json:"window"`
		}
		if err := json.Unmarshal(raw, &now); err != nil {
			return pickLine{State: "gone", Reason: "bad-reply", Message: err.Error()}
		}
		switch now.State {
		case "waiting":
			if now.Window != window {
				window = now.Window
				told := window
				p.say(pickLine{State: "waiting", Window: &told})
			}
		case "unknown":
			return pickLine{State: "gone", Reason: "restarted", Message: "the session server that held the table has gone"}
		case "cancelled":
			// Not by us: we were away for longer than the daemon keeps a wait that nobody waits on.
			return pickLine{State: "gone", Reason: now.Reason, Message: "the session server ended the wait"}
		default:
			return pickLine{State: now.State, Rows: now.Rows, Reason: now.Reason}
		}
	}
}
