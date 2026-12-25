package main

import (
	"encoding/json"
	"errors"
	"time"
)

// A server replace ends the daemon a wait is talking to. The daemon that comes next re-runs the operation when it
// may (the shutdown ledger: a test run or a build starts over, `op start --once` and deploys do not) and answers
// for the old id with the new run — its record says "restarted after server replace (attempt N)". So a wait whose
// connection drops reconnects and asks again under the same id, instead of failing with a bare broken pipe.
const (
	// How long a dropped wait keeps trying to reach the next daemon: a replace is seconds, a cold start a few more.
	replaceReconnectWindow = 3 * time.Minute
	// How often a wait asks a full server for a place.
	fullServerPause = 5 * time.Second
	// How many times one wait follows the daemon going away: each replace is one.
	maxReplaceFollows = 5
)

// opCaller is the part of a client a wait uses.
type opCaller interface {
	Call(method string, params any) (json.RawMessage, error)
	Close() error
}

// waitAcrossReplace sends operation.wait, and when the connection (not the daemon) fails, reconnects with connect
// and asks again under the same operation id with whatever time is left. A daemon's own answer — the result, or an
// error such as not-found — ends it. It returns the client it ended on, for the caller to close.
func waitAcrossReplace(c opCaller, connect func() (opCaller, error), params map[string]any,
	sleep func(time.Duration)) (json.RawMessage, opCaller, error) {
	return callAcrossReplace(c, connect, "operation.wait", params, "timeoutMs", sleep)
}

// callAcrossReplace is the long-poll half of every wait that must outlive a server replace: it sends method, and
// when the connection (not the daemon) fails, reconnects with connect and asks again with whatever is left of the
// wait named by budgetKey (milliseconds). A daemon's own answer, error or not, ends it. It returns the client it
// ended on, for the caller to close; the one it was given is closed if it had to leave it. A full server is asked again
// until the wait's own time is over, or for fullServerWait when it names none.
func callAcrossReplace(c opCaller, connect func() (opCaller, error), method string, params map[string]any,
	budgetKey string, sleep func(time.Duration)) (json.RawMessage, opCaller, error) {
	var deadline time.Time
	placeBy := time.Now().Add(fullServerWait)
	if wait, ok := waitLeft(params, budgetKey); ok && wait >= 0 {
		deadline = time.Now().Add(wait)
		placeBy = deadline
	}
	said := false
	for follows := 0; ; follows++ {
		res, err := c.Call(method, params)
		var rpc *RPCError
		if serverFull(err) {
			// Not an answer about what is waited for. The wait holds no place meanwhile, and asks for as long as it may.
			left := time.Until(placeBy)
			if left <= 0 {
				return nil, c, err
			}
			pause := min(fullServerPause, left)
			if !said {
				said = true
				saysWaitingForPlace(err)
			}
			sleep(pause)
			follows--
		} else if err == nil || errors.As(err, &rpc) || follows >= maxReplaceFollows {
			return res, c, err
		}
		_ = c.Close()
		// A wait that is nearly over does not look for the next daemon much longer than it would have waited.
		window := replaceReconnectWindow
		if !deadline.IsZero() {
			window = min(window, max(0, time.Until(deadline))+upgradeWindow)
		}
		next, cerr := reconnectWithin(connect, window, sleep)
		if cerr != nil {
			return nil, nil, err
		}
		c = next
		if !deadline.IsZero() {
			// Never 0, which some daemons read as "not given" and wait their longest.
			params[budgetKey] = max(1, int(time.Until(deadline)/time.Millisecond))
		}
	}
}

// followedWaits are the waits a followingCaller follows, and the parameter that says how long each may take.
var followedWaits = map[string]string{
	"surface.waitEvent": "waitMs", "notice.waitAction": "timeoutMs", "msg.recv": "waitMs", "msg.waitFor": "waitMs",
}

// followingCaller is a client whose waits (surface.waitEvent: surface wait, surface_ask, interviews; a notice's answer,
// a message, a channel) follow the daemon across a server replace, as op waits do. A live upgrade hands the question over — the surface,
// its queued answers, and the terminal's needs-input — so the next daemon can answer the same wait; a wait that
// failed on the broken pipe instead lost the answer the user was about to give. Every other call goes to the
// current client unchanged. Close closes the clients it reconnected, never the one it was given.
type followingCaller struct {
	c       opCaller
	first   opCaller
	connect func() (opCaller, error)
	sleep   func(time.Duration)
}

func followReplace(c *Client, connect func() (*Client, error)) *followingCaller {
	return &followingCaller{c: c, first: c, sleep: time.Sleep, connect: func() (opCaller, error) {
		next, err := connect()
		if err != nil {
			return nil, err
		}
		return next, nil
	}}
}

func (f *followingCaller) Call(method string, params any) (json.RawMessage, error) {
	p, ok := params.(map[string]any)
	budgetKey, follows := followedWaits[method]
	if wait, said := waitLeft(p, budgetKey); method == "msg.recv" && (!said || wait <= 0) {
		follows = false // it only looks
	}
	if !follows || !ok || f.c == nil {
		if f.c == nil {
			return nil, errors.New("the session server went away and did not come back")
		}
		return f.c.Call(method, params)
	}
	// callAcrossReplace closes whatever client it leaves behind.
	res, last, err := callAcrossReplace(f.c, f.connect, method, p, budgetKey, f.sleep)
	f.c = last
	return res, err
}

func (f *followingCaller) Close() error {
	if f.c != nil && f.c != f.first {
		return f.c.Close()
	}
	return nil
}

// reconnectWithin retries connect with a growing pause until it works or window has passed.
func reconnectWithin(connect func() (opCaller, error), window time.Duration, sleep func(time.Duration)) (opCaller, error) {
	start := time.Now()
	pause := 500 * time.Millisecond
	for {
		sleep(pause)
		c, err := connect()
		if err == nil {
			return c, nil
		}
		if time.Since(start) >= window {
			return nil, err
		}
		if pause < 5*time.Second {
			pause *= 2
		}
	}
}

// waitOperation is waitAcrossReplace for a CLI client: it reconnects the way the client was connected (local, or
// --host) and closes whatever it ends on except the client it was given, which the caller still owns.
func waitOperation(client *Client, connect func() (*Client, error), params map[string]any) (json.RawMessage, error) {
	res, last, err := waitAcrossReplace(client, func() (opCaller, error) {
		c, err := connect()
		if err != nil {
			return nil, err
		}
		return c, nil
	}, params, time.Sleep)
	if last != nil && last != opCaller(client) {
		_ = last.Close()
	}
	return res, err
}
