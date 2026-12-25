package main

import (
	"encoding/json"
	"errors"
	"fmt"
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
	// In every message about it, the daemon's own included.
	serverFullText = "session server is full"
	// What a session server from before the kinds of place sends, instead of an answer, before it closes the connection.
	clientLimitNotice = "server.clientLimitReached"
)

// serverFullWindow is how long an ordinary call keeps asking for a place before it says that there is none.
var serverFullWindow = 10 * time.Second

func serverFull(err error) bool {
	var refused *RPCError
	return errors.As(err, &refused) && refused.Reason() == serverFullReason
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
	if strings.Contains(msg, serverFullText) {
		return exitServerFull
	}
	return 1
}

// saysWaitingForPlace tells whoever runs a wait that it is waiting for a place first.
var saysWaitingForPlace = func(err error) {
	fmt.Fprintf(os.Stderr, "bctl: %s Asking again until there is a place.\n", errText(err))
}
