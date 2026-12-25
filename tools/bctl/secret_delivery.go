package main

import (
	"encoding/json"
	"errors"
	"fmt"
	"io"
	"strings"
)

// validDelivery mirrors the daemon's SecretDelivery.IsValid.
func validDelivery(d string) bool { return d == "auto" || d == "auto-agents" || d == "on-request" }

// runSecretDelivery is `bctl secret delivery auto|auto-agents|on-request NAME...`: how secrets the vault already holds
// reach new terminals (secret.setDelivery). No value is read, asked for or sent. On a host without a vault
// the call waits for the user's answer in the BeagleTerm window, one question for all of the names.
func runSecretDelivery(c caller, args []string, out, errOut io.Writer) int {
	fail := func(code int, format string, a ...any) int {
		return failSaidWith(code, errOut, "bctl: ", format, a...)
	}
	if len(args) < 2 || !validDelivery(args[0]) {
		return fail(1, "usage: bctl secret delivery auto|auto-agents|on-request <name>...")
	}
	delivery, names := args[0], args[1:]
	for _, n := range names {
		if strings.HasPrefix(n, "-") {
			return fail(1, "secret delivery: unknown flag %s", n)
		}
	}

	// Say where it is going before a call that may wait minutes for the user.
	if raw, err := c.Call("secret.status", map[string]any{}); err == nil {
		var st secretStatus
		if json.Unmarshal(raw, &st) == nil && !st.HasVault {
			fmt.Fprintln(errOut, "bctl: this host keeps no vault; approve the change in the BeagleTerm window…")
		}
	}

	raw, err := c.Call("secret.setDelivery", map[string]any{"names": names, "delivery": delivery})
	if err != nil {
		var rpcErr *RPCError
		if !errors.As(err, &rpcErr) {
			return fail(1, "%v", err)
		}
		var d struct {
			Reason string   `json:"reason"`
			Names  []string `json:"names"`
		}
		_ = json.Unmarshal(rpcErr.Data, &d)
		switch {
		case d.Reason == "not-found":
			return fail(2, "%s: %s", rpcErr.Message, strings.Join(d.Names, ", "))
		case d.Reason == "declined" || d.Reason == "dismissed" || d.Reason == "unanswered":
			return fail(4, "%s", rpcErr.Message)
		case rpcErr.Code == -32601:
			return fail(1, "this host's session server is older than secret delivery; reconnect it from BeagleTerm to update it")
		}
		return fail(1, "%s", rpcErr.Message)
	}
	var res struct {
		Changed   []string `json:"changed"`
		Unchanged []string `json:"unchanged"`
	}
	if err := json.Unmarshal(raw, &res); err != nil {
		return fail(1, "%v", err)
	}
	for _, n := range res.Changed {
		fmt.Fprintf(out, "%s is now %s\n", n, delivery)
	}
	for _, n := range res.Unchanged {
		fmt.Fprintf(out, "%s was %s already\n", n, delivery)
	}
	if len(res.Changed) > 0 && delivery == "on-request" {
		fmt.Fprintln(errOut, "bctl: a host BeagleTerm is not connected to now follows on its next connection, or within 12 hours")
	}
	return 0
}
