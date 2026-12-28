package main

import (
	"encoding/json"
	"errors"
	"fmt"
	"io"
	"maps"
	"os"
	"strings"
	"time"
)

// A session server takes only so many connections of each kind (ClientPlaces.cs): when all places for programs, or
// for programs that wait, are taken, it refuses the request and has done nothing. That says nothing about the run or
// the terminal that was asked about, so it has its own words and its own exit status, and a wait goes on asking.
const (
	exitServerFull   = 75 // sysexits' EX_TEMPFAIL: nothing was done, try again
	serverFullReason = "server-full"
	// It took the connection, and had no room to run the request within 30 seconds.
	serverBusyReason = "server-busy"
	serverBusyText   = "Server busy; try again"
	// In every message about it, the daemon's own included.
	serverFullText = "session server is full"
	// What a session server from before the kinds of place sends, instead of an answer, before it closes the connection.
	clientLimitNotice = "server.clientLimitReached"
)

// serverFullWindow is how long an ordinary call keeps asking for a place before it says that there is none.
var serverFullWindow = 10 * time.Second

// fullServerWait is how long a wait that names no time of its own keeps asking a full server.
const fullServerWait = 10 * time.Minute

func serverFull(err error) bool {
	var refused *RPCError
	return errors.As(err, &refused) && (refused.Reason() == serverFullReason || refused.Reason() == serverBusyReason)
}

// clientLimitError is the refusal in a clientLimitNotice, as the answer to the call that was under way.
func clientLimitError(line []byte) error {
	var n struct {
		Params struct {
			Message    string `json:"message"`
			MaxClients int    `json:"maxClients"`
		} `json:"params"`
	}
	_ = json.Unmarshal(line, &n)
	msg := n.Params.Message
	if !strings.Contains(msg, serverFullText) {
		msg = fmt.Sprintf("The session server is full: %d programs are connected, the most it takes. Nothing was done; try again in a moment.", n.Params.MaxClients)
	}
	return &RPCError{Code: -32603, Message: msg, Data: json.RawMessage(`{"reason":"` + serverFullReason + `"}`)}
}

// exitStatusFor is the exit status for a failure said as text: exitServerFull for a full server, else 1.
func exitStatusFor(msg string) int {
	if strings.Contains(msg, serverFullText) || strings.Contains(msg, serverBusyText) {
		return exitServerFull
	}
	return 1
}

// failSaid prints a failure and returns its exit status.
func failSaid(errOut io.Writer, prefix, format string, a ...any) int {
	msg := fmt.Sprintf(format, a...)
	fmt.Fprintf(errOut, "%s%s\n", prefix, msg)
	return exitStatusFor(msg)
}

// failSaidWith is failSaid for a command with exit statuses of its own: code, unless it is the general 1.
func failSaidWith(code int, errOut io.Writer, prefix, format string, a ...any) int {
	if said := failSaid(errOut, prefix, format, a...); code == 1 {
		return said
	}
	return code
}

// waitKeys are the parameters that say how long a request may wait, in milliseconds.
var waitKeys = []string{"waitMs", "timeoutMs"}

// waitLeft is how long params lets its request wait. False: it does not say.
func waitLeft(params any, key string) (time.Duration, bool) {
	p, _ := params.(map[string]any)
	switch ms := p[key].(type) {
	case int:
		return time.Duration(ms) * time.Millisecond, true
	case int64:
		return time.Duration(ms) * time.Millisecond, true
	}
	return 0, false
}

// withLessWait is params with the time that asking for a place has taken off its wait. False: the wait is over, as
// one of 0 ("only look") is after the first try.
func withLessWait(params any, taken time.Duration) (any, bool) {
	for _, key := range waitKeys {
		if wait, ok := waitLeft(params, key); ok {
			if wait <= taken {
				return params, false
			}
			less := maps.Clone(params.(map[string]any))
			less[key] = max(1, int((wait-taken)/time.Millisecond)) // 0 would be "not given" to some daemons
			return less, true
		}
	}
	return params, true
}

// refusalBeforeWrite is the answer to a request that could not be sent. A session server from before the kinds of
// place says that it is full and closes the connection at once, so the request can fail with a broken pipe while the
// reason is there to be read.
func (c *Client) refusalBeforeWrite(sendErr error) error {
	for {
		line, err := c.readLine()
		if err != nil {
			return sendErr
		}
		var n struct {
			Method string `json:"method"`
		}
		if json.Unmarshal(line, &n) == nil && n.Method == clientLimitNotice {
			return clientLimitError(line)
		}
	}
}

// saysWaitingForPlace tells whoever runs a wait that it is waiting for a place first.
var saysWaitingForPlace = func(err error) {
	fmt.Fprintf(os.Stderr, "bctl: %s Asking again until there is a place.\n", errText(err))
}
