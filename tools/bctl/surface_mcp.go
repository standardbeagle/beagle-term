package main

import (
	"encoding/json"
	"errors"
	"fmt"
	"strings"
)

// The surface MCP tools (docs/features/surfaces.md): an agent posts something richer than text —
// markdown, a table, a chart, a form, a list, or a sandboxed HTML frame — beside its terminal or
// chat, and collects what the user did with it. The owner is the terminal the agent runs in, which the
// daemon knows from its token, exactly as for the messaging tools; `as` is only a claim it checks.

const surfaceKinds = "markdown | table | chart | form | list | progress | frame"

// objArg reads an object argument. Some agents send an object as a JSON string; that is accepted.
func objArg(a map[string]any, k string) (any, bool, error) {
	v, ok := a[k]
	if !ok || v == nil {
		return nil, false, nil
	}
	if s, isStr := v.(string); isStr {
		var parsed any
		if err := json.Unmarshal([]byte(s), &parsed); err != nil {
			return nil, false, fmt.Errorf("%s must be JSON: %v", k, err)
		}
		return parsed, true, nil
	}
	return v, true, nil
}

// surfaceParams copies the optional surface fields an agent passed into the RPC's params.
func surfaceParams(a map[string]any, params map[string]any) error {
	for _, k := range []string{"title", "placement", "state", "kind", "terminal", "keep"} {
		if v := strArg(a, k); v != "" {
			params[k] = v
		}
	}
	for _, k := range []string{"data", "actions"} {
		v, ok, err := objArg(a, k)
		if err != nil {
			return err
		}
		if ok {
			params[k] = v
		}
	}
	return nil
}

func surfaceCall(s *mcpServer, a map[string]any, method string, params map[string]any) (string, error) {
	return s.withClient(a, func(c *Client) (string, error) {
		f := followReplace(c, func() (*Client, error) { return s.dial(strArg(a, "host")) })
		defer f.Close()
		r, err := callWithPage(f, method, params)
		if err != nil {
			return "", errors.New(msgRefusalText(err))
		}
		return withTerminalNote(params, r), nil
	})
}

// surfacePage puts the page html_file names into params, which are then a frame's.
func surfacePage(a, params map[string]any) (note string, err error) {
	file := strArg(a, "html_file")
	if file == "" {
		return "", nil
	}
	if k, _ := params["kind"].(string); k != "" && k != "frame" && k != "markdown" {
		return "", fmt.Errorf("html_file is a page: kind frame, not %s", k)
	}
	params["kind"] = "frame"
	return pageFromFile(params, file)
}

// defaultAskActions are the buttons surface_ask shows when the agent names none.
var defaultAskActions = []any{
	map[string]any{"id": "approve", "label": "Approve", "key": "a", "style": "primary"},
	map[string]any{"id": "reject", "label": "Request changes", "key": "r"},
}

// ownWords is the name of a question's last field, for the user's own words. ownWordsAlone is the answer when they are
// all of it: an id of its own, because an asker's choice may be called "comment". The window and the phone show that
// button only once something is written (SurfaceCard, InboxItem).
const (
	ownWords      = "comment"
	ownWordsAlone = "own-words"
	// maxSurfaceActions is the daemon's limit (SurfaceStore.MaxActions): one more and it refuses the whole question.
	maxSurfaceActions = 16
)

// withOwnWords ends a question with an open text field: a text to read becomes a form of that one field, a form gets it
// after its own unless its last one is open already, and a page gets it under it. The other kinds have no fields to add it to.
func withOwnWords(params map[string]any) {
	data, _ := params["data"].(map[string]any)
	kind, _ := params["kind"].(string)
	if data == nil || (kind != "markdown" && kind != "form" && kind != "frame") {
		return
	}
	actions, _ := params["actions"].([]any)
	for _, a := range actions {
		if m, _ := a.(map[string]any); m["id"] == ownWordsAlone {
			return // the asker's own action of that name: the window would take it for this one
		}
	}
	old, _ := data["fields"].([]any)
	has := false
	for _, f := range old {
		m, _ := f.(map[string]any)
		has = has || m["name"] == ownWords
	}
	if !has {
		if len(old) > 0 {
			if last, _ := old[len(old)-1].(map[string]any); last["type"] == "textarea" {
				return // it ends with the asker's own open field
			}
		}
		form := map[string]any{}
		for k, v := range data {
			form[k] = v
		}
		form["fields"] = append(append([]any{}, old...),
			map[string]any{"name": ownWords, "label": "In your own words (optional)", "type": "textarea"})
		if kind != "frame" { // a page keeps its kind; the window draws the field under it
			params["kind"] = "form"
		}
		params["data"] = form
	}
	if len(actions) >= maxSurfaceActions {
		return // the field still goes with whichever of them is pressed
	}
	params["actions"] = append(append([]any{}, actions...), map[string]any{"id": ownWordsAlone, "label": "Send only my words"})
}

// surfaceMCPTools is every surface tool, the published-widget ones (widget_mcp.go) included.
func surfaceMCPTools() []mcpTool {
	return append(postedSurfaceMCPTools(), widgetMCPTools()...)
}

func postedSurfaceMCPTools() []mcpTool {
	asProp := str("Your own address (%N or processId). Only when not running inside a BeagleTerm terminal.")
	actionsProp := map[string]any{
		"type": "array",
		"description": "Buttons: [{id, label, key?, style?: primary|danger, effect?}]. effect {type:\"event\"} (default) " +
			"comes back to you through surface_wait_event; {type:\"open\", target:url-or-path} opens it for the user: " +
			"an http(s) URL in their browser (your localhost ports forwarded), a path on your host in the window's viewer; " +
			"{type:\"command\", command:\"…\"} proposes one command line the user must confirm before it is typed " +
			"into your terminal. Nothing ever runs without the user pressing it.",
		"items": map[string]any{"type": "object"},
	}
	dataProp := map[string]any{
		"type": "object",
		"description": "Shape by kind. markdown: {markdown}. table: {columns:[{key,label}], rows:[{…}]}. " +
			"chart: {type: line|area|bar|scatter|pie, x?:{label}, y?:{label}, series:[{name, points:[[x,y],…]}]}. " +
			"form: {fields:[{name, label, type: text|textarea|select|checkbox|number, options?, value?}], markdown?}. " +
			"list: {items:[{id, label, detail?, badge?}]}. progress: {value, max?, label?}. " +
			"frame: {html} — a full HTML page in a sandboxed iframe (no network; inline script and style only); give a page you have " +
			"as a file with html_file instead. " +
			"From the page, window.beagle.action(id, values) raises an event back to you and " +
			"window.beagle.onData(fn) receives the latest data on every surface_update.",
	}
	htmlFileProp := str("A path to an HTML file on this host, shown as the page (kind frame): a report or design with its pictures, up to " +
		"16 MB. Relative <img> files are put into it; scripts and styles must be inline. Never open such a page in the viewer or a browser.")
	keepProp := str("Why this page must stay after its answer (shown to the user). Leave it out: an answered page closes itself.")
	return []mcpTool{
		{
			Name:        "surface_post",
			Annotations: toTheUser,
			Description: "Show something richer than text beside your terminal or chat - use it instead of printing a markdown table, " +
				"test results, a report or a dashboard: a plan or summary (markdown), a " +
				"table, a chart, a form, a list, a progress bar, or a full HTML page (frame). Posting the same id again " +
				"replaces it in place. placement: panel (beside the terminal, the default), pinned (a strip at the top " +
				"that never scrolls away), inline; overlay is the panel too. A report or design page you wrote as an HTML file goes here with html_file, " +
				"never to ui viewer or browser. Add actions to ask the user something, then call " +
				"surface_wait_event — or use surface_ask to do both at once. Once answered it closes itself; the answer stays in the history. Kinds: " + surfaceKinds + ".",
			InputSchema: schema(map[string]map[string]any{
				"id":        str("Your stable id for this surface (letters, digits, - _ . :; up to 64)."),
				"kind":      str(surfaceKinds),
				"title":     str("Shown in the surface's header."),
				"placement": {"type": "string", "enum": []string{"panel", "pinned", "overlay", "inline"}},
				"terminal":  str(aboutTerminal),
				"data":      dataProp,
				"html_file": htmlFileProp,
				"actions":   actionsProp,
				"keep":      keepProp,
				"as":        asProp,
			}, "id"),
			handler: func(s *mcpServer, a map[string]any) (string, error) {
				self := strArg(a, "as")
				id, err := requireStr(a, "id")
				if err != nil {
					return "", err
				}
				params := map[string]any{"as": self, "id": id, "carrier": "mcp"}
				if err := surfaceParams(a, params); err != nil {
					return "", err
				}
				note, err := surfacePage(a, params)
				if err != nil {
					return "", err
				}
				if params["kind"] == nil || params["data"] == nil {
					return "", errors.New("pass kind and data, or html_file for a page")
				}
				reply, err := surfaceCall(s, a, "surface.post", params)
				return withNote(reply, note, err)
			},
		},
		{
			Name:        "surface_update",
			Annotations: toTheUser,
			Description: "Change part of a surface you posted: data, title, actions, placement, or state (fresh | stale). " +
				"Only the fields you pass change. A frame receives new data through window.beagle.onData. Use it for progress " +
				"over time (rows as tests finish, a chart as runs land) instead of printing a new copy each time.",
			InputSchema: schema(map[string]map[string]any{
				"id":        str("The surface's id."),
				"title":     str("New title."),
				"placement": {"type": "string", "enum": []string{"panel", "pinned", "overlay", "inline"}},
				"terminal":  str(aboutTerminal),
				"state":     {"type": "string", "enum": []string{"fresh", "stale"}},
				"html_file": str("A frame's new page, from a file (as for surface_post). New data without a page keeps the page, and a new page without data keeps the data."),
				"data":      dataProp,
				"actions":   actionsProp,
				"keep":      keepProp,
				"as":        asProp,
			}, "id"),
			handler: func(s *mcpServer, a map[string]any) (string, error) {
				self := strArg(a, "as")
				id, err := requireStr(a, "id")
				if err != nil {
					return "", err
				}
				params := map[string]any{"as": self, "id": id}
				if err := surfaceParams(a, params); err != nil {
					return "", err
				}
				if params["data"] == nil && strArg(a, "html_file") != "" {
					// A new page alone: the values the page was given stay.
					params["keepData"] = true
				}
				note, err := surfacePage(a, params)
				if err != nil {
					return "", err
				}
				delete(params, "kind")
				reply, err := surfaceCall(s, a, "surface.update", params)
				return withNote(reply, note, err)
			},
		},
		{
			Name:        "surface_close",
			Description: "Remove a surface you posted, or (with owner) one a terminal that has exited left behind.",
			InputSchema: schema(map[string]map[string]any{"id": str("The surface's id."), "as": asProp,
				"owner": str("Only for a surface whose terminal has exited: that terminal's processId.")}, "id"),
			Annotations: destructive,
			handler: func(s *mcpServer, a map[string]any) (string, error) {
				id, err := requireStr(a, "id")
				if err != nil {
					return "", err
				}
				if owner := strArg(a, "owner"); owner != "" {
					return surfaceCall(s, a, "surface.close", map[string]any{"ownerProcessId": owner, "id": id})
				}
				self := strArg(a, "as")
				return surfaceCall(s, a, "surface.close", map[string]any{"as": self, "id": id})
			},
		},
		{
			Name:        "note_pin",
			Annotations: toTheUser,
			Description: "Pin a short markdown note to the top of your terminal or chat — a progress summary that stays " +
				"visible while the transcript scrolls. Calling it again with the same id replaces the note. It stays " +
				"(read-only) after you exit until the user dismisses it. Use it instead of repeating \"step 3/5 done\" in your output.",
			InputSchema: schema(map[string]map[string]any{
				"markdown": str("The note. Keep it to a few lines."),
				"title":    str("Optional heading."),
				"id":       str("Default \"note\"; use another id for a second note."),
				"as":       asProp,
			}, "markdown"),
			handler: func(s *mcpServer, a map[string]any) (string, error) {
				self := strArg(a, "as")
				md, err := requireStr(a, "markdown")
				if err != nil {
					return "", err
				}
				id := strArg(a, "id")
				if id == "" {
					id = "note"
				}
				params := map[string]any{
					"as": self, "id": id, "carrier": "mcp", "kind": "markdown", "placement": "pinned",
					"data": map[string]any{"markdown": md},
				}
				if t := strArg(a, "title"); t != "" {
					params["title"] = t
				}
				return surfaceCall(s, a, "surface.post", params)
			},
		},
		{
			Name: "surface_wait_event",
			Description: "Wait for the user to act on one of your surfaces: a button press, a form submission, an " +
				"action raised from a frame, or a dismissal (type \"dismissed\"). Returns the events with actionId and " +
				"values (form fields by name; values.attachedFiles: [{path, name, size, type?}] is what the user attached). Use it instead of polling; wait_seconds up to 600.",
			InputSchema: schema(map[string]map[string]any{
				"surface_id":   str("Only events from this surface (others stay queued)."),
				"wait_seconds": num("Wait this long for an event (0-600)."),
				"as":           asProp,
			}),
			Annotations: readOnly,
			handler: func(s *mcpServer, a map[string]any) (string, error) {
				self := strArg(a, "as")
				params := map[string]any{"as": self}
				if id := strArg(a, "surface_id"); id != "" {
					params["surfaceId"] = id
				}
				if w := numArg(a, "wait_seconds", 0); w > 0 {
					params["waitMs"] = int(w * 1000)
				}
				return s.withClient(a, func(c *Client) (string, error) {
					f := followReplace(c, func() (*Client, error) { return s.dial(strArg(a, "host")) })
					defer f.Close()
					got, err := waitSurfaceEvents(f, params)
					if err != nil {
						return "", err
					}
					got.ackAll()
					return string(got.raw), nil
				})
			},
		},
		{
			Name:        "surface_ask",
			Annotations: toTheUser,
			Description: "Ask the user to review something and answer, in one call: posts a surface (markdown by default) " +
				"with actions — Approve / Request changes when you name none — and waits for the answer. Returns " +
				"{answer: actionId | \"own-words\" | \"dismissed\" | \"timeout\", values, files?: [{path, name, size, type?}] (what the user attached: read them at path)}. It ends with a field for the user's own words: " +
				"read values.comment with every answer; answer \"own-words\" means they wrote and pressed none of your actions. `earlier` lists answers to a previous question under this " +
				"id that nobody had read. For a plan or document to approve (a page: html_file), or a form " +
				"to fill (kind form; the values come back by field name). One decision between options is notice_post with " +
				"question.options; several decisions are interview_ask, one card each. " +
				"Up to 600 seconds; on timeout the surface stays up and surface_wait_event can keep waiting (snoozedUntil: the user put it off until then).",
			InputSchema: schema(map[string]map[string]any{
				"id":           str("Your stable id for this question."),
				"title":        str("The question or the document's title."),
				"markdown":     str("The body, for kind markdown (the default)."),
				"kind":         str("markdown (default), form, table, chart, list or frame."),
				"data":         dataProp,
				"html_file":    htmlFileProp,
				"actions":      actionsProp,
				"keep":         keepProp,
				"placement":    {"type": "string", "enum": []string{"panel", "pinned", "overlay", "inline"}},
				"terminal":     str(aboutTerminal),
				"comment":      {"type": "boolean", "description": "false: no field for the user's own words (default true). Only when you cannot use them."},
				"wait_seconds": num("How long to wait for the answer (default 600)."),
				"as":           asProp,
			}, "id"),
			handler: func(s *mcpServer, a map[string]any) (string, error) {
				self := strArg(a, "as")
				id, err := requireStr(a, "id")
				if err != nil {
					return "", err
				}
				params := map[string]any{"as": self, "id": id, "carrier": "mcp", "kind": "markdown"}
				if err := surfaceParams(a, params); err != nil {
					return "", err
				}
				note, err := surfacePage(a, params)
				if err != nil {
					return "", err
				}
				if _, has := params["data"]; !has {
					md := strArg(a, "markdown")
					if md == "" {
						return "", errors.New("pass markdown, html_file, or data for the kind")
					}
					params["data"] = map[string]any{"markdown": md}
				}
				if _, has := params["actions"]; !has {
					params["actions"] = defaultAskActions
				}
				if v, given := a["comment"].(bool); !given || v {
					withOwnWords(params)
				}
				wait := numArg(a, "wait_seconds", 600)
				if wait <= 0 || wait > 600 {
					wait = 600
				}
				return s.withClient(a, func(c *Client) (string, error) {
					f := followReplace(c, func() (*Client, error) { return s.dial(strArg(a, "host")) })
					defer f.Close()
					r, err := askSurface(f, self, id, params, wait)
					return withNote(r, note, err)
				})
			},
		},
	}
}

// askSurface posts a question and waits for its answer: it first takes what is already queued for
// the id, so an old press cannot answer a new question. Returns surface_ask's {answer, values}; `earlier`
// holds the answers among those old presses, which nobody had read.
func askSurface(c caller, self, id string, params map[string]any, waitSeconds float64) (string, error) {
	old, err := waitSurfaceEvents(c, map[string]any{"as": self, "surfaceId": id})
	if err != nil {
		return "", err
	}
	posted, err := callWithPage(c, "surface.post", params)
	if err != nil {
		return "", errors.New(msgRefusalText(err))
	}
	// Acknowledged with the wait below, so they cannot answer it, and only once the new question is up.
	old.ackLater(len(old.ids))
	got, err := waitSurfaceEvents(c, map[string]any{"as": self, "surfaceId": id, "waitMs": int(waitSeconds * 1000)})
	if err != nil {
		return "", withEarlier(err, old.earlierAnswers())
	}
	answer, err := askAnswer(got.raw, old.earlierAnswers())
	if err != nil {
		return "", err
	}
	got.ackAll()
	if terminalNotTaken(params, posted) {
		return withTerminalNote(params, []byte(answer)), nil
	}
	return answer, nil
}

// askAnswer turns a surface.waitEvent reply into surface_ask's {answer, values}.
func askAnswer(raw json.RawMessage, earlier []any) (string, error) {
	var reply struct {
		Events []struct {
			Type     string          `json:"type"`
			ActionID *string         `json:"actionId"`
			Values   json.RawMessage `json:"values"`
		} `json:"events"`
		Snoozed string `json:"snoozedUntil"`
	}
	if err := json.Unmarshal(raw, &reply); err != nil {
		return "", err
	}
	out := map[string]any{"answer": "timeout"}
	if reply.Snoozed != "" {
		out["snoozedUntil"] = reply.Snoozed
	}
	if len(reply.Events) > 0 {
		e := reply.Events[0]
		switch {
		case e.Type == "dismissed":
			out["answer"] = "dismissed"
		case e.ActionID != nil:
			out["answer"] = *e.ActionID
		}
		if len(e.Values) > 0 && !strings.EqualFold(string(e.Values), "null") {
			out["values"] = e.Values
			if files := attachedFiles(e.Values); files != nil {
				out["files"] = files
			}
		}
	}
	if len(earlier) > 0 {
		out["earlier"] = earlier
	}
	b, err := json.Marshal(out)
	return string(b), err
}
