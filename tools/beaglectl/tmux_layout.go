package main

import (
	"encoding/json"
	"errors"
	"fmt"
	"strconv"
	"strings"
)

// The fake tmux's layout and window commands. Layout belongs to the BeagleTerm window — a desktop's
// pane tree — so these are validated here, relayed through the daemon (pane.layout, pane.join,
// pane.break, pane.newWindow) and applied by the window that shows the panes. A tmux window is a
// BeagleTerm desktop: new-window and new-session -d open one.
//
// Like tmux, a command with no -t means the session's CURRENT pane, not the pane the script runs in:
// after `new-window` or `split-window` (without -d) that is the new pane, so
//
//	tmux new-window -n fleet htop; tmux split-window "ssh -tt web htop"; tmux select-pane -T web
//
// titles the ssh pane. Within one invocation the shim tracks it itself; across invocations the
// daemon does (the "~%N" target: the current pane as seen from %N). kill-pane and respawn-pane
// follow the same rule, so `split-window \; kill-pane` ends the new pane. Reading commands — display,
// list-panes, send-keys, capture-pane — keep meaning the caller's own pane, which is what agent
// teams ask `display -p '#{pane_id}'` for.

// layoutNames are tmux's preset layouts; a name may be abbreviated to a unique prefix, as in tmux.
var layoutNames = []string{"even-horizontal", "even-vertical", "main-horizontal", "main-vertical", "tiled"}

func lookupLayout(name string) (string, error) {
	var hit string
	for _, l := range layoutNames {
		if l == name {
			return l, nil
		}
		if strings.HasPrefix(l, name) {
			if hit != "" {
				return "", fmt.Errorf("ambiguous layout: %s", name)
			}
			hit = l
		}
	}
	if hit == "" {
		if strings.Contains(name, ",") {
			return "", fmt.Errorf("invalid layout: %s (BeagleTerm's tmux takes the preset layouts, not a layout string)", name)
		}
		return "", fmt.Errorf("invalid layout: %s", name)
	}
	return hit, nil
}

// unsupported refuses the flags of `letters` that were given, the way tmux words an unknown flag.
func (r *tmuxRun) unsupported(cmd string, o tmuxOpts, letters string) (int, bool) {
	for i := 0; i < len(letters); i++ {
		c := letters[i]
		if o.flags[c] {
			return r.fail("%s -%c: not supported by BeagleTerm's tmux", cmd, c), true
		}
		if _, ok := o.vals[c]; ok {
			return r.fail("%s -%c: not supported by BeagleTerm's tmux", cmd, c), true
		}
	}
	return 0, false
}

// currentTarget is paneTarget for commands that act on the session's current pane when no -t is
// given: the pane this invocation last opened, else the daemon's current pane seen from ours.
func (r *tmuxRun) currentTarget(t string) (string, error) {
	if t != "" {
		return r.paneTarget(t)
	}
	if r.current != "" {
		return r.current, nil
	}
	p := r.env("TMUX_PANE")
	if p == "" {
		return "", errors.New("no current pane (TMUX_PANE is not set)")
	}
	return "~" + p, nil
}

// splitParams turns -h/-v/-b/-f/-p/-l into pane.split's placement. -l in cells is converted to a
// percentage of the target pane, which is what the window's layout works in.
func (r *tmuxRun) splitParams(o tmuxOpts, target string, params map[string]any) error {
	dir := "v"
	if o.flags['h'] {
		dir = "h"
	}
	params["dir"] = dir
	if o.flags['b'] {
		params["before"] = true
	}
	if o.flags['f'] {
		params["full"] = true
	}
	size, fromP := o.vals['p'], true
	if l, ok := o.vals['l']; ok {
		size, fromP = l, false
	}
	if size == "" {
		return nil
	}
	if pct, isPct := strings.CutSuffix(size, "%"); isPct {
		n, err := strconv.Atoi(pct)
		if err != nil || n <= 0 || n >= 100 {
			return fmt.Errorf("size is invalid: %s", size)
		}
		params["percent"] = n
		return nil
	}
	n, err := strconv.Atoi(size)
	if err != nil || n <= 0 {
		return fmt.Errorf("size is invalid: %s", size)
	}
	if fromP {
		if n >= 100 {
			return fmt.Errorf("size is invalid: %s", size)
		}
		params["percent"] = n
		return nil
	}
	// Cells: a share of the target's width (-h) or height.
	w, err := r.window(target)
	if err != nil {
		return err
	}
	row := w.focusRow()
	var whole *int
	if row != nil {
		whole = row.Rows
		if dir == "h" {
			whole = row.Cols
		}
	}
	if whole == nil || *whole <= 1 {
		return nil // size unknown: an even split
	}
	params["percent"] = max(1, min(99, n*100 / *whole))
	return nil
}

func (r *tmuxRun) printNew(o tmuxOpts, paneID string) int {
	if o.flags['P'] {
		return r.printFormat(o.vals['F'], "#{session_name}:#{window_index}.#{pane_index}", paneID)
	}
	return 0
}

// newWindow is new-window, and new-session -d: a terminal on a new BeagleTerm desktop.
func (r *tmuxRun) newWindow(o tmuxOpts, session bool) int {
	cmd := "new-window"
	if session {
		cmd = "new-session"
	}
	if !session {
		if code, refused := r.unsupported(cmd, o, "kS"); refused {
			return code
		}
	}
	source, err := r.currentTarget("")
	if t := o.vals['t']; t != "" && !session {
		// -t names where tmux would insert the window; any pane of that session will do as the source.
		if s, terr := r.paneTarget(t); terr == nil {
			source, err = s, nil // -t is enough: no current pane needed
		}
	}
	if err != nil {
		return r.fail("%v", err)
	}
	name := o.vals['n']
	if name == "" && session {
		name = o.vals['s']
	}
	params := map[string]any{"target": source, "argv": o.rest, "cwd": r.startCwd(o), "detached": o.flags['d'] || session}
	if name != "" {
		params["name"] = name
	}
	raw, err := r.call("pane.newWindow", params)
	if err != nil {
		return r.fail("%v", tmuxError(err, source))
	}
	var reply struct {
		PaneID string `json:"paneId"`
	}
	_ = json.Unmarshal(raw, &reply)
	if !o.flags['d'] && !session && reply.PaneID != "" {
		r.current = reply.PaneID
	}
	return r.printNew(o, reply.PaneID)
}

// layoutCall relays one pane.layout operation.
func (r *tmuxRun) layoutCall(target string, params map[string]any) int {
	params["target"] = target
	if _, err := r.call("pane.layout", params); err != nil {
		return r.fail("%v", tmuxError(err, target))
	}
	return 0
}

func (r *tmuxRun) selectLayout(o tmuxOpts) int {
	if code, refused := r.unsupported("select-layout", o, "Enop"); refused {
		return code
	}
	if len(o.rest) == 0 {
		return 0 // re-apply: the window keeps its layout
	}
	layout, err := lookupLayout(o.rest[0])
	if err != nil {
		return r.fail("%v", err)
	}
	target, err := r.currentTarget(o.vals['t'])
	if err != nil {
		return r.fail("%v", err)
	}
	return r.layoutCall(target, map[string]any{"op": "select-layout", "layout": layout})
}

func (r *tmuxRun) selectPaneLayout(o tmuxOpts) int {
	if code, refused := r.unsupported("select-pane", o, "deMm"); refused {
		return code
	}
	target, err := r.currentTarget(o.vals['t'])
	if err != nil {
		return r.fail("%v", err)
	}
	if title, ok := o.vals['T']; ok {
		if _, err := r.call("pane.setTitle", map[string]any{"target": target, "title": title}); err != nil {
			return r.fail("%v", tmuxError(err, target))
		}
	}
	for _, d := range "LRUD" {
		if o.flags[byte(d)] {
			return r.layoutCall(target, map[string]any{"op": "select-dir", "direction": string(d)})
		}
	}
	if o.vals['t'] != "" {
		code := r.layoutCall(target, map[string]any{"op": "focus"})
		if code == 0 && strings.HasPrefix(target, "%") {
			r.current = target
		}
		return code
	}
	return 0 // -l (last pane), -P/-g (style): nothing to do
}

func (r *tmuxRun) resizePane(o tmuxOpts) int {
	if code, refused := r.unsupported("resize-pane", o, "MT"); refused {
		return code
	}
	target, err := r.currentTarget(o.vals['t'])
	if err != nil {
		return r.fail("%v", err)
	}
	if o.flags['Z'] {
		return r.layoutCall(target, map[string]any{"op": "zoom"})
	}
	for _, axis := range []byte{'x', 'y'} {
		v, ok := o.vals[axis]
		if !ok {
			continue
		}
		params := map[string]any{"op": "resize-to", "axis": string(axis)}
		if pct, isPct := strings.CutSuffix(v, "%"); isPct {
			n, err := strconv.Atoi(pct)
			if err != nil || n < 1 || n > 100 {
				return r.fail("width is invalid: %s", v)
			}
			params["percent"] = n
		} else {
			n, err := strconv.Atoi(v)
			if err != nil || n < 1 {
				return r.fail("width is invalid: %s", v)
			}
			params["cells"] = n
		}
		return r.layoutCall(target, params)
	}
	cells := 1
	if len(o.rest) > 0 {
		n, err := strconv.Atoi(o.rest[0])
		if err != nil || n < 1 {
			return r.fail("adjustment is invalid: %s", o.rest[0])
		}
		cells = n
	}
	for _, d := range "LRUD" {
		if o.flags[byte(d)] {
			return r.layoutCall(target, map[string]any{"op": "resize", "direction": string(d), "cells": cells})
		}
	}
	return 0
}

func (r *tmuxRun) swapPane(o tmuxOpts) int {
	if code, refused := r.unsupported("swap-pane", o, "Z"); refused {
		return code
	}
	dst, err := r.currentTarget(o.vals['t'])
	if err != nil {
		return r.fail("%v", err)
	}
	var src string
	switch {
	case o.vals['s'] != "":
		if src, err = r.paneTarget(o.vals['s']); err != nil {
			return r.fail("%v", err)
		}
	case o.flags['D'] || o.flags['U']:
		// With the next (-D) or previous (-U) pane of the window, wrapping.
		w, err := r.window(dst)
		if err != nil {
			return r.fail("%v", err)
		}
		at := -1
		for i, p := range w.Panes {
			if p.PaneID == w.Focus {
				at = i
			}
		}
		if at < 0 || len(w.Panes) < 2 {
			return 0
		}
		step := 1
		if o.flags['U'] {
			step = len(w.Panes) - 1
		}
		src, dst = w.Panes[at].PaneID, w.Panes[(at+step)%len(w.Panes)].PaneID
	default:
		return r.fail("swap-pane: no source pane (give -s, -D or -U)")
	}
	return r.layoutCall(src, map[string]any{"op": "swap", "other": dst})
}

func (r *tmuxRun) breakPane(o tmuxOpts) int {
	if code, refused := r.unsupported("break-pane", o, "ab"); refused {
		return code
	}
	src := o.vals['s']
	if src == "" {
		src = o.vals['t'] // tmux before 2.4 took the pane as -t
	}
	target, err := r.currentTarget(src)
	if err != nil {
		return r.fail("%v", err)
	}
	params := map[string]any{"target": target, "detached": o.flags['d']}
	if n := o.vals['n']; n != "" {
		params["name"] = n
	}
	raw, err := r.call("pane.break", params)
	if err != nil {
		var rpc *RPCError
		if errors.As(err, &rpc) && rpc.Reason() == "one-pane" {
			return r.fail("can't break with only one pane")
		}
		return r.fail("%v", tmuxError(err, target))
	}
	var reply struct {
		PaneID string `json:"paneId"`
	}
	_ = json.Unmarshal(raw, &reply)
	return r.printNew(o, reply.PaneID)
}

func (r *tmuxRun) joinPane(cmd string, o tmuxOpts) int {
	if o.vals['s'] == "" {
		return r.fail("%s: no source pane (give -s; BeagleTerm's tmux has no marked pane)", cmd)
	}
	src, err := r.paneTarget(o.vals['s'])
	if err != nil {
		return r.fail("%v", err)
	}
	target, err := r.currentTarget(o.vals['t'])
	if err != nil {
		return r.fail("%v", err)
	}
	params := map[string]any{"source": src, "target": target}
	if err := r.splitParams(o, target, params); err != nil {
		return r.fail("%v", err)
	}
	if _, err := r.call("pane.join", params); err != nil {
		return r.fail("%v", tmuxError(err, src))
	}
	return 0
}

func (r *tmuxRun) renameWindow(o tmuxOpts) int {
	if len(o.rest) == 0 {
		return r.fail("rename-window: a name is required")
	}
	target, err := r.currentTarget(o.vals['t'])
	if err != nil {
		return r.fail("%v", err)
	}
	if _, err := r.call("pane.renameWindow", map[string]any{"target": target, "name": o.rest[0]}); err != nil {
		return r.fail("%v", tmuxError(err, target))
	}
	return 0
}

type windowRow struct {
	WindowID     string  `json:"windowId"`
	Index        int     `json:"index"`
	Name         string  `json:"name"`
	Panes        int     `json:"panes"`
	ActivePaneID *string `json:"activePaneId"`
	DesktopID    *string `json:"desktopId"`
	Current      bool    `json:"current"`
}

// listWindows answers from pane.windows: every window (desktop) with a live pane.
func (r *tmuxRun) listWindows(o tmuxOpts) int {
	target, err := r.paneTarget(o.vals['t'])
	if err != nil && o.vals['t'] != "" {
		return r.fail("%v", err)
	}
	raw, err := r.call("pane.windows", map[string]any{"target": target})
	if err != nil {
		return r.fail("%v", tmuxError(err, target))
	}
	var reply struct {
		Windows []windowRow `json:"windows"`
	}
	if err := json.Unmarshal(raw, &reply); err != nil {
		return r.fail("%v", err)
	}
	format := o.vals['F']
	if format == "" {
		format = "#{window_index}: #{window_name}#{?window_active,*,} (#{window_panes} panes) #{window_id}"
	}
	for _, w := range reply.Windows {
		vars := r.paneVars(&windowInfo{WindowID: w.WindowID}, nil)
		vars["window_name"] = w.Name
		vars["window_panes"] = strconv.Itoa(w.Panes)
		vars["window_active"] = boolStr(w.Current)
		vars["window_flags"] = map[bool]string{true: "*", false: ""}[w.Current]
		vars["session_windows"] = strconv.Itoa(len(reply.Windows))
		if w.ActivePaneID != nil {
			vars["pane_id"] = *w.ActivePaneID
		}
		fmt.Fprintln(r.out, expandFormat(format, vars))
	}
	return 0
}
