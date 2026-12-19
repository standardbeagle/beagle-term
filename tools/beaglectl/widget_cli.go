package main

import (
	"encoding/json"
	"fmt"
	"io"
	"os"
)

// beaglectl widget publish|remove|list: published widgets (docs/features/surfaces.md § Published
// widgets). A program keeps a named table, list or chart in the window — agnt's incidents, proxies and
// processes — by publishing a JSON document under a name, again whenever it changes. It is a surface the
// daemon validates and rebuilds (surface.publish), owned by the terminal the program runs in, replaced in
// place on each publish, and kept (marked ended) after the program exits.
//
// `beaglectl widget <id>` without one of these words is still the GUI's widget.get (read a widget's data).

const widgetUsage = `beaglectl widget — publish a live table, list or chart into the BeagleTerm window

  beaglectl widget publish <name> --json <document|->   Publish (or replace) the widget <name>; "-" reads stdin
  beaglectl widget publish <name> --file <path>         ... the document from a file
  beaglectl widget remove <name>                         Remove one of yours
  beaglectl widget list                                  Every published widget on this host (JSON)
  beaglectl widget <id>                                  Read the data behind a widget the window drew

The document (refused, with the reason, when it does not fit; unknown fields are dropped):

  {"kind": "table", "title": "Incidents", "caption": "2 open",
   "columns": [{"key": "time", "label": "Time"}, {"key": "msg", "label": "Message", "align": "left"}],
   "rows": [{"id": "inc-1", "status": "error", "cells": {"time": "12:01", "msg": "TypeError: x"}}],
   "actions": [{"id": "open", "label": "Open dashboard", "effect": {"type": "open", "target": "http://localhost:3000"}}]}
  {"kind": "list", "items": [{"id": "dev", "label": "dev server", "detail": ":5173", "badge": "up", "status": "ok"}]}
  {"kind": "chart", "type": "line|area|bar", "y": {"label": "req/s"}, "series": [{"name": "proxy", "points": [["12:00", 4]]}]}

  status: ok | info | warn | error | muted. Cells are strings, numbers, booleans or null.
  Limits: 24 columns, 500 rows or items, 12 series x 2000 points, 500 chars a cell, 256 KiB.

The widget is your terminal's (BEAGLE_PROCESS_TOKEN; outside a BeagleTerm terminal you have none) and is
drawn above its output. Publish the same name again to update it in place. When your program exits it
stays, marked ended, until the user dismisses it (kept at most a day). Every command takes --host.`

// widgetSubcommands are the words that make `beaglectl widget` a publisher's command rather than widget.get.
var widgetSubcommands = map[string]bool{"publish": true, "remove": true, "rm": true, "list": true, "ls": true}

func cmdWidgetPublish(args []string) {
	if len(args) > 1 && (args[1] == "--help" || args[1] == "-h") {
		fmt.Fprintln(os.Stderr, widgetUsage)
		return
	}
	host, rest := takeHostFlag(args[1:])
	c, err := connectForOp(host)
	if err != nil {
		fatal(err.Error())
	}
	defer c.Close()
	os.Exit(runWidget(c, args[0], rest, readStdin, os.ReadFile, os.Stdout, os.Stderr))
}

func init() {
	declareTargets("widget", map[string]int{"publish": 1, "remove": 1, "rm": 1})
}

func runWidget(c caller, sub string, args []string, stdin func() (string, error),
	readFile func(string) ([]byte, error), out, errOut io.Writer) int {
	fail := func(format string, a ...any) int {
		fmt.Fprintf(errOut, "beaglectl: "+format+"\n", a...)
		return 1
	}
	call := func(method string, params map[string]any) (json.RawMessage, int) {
		raw, err := c.Call(method, params)
		if err != nil {
			return nil, fail("%s", msgRefusalText(err))
		}
		return raw, 0
	}
	// --as is a claim the daemon checks against the terminal's token; it is not needed and decides nothing.
	self, args := takeStringFlag(args, "--as")

	switch sub {
	case "publish":
		jsonArg, rest := takeStringFlag(args, "--json")
		fileArg, rest := takeStringFlag(rest, "--file")
		if len(rest) != 1 || (jsonArg == "") == (fileArg == "") {
			return fail("usage: beaglectl widget publish <name> (--json <document|-> | --file <path>)")
		}
		var text string
		switch {
		case fileArg != "":
			b, err := readFile(fileArg)
			if err != nil {
				return fail("%v", err)
			}
			text = string(b)
		case jsonArg == "-":
			s, err := stdin()
			if err != nil {
				return fail("%v", err)
			}
			text = s
		default:
			text = jsonArg
		}
		var doc any
		if err := json.Unmarshal([]byte(text), &doc); err != nil {
			return fail("the document must be JSON: %v", err)
		}
		_, code := call("surface.publish", map[string]any{"as": self, "name": rest[0], "carrier": "rpc", "document": doc})
		return code

	case "remove", "rm":
		if len(args) != 1 {
			return fail("usage: beaglectl widget remove <name>")
		}
		_, code := call("surface.close", map[string]any{"as": self, "id": args[0]})
		return code

	case "list", "ls":
		raw, code := call("surface.list", map[string]any{})
		if code != 0 {
			return code
		}
		var reply struct {
			Surfaces []map[string]any `json:"surfaces"`
		}
		if err := json.Unmarshal(raw, &reply); err != nil {
			return fail("unexpected reply: %v", err)
		}
		widgets := []map[string]any{}
		for _, s := range reply.Surfaces {
			if s["published"] == true {
				widgets = append(widgets, s)
			}
		}
		b, _ := json.Marshal(map[string]any{"widgets": widgets})
		fmt.Fprintln(out, string(b))
		return 0
	}
	return fail("unknown widget command %q (beaglectl widget --help)", sub)
}
