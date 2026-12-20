package main

import (
	"encoding/json"
	"errors"
	"fmt"
	"io"
	"os"
	"path/filepath"
	"regexp"
	"sort"
	"strconv"
	"strings"
	"time"
)

// bctl docs: plans and dev docs, reviewed beside the terminal. A doc is posted as a markdown
// surface; its ```chart blocks (chart surface data as JSON) and ```html blocks (a page) become
// surfaces of their own beside it. A review asks Approve / Request changes with a comment and
// writes the outcome back into the doc's Status line, so the decision lives with the plan.

const docsUsage = `bctl docs — browse and review plans and dev docs beside this terminal

  bctl docs [<dir>...]                  Browse: an index, then view or review any doc (default docs/plans, docs)
  bctl docs list [<dir>...] [--json]    Print the index: status, date, title, path
  bctl docs view <file>                 Show a doc (and its chart and html blocks) until you dismiss it
  bctl docs review <file> [--wait 600] [--no-write]
                                             Ask for approval. Prints approved | changes-requested and the comment.
                                             Exit 0 approved, 3 changes requested, 2 dismissed, 124 timed out.
                                             Writes the Status line (and a Review notes entry) unless --no-write.

In a doc, a fenced block tagged chart holds chart data as JSON ({type, series:[{name, points}]});
one tagged html is shown as a sandboxed page. Every command takes --host.`

const (
	exitChangesRequested = 3
	maxDocBytes          = 60 * 1024
	maxIndexDocs         = 200
)

type docInfo struct {
	Path   string `json:"path"`
	Title  string `json:"title"`
	Status string `json:"status"`
	Date   string `json:"date"`
}

var (
	statusLine = regexp.MustCompile(`(?im)^(?:\*\*status:?\*\*:?|status:)[ \t]*([^\n]+?)[ \t]*$`)
	dateLine   = regexp.MustCompile(`(?im)^(?:\*\*date:?\*\*:?|date:)\s*(\d{4}-\d{2}-\d{2})`)
	fileDate   = regexp.MustCompile(`^(\d{4}-\d{2}-\d{2})-`)
	fenceStart = regexp.MustCompile("^(```+|~~~+)\\s*([A-Za-z0-9_-]*)\\s*$")
)

// docHead is the part of a doc whose Status and Date lines count: the front matter and the
// lines before the first section heading.
func docHead(text string) string {
	lines := strings.Split(text, "\n")
	for i, l := range lines {
		if i > 0 && strings.HasPrefix(l, "## ") {
			return strings.Join(lines[:i], "\n")
		}
		if i >= 40 {
			return strings.Join(lines[:i], "\n")
		}
	}
	return text
}

func parseDoc(path, text string) docInfo {
	d := docInfo{Path: path}
	for _, l := range strings.Split(text, "\n") {
		if t, ok := strings.CutPrefix(l, "# "); ok {
			d.Title = strings.TrimSpace(t)
			break
		}
	}
	if d.Title == "" {
		d.Title = strings.TrimSuffix(filepath.Base(path), filepath.Ext(path))
	}
	head := docHead(text)
	if m := statusLine.FindStringSubmatch(head); m != nil {
		d.Status = strings.Trim(m[1], "* ")
		if len(d.Status) > 60 {
			d.Status = d.Status[:57] + "..."
		}
	}
	if m := dateLine.FindStringSubmatch(head); m != nil {
		d.Date = m[1]
	} else if m := fileDate.FindStringSubmatch(filepath.Base(path)); m != nil {
		d.Date = m[1]
	}
	return d
}

// setDocStatus rewrites the doc's Status line (or adds one under the title) and, with a note,
// appends a dated entry under "## Review notes".
func setDocStatus(text, status, note string, now time.Time) string {
	day := now.Format("2006-01-02")
	line := fmt.Sprintf("**Status:** %s (%s)", status, day)
	head := docHead(text)
	if loc := statusLine.FindStringIndex(head); loc != nil {
		// Keep the doc's own spelling: a YAML front matter key stays one.
		switch old := text[loc[0]:loc[1]]; {
		case strings.HasPrefix(old, "status:"):
			line = fmt.Sprintf("status: %s (%s)", status, day)
		case strings.HasPrefix(old, "Status:"):
			line = fmt.Sprintf("Status: %s (%s)", status, day)
		}
		text = text[:loc[0]] + line + text[loc[1]:]
	} else {
		lines := strings.Split(text, "\n")
		at := 0
		for i, l := range lines {
			if strings.HasPrefix(l, "# ") {
				at = i + 1
				break
			}
		}
		lines = append(lines[:at], append([]string{"", line}, lines[at:]...)...)
		text = strings.Join(lines, "\n")
	}
	if note = strings.TrimSpace(note); note != "" {
		entry := fmt.Sprintf("- %s, %s: %s", day, strings.ToLower(status), strings.ReplaceAll(note, "\n", "\n  "))
		if strings.Contains(text, "\n## Review notes\n") {
			text = strings.TrimRight(text, "\n") + "\n" + entry + "\n"
		} else {
			text = strings.TrimRight(text, "\n") + "\n\n## Review notes\n\n" + entry + "\n"
		}
	}
	return text
}

type docBlock struct {
	Lang string
	Body string
}

// splitDocBlocks takes the doc's chart and html fences out, leaving a pointer in their place.
func splitDocBlocks(text string) (string, []docBlock) {
	var out []string
	var blocks []docBlock
	lines := strings.Split(text, "\n")
	for i := 0; i < len(lines); i++ {
		m := fenceStart.FindStringSubmatch(lines[i])
		if m == nil || (m[2] != "chart" && m[2] != "html") {
			out = append(out, lines[i])
			continue
		}
		fence, lang := m[1], m[2]
		var body []string
		j := i + 1
		for ; j < len(lines) && !strings.HasPrefix(strings.TrimSpace(lines[j]), fence); j++ {
			body = append(body, lines[j])
		}
		blocks = append(blocks, docBlock{Lang: lang, Body: strings.Join(body, "\n")})
		out = append(out, fmt.Sprintf("*[%s %d, shown beside this doc]*", lang, len(blocks)))
		i = j
	}
	return strings.Join(out, "\n"), blocks
}

func findDocs(dirs []string) ([]docInfo, error) {
	if len(dirs) == 0 {
		for _, d := range []string{"docs/plans", "docs"} {
			if st, err := os.Stat(d); err == nil && st.IsDir() {
				dirs = []string{d}
				break
			}
		}
		if len(dirs) == 0 {
			dirs = []string{"."}
		}
	}
	var docs []docInfo
	for _, dir := range dirs {
		err := filepath.WalkDir(dir, func(p string, e os.DirEntry, err error) error {
			if err != nil {
				return nil
			}
			if e.IsDir() && p != dir && (strings.HasPrefix(e.Name(), ".") || e.Name() == "node_modules") {
				return filepath.SkipDir
			}
			if e.IsDir() || !strings.EqualFold(filepath.Ext(p), ".md") || len(docs) >= maxIndexDocs {
				return nil
			}
			b, err := os.ReadFile(p)
			if err != nil {
				return nil
			}
			docs = append(docs, parseDoc(p, string(b)))
			return nil
		})
		if err != nil {
			return nil, err
		}
	}
	sort.SliceStable(docs, func(i, j int) bool {
		if docs[i].Date != docs[j].Date {
			return docs[i].Date > docs[j].Date
		}
		return docs[i].Path < docs[j].Path
	})
	return docs, nil
}

func cmdDocs(args []string) {
	if len(args) > 0 && (args[0] == "--help" || args[0] == "-h" || args[0] == "help") {
		fmt.Fprintln(os.Stderr, docsUsage)
		return
	}
	host, rest := takeHostFlag(args)
	asJSON := hasFlag(rest, "--json")
	rest = dropFlag(rest, "--json")
	sub := "browse"
	if len(rest) > 0 && (rest[0] == "list" || rest[0] == "view" || rest[0] == "review" || rest[0] == "browse") {
		sub, rest = rest[0], rest[1:]
	}
	if sub == "list" {
		os.Exit(docsList(rest, asJSON, os.Stdout, os.Stderr))
	}
	c, err := connectForOp(host)
	if err != nil {
		fatal(err.Error())
	}
	defer c.Close()
	f := followReplace(c, func() (*Client, error) { return connectForOp(host) })
	defer f.Close()
	d := &docsApp{c: f, out: os.Stdout, errOut: os.Stderr, now: time.Now,
		readFile: os.ReadFile, writeFile: func(p string, b []byte) error { return os.WriteFile(p, b, 0o644) }}
	os.Exit(d.run(sub, rest))
}

func docsList(dirs []string, asJSON bool, out, errOut io.Writer) int {
	docs, err := findDocs(dirs)
	if err != nil {
		fmt.Fprintf(errOut, "bctl: %v\n", err)
		return 1
	}
	if asJSON {
		b, _ := json.Marshal(map[string]any{"docs": docs})
		fmt.Fprintln(out, string(b))
		return 0
	}
	for _, d := range docs {
		fmt.Fprintf(out, "%-10s  %-22s  %s  (%s)\n", d.Date, d.Status, d.Title, d.Path)
	}
	return 0
}

type docsApp struct {
	c         caller
	out       io.Writer
	errOut    io.Writer
	now       func() time.Time
	readFile  func(string) ([]byte, error)
	writeFile func(string, []byte) error
	self      string
	posted    []string
}

func (d *docsApp) fail(format string, a ...any) int {
	fmt.Fprintf(d.errOut, "bctl: "+format+"\n", a...)
	return 1
}

func (d *docsApp) post(params map[string]any) error {
	params["as"] = d.self
	params["carrier"] = "rpc"
	if _, err := d.c.Call("surface.post", params); err != nil {
		return errors.New(msgRefusalText(err))
	}
	id, _ := params["id"].(string)
	for _, p := range d.posted {
		if p == id {
			return nil
		}
	}
	d.posted = append(d.posted, id)
	return nil
}

func (d *docsApp) closeAll() {
	for _, id := range d.posted {
		_, _ = d.c.Call("surface.close", map[string]any{"as": d.self, "id": id})
	}
	d.posted = nil
}

func (d *docsApp) run(sub string, args []string) int {
	// The surfaces are the calling terminal's, which the daemon knows from its token; --as is only a
	// claim it checks, and a caller outside every terminal is refused by the daemon on the first post.
	d.self, args = takeStringFlag(args, "--as")
	var err error
	switch sub {
	case "view":
		if len(args) != 1 {
			return d.fail("usage: bctl docs view <file>")
		}
		defer d.closeAll()
		if err := d.show(args[0], "doc", nil); err != nil {
			return d.fail("%v", err)
		}
		for {
			ev, err := d.wait("doc", 600)
			if err != nil {
				return d.fail("%v", err)
			}
			if ev != nil && ev.Type == "dismissed" {
				return 0
			}
		}
	case "review":
		wait, rest := takeStringFlag(args, "--wait")
		noWrite := hasFlag(rest, "--no-write")
		rest = dropFlag(rest, "--no-write")
		if len(rest) != 1 {
			return d.fail("usage: bctl docs review <file> [--wait s] [--no-write]")
		}
		secs := 600.0
		if wait != "" {
			if secs, err = strconv.ParseFloat(wait, 64); err != nil || secs <= 0 || secs > 600 {
				return d.fail("--wait must be 1-600 seconds")
			}
		}
		defer d.closeAll()
		return d.review(rest[0], secs, !noWrite)
	default:
		return d.browse(args)
	}
}

type surfaceEvent struct {
	SurfaceID string          `json:"surfaceId"`
	Type      string          `json:"type"`
	ActionID  *string         `json:"actionId"`
	Values    json.RawMessage `json:"values"`
}

// wait returns the next event for id (all of this process's surfaces when id is ""), or nil on timeout.
func (d *docsApp) wait(id string, secs float64) (*surfaceEvent, error) {
	params := map[string]any{"as": d.self, "waitMs": int(secs * 1000)}
	if id != "" {
		params["surfaceId"] = id
	}
	got, err := waitSurfaceEvents(d.c, params)
	if err != nil {
		return nil, err
	}
	var reply struct {
		Events []surfaceEvent `json:"events"`
	}
	if err := json.Unmarshal(got.raw, &reply); err != nil {
		return nil, err
	}
	got.ackAll()
	if len(reply.Events) == 0 {
		return nil, nil
	}
	return &reply.Events[0], nil
}

// show posts the doc (and its blocks) under id, with the given actions and an optional form.
func (d *docsApp) show(path, id string, actions []any, fields ...any) error {
	b, err := d.readFile(path)
	if err != nil {
		return err
	}
	info := parseDoc(path, string(b))
	body, blocks := splitDocBlocks(string(b))
	if len(body) > maxDocBytes {
		body = body[:maxDocBytes] + fmt.Sprintf("\n\n*Truncated: the doc is %d KiB; open %s for the rest.*", len(b)/1024, path)
	}
	title := info.Title
	if info.Status != "" {
		title += " — " + info.Status
	}
	data := map[string]any{"markdown": body}
	kind := "markdown"
	if len(fields) > 0 {
		kind = "form"
		data["fields"] = fields
	}
	if actions == nil {
		actions = []any{}
	}
	if err := d.post(map[string]any{"id": id, "kind": kind, "title": title, "placement": "panel", "data": data, "actions": actions}); err != nil {
		return err
	}
	for i, blk := range blocks {
		bid := fmt.Sprintf("%s-%s-%d", id, blk.Lang, i+1)
		var p map[string]any
		if blk.Lang == "chart" {
			var chart map[string]any
			if err := json.Unmarshal([]byte(blk.Body), &chart); err != nil {
				p = map[string]any{"id": bid, "kind": "markdown", "title": fmt.Sprintf("chart %d", i+1),
					"data": map[string]any{"markdown": "This chart block is not valid JSON: " + err.Error()}}
			} else {
				p = map[string]any{"id": bid, "kind": "chart", "title": fmt.Sprintf("chart %d", i+1), "data": chart}
			}
		} else {
			p = map[string]any{"id": bid, "kind": "frame", "title": fmt.Sprintf("html %d", i+1), "data": map[string]any{"html": blk.Body}}
		}
		if err := d.post(p); err != nil {
			fmt.Fprintf(d.errOut, "bctl: %s: %v\n", bid, err)
		}
	}
	return nil
}

var reviewActions = []any{
	map[string]any{"id": "approve", "label": "Approve", "key": "a", "style": "primary"},
	map[string]any{"id": "changes", "label": "Request changes", "key": "r"},
}

func (d *docsApp) review(path string, secs float64, write bool) int {
	id := "review"
	old, err := d.wait(id, 0)
	if err != nil {
		return d.fail("%v", err)
	}
	if old != nil && old.ActionID != nil {
		fmt.Fprintf(d.errOut, "bctl: an earlier review was answered %q and nobody had read it\n", *old.ActionID)
	}
	if err := d.show(path, id, reviewActions, map[string]any{"name": "comment", "label": "Comment", "type": "textarea"}); err != nil {
		return d.fail("%v", err)
	}
	ev, err := d.wait(id, secs)
	if err != nil {
		return d.fail("%v", err)
	}
	if ev == nil {
		fmt.Fprintln(d.out, "timeout")
		return exitTimedOut
	}
	if ev.Type == "dismissed" || ev.ActionID == nil {
		fmt.Fprintln(d.out, "dismissed")
		return exitDismissed
	}
	var v struct {
		Comment string `json:"comment"`
	}
	_ = json.Unmarshal(ev.Values, &v)
	status, verdict, code := "Approved", "approved", 0
	if *ev.ActionID != "approve" {
		status, verdict, code = "Changes requested", "changes-requested", exitChangesRequested
	}
	fmt.Fprintln(d.out, verdict)
	if v.Comment != "" {
		fmt.Fprintln(d.out, v.Comment)
	}
	if write {
		b, err := d.readFile(path)
		if err != nil {
			return d.fail("%v", err)
		}
		if err := d.writeFile(path, []byte(setDocStatus(string(b), status, v.Comment, d.now()))); err != nil {
			return d.fail("%v", err)
		}
	}
	return code
}

// browse: an index table, and a picker that views or reviews the chosen doc, until dismissed.
func (d *docsApp) browse(dirs []string) int {
	defer d.closeAll()
	for {
		docs, err := findDocs(dirs)
		if err != nil {
			return d.fail("%v", err)
		}
		if len(docs) == 0 {
			return d.fail("no .md files under %v", dirs)
		}
		rows := make([]any, 0, len(docs))
		options := make([]string, 0, len(docs))
		for _, doc := range docs {
			rows = append(rows, map[string]any{"date": doc.Date, "status": doc.Status, "title": doc.Title, "path": doc.Path})
			options = append(options, doc.Path)
		}
		if err := d.post(map[string]any{"id": "docs", "kind": "form", "title": fmt.Sprintf("Docs (%d)", len(docs)),
			"data": map[string]any{
				"markdown": "Pick a doc, then **View** it or ask for a **Review**. Dismiss this to quit.",
				"fields":   []any{map[string]any{"name": "path", "label": "Doc", "type": "select", "options": options, "value": options[0]}},
			},
			"actions": []any{
				map[string]any{"id": "view", "label": "View", "key": "v", "style": "primary"},
				map[string]any{"id": "review", "label": "Review", "key": "r"},
			}}); err != nil {
			return d.fail("%v", err)
		}
		if err := d.post(map[string]any{"id": "docs-index", "kind": "table", "title": "Index",
			"data": map[string]any{"columns": []any{
				map[string]any{"key": "date", "label": "Date"}, map[string]any{"key": "status", "label": "Status"},
				map[string]any{"key": "title", "label": "Title"}, map[string]any{"key": "path", "label": "Path"},
			}, "rows": rows}}); err != nil {
			return d.fail("%v", err)
		}

		ev, err := d.wait("", 600)
		if err != nil {
			return d.fail("%v", err)
		}
		if ev == nil {
			continue
		}
		if ev.SurfaceID == "docs" && ev.Type == "dismissed" {
			return 0
		}
		if ev.SurfaceID != "docs" || ev.ActionID == nil {
			continue // a doc view dismissed, or a press on a block
		}
		var v struct {
			Path string `json:"path"`
		}
		_ = json.Unmarshal(ev.Values, &v)
		if !containsDoc(docs, v.Path) {
			continue
		}
		switch *ev.ActionID {
		case "view":
			if err := d.show(v.Path, "doc", nil); err != nil {
				fmt.Fprintf(d.errOut, "bctl: %v\n", err)
			}
		case "review":
			d.review(v.Path, 600, true)
			_, _ = d.c.Call("surface.close", map[string]any{"as": d.self, "id": "review"})
		}
	}
}

func containsDoc(docs []docInfo, path string) bool {
	for _, d := range docs {
		if d.Path == path {
			return true
		}
	}
	return false
}
