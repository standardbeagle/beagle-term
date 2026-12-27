package main

import (
	"encoding/json"
	"errors"
	"fmt"
	"io"
	"net/url"
	"os"
	"regexp"
	"strconv"
	"strings"
	"text/tabwriter"
	"time"
	"unicode/utf8"
)

// bctl notice …: the project's notice queue. An agent posts what must not be lost in its
// terminal's scrollback — a status, a direct answer, "your action needed" — and the window lists it
// per project. The poster is the terminal the daemon knows from BEAGLE_PROCESS_TOKEN (callerToken).

const noticeUsage = `bctl notice — post status updates, answers and "action needed" to the project's notice queue

  bctl notice post [--project <ref>] [--kind update|answer|action] [--severity info|warning|error]
                        [--category tool.kind] [--key k] [--title T] [--summary S]
                        [--scope project|host] [--demand ambient|outcome|decide|blocked] [--owner NAME]
                        [--terminal <%N|id|name>]
                        [--body <markdown> | --file <path|-> | --html-file <page.html>]
                        [--action id=label:effect]... [--json]
                        [--option id=label[:detail]]... [--recommend id]... [--multiple] [--no-free-text] [--ask]
                        [--want-file any|KIND]...
                        [--errand URL [--until TIME]]
                                    Post a notice; prints its id. The same --key replaces the earlier notice
                                    in place instead of stacking. --file - reads markdown from stdin; --html-file
                                    (or --html) posts a whole HTML page with its pictures, up to 16 MB, shown
                                    in the notice, with the question's options beside it. --summary is a one-line
                                    TL;DR (200 characters) the rail and inbox show instead of the body.
                                    --option makes it a question the user answers in the window (up to 8;
                                    --recommend marks yours, --multiple lets them pick several). It ends with
                                    a box for their own words, sent with an option or alone (--no-free-text:
                                    options only); --ask alone asks for their own words.
                                    --want-file asks for a file: any, or the kinds you can use (.pdf, image/*,
                                    application/pdf), once for each. Prefer an extension: a computer
                                    can call a type by another name. "notice wait" gives its path on stderr.
                                    A question is kind action. Read the answer with "notice wait".
                                    --scope host files it under the host (its server, its disk), not a
                                    project. --demand says what it asks of the user: ambient (only in
                                    the queue), outcome (To review), decide (the choice is theirs: Needs
                                    you, until they answer it or put it away), blocked (something is
                                    stuck, an agent's to pick up: To review, unless it also asks a
                                    question). Without it, one that asks a question is under Needs you,
                                    and anything else under To review.
                                    --terminal names the terminal it is about when that is not this one:
                                    "Go to terminal" goes there. One that does not run is an error.
                                    --errand is for what only the user can do at another place while you wait: a
                                    release to approve, a sign-in, a permission. It stands above everything in
                                    the window and on the phone, with one button to URL (https), until it is
                                    done: a GitHub run's approval is looked up, anything else the user says is
                                    done, or you withdraw it. --until (RFC 3339, or 90m) is when it is too late.
                                    --owner is for a program that runs again as a new process (a timer): a
                                    later run with the same --owner may replace or withdraw the notice. The
                                    name proves nothing; its secret does, kept in this user's state folder.
  bctl notice list [--project <ref>] [--all] [--unread] [--closed] [--limit N] [--json]
                                    This project's notices (--all: every project on this host).
                                    --closed: the questions that have ended instead, and how: answered,
                                    dismissed, withdrawn, or poster-gone (the terminal that asked ended)
  bctl notice withdraw (--id ID | --key K) [--project <ref> | --scope project|host]
                        [--owner NAME] [--if-any]
                                    Take back notices you posted, or an earlier run did with --owner. --key looks in this project and the
                                    host's queue; --project or --scope narrows it to one of them. Exit 0
                                    when something was withdrawn, 3 when nothing was, with why on stderr
                                    (--json: "reason", one of none, not-yours, already-closed, surface).
                                    --if-any: exit 0 either way
  bctl notice wait <id> [--timeout 10m] [--free-text]
                                    Wait for the user to answer the notice or press one of its actions. Prints
                                    the action id for a press ("done" for an errand that was done); for an answer, the chosen option ids (comma
                                    separated). Words sent alone come after an empty first line; words beside
                                    an option go to stderr, so a script can compare the ids, or with
                                    --free-text on the lines after them. --json prints the whole reply.
                                    Exit 0 answered, 124 timed out, 3 when it ended without an answer to
                                    you (dismissed, withdrawn, replaced under its key, answered to another
                                    terminal, or an errand that failed or ran out): stop waiting. Why is on stderr.
  bctl notice takeover <question-id>
                                    You go on with the work of an agent that ended: the user is asked, on a
                                    card that names you both, whether you get its open questions, the answers
                                    it has not read and its messages. Any one of its questions names it
                                    (notice list). Nothing is yours before they say yes; a message in your
                                    mailbox says how it ended. Exit 0 when the user was asked

--action is id=label:effect, split at the first "=" and then at the first ":" after it, so a label
cannot contain ":" and an effect may. Effects: event (the default when ":effect" is left out; the press
comes back to you through "notice wait"), open-panel:<id>, open-file:<path>[:<line>],
open-terminal:<%N|id|name>, command:<command line>.
The project is the one your working directory is in unless --project names one (key, name or path).
Every command takes --host.`

// Bounds the daemon enforces; checked here so an obvious mistake fails before anything is sent.
const (
	noticeMaxTitle    = 200
	noticeMaxSummary  = 200
	noticeMaxBody     = 64 * 1024
	noticeMaxHTML     = maxPageBytes
	noticeMaxCategory = 64
	noticeMaxKey      = 128
	noticeMaxActions  = 8
	noticeMaxActionID = 64
	noticeMaxLabel    = 80
	noticeMaxWait     = 10 * time.Minute
	noticeMaxListed   = 500
	noticeMaxOptions  = 8
	noticeMaxDetail   = 300
	// noticeMaxPreview bounds one option's preview (HTML or markdown); the daemon holds the same bound.
	noticeMaxPreview = 16 * 1024
)

// noticeExitEnded is "notice wait"'s exit code when there is nothing more to wait for.
const noticeExitEnded = 3

// noticeEndReasons are the refusals of notice.waitAction that say the notice ended without an answer to the one who waits.
var noticeEndReasons = []string{"dismissed", "withdrawn", "replaced", "over-cap", "poster-gone", "expired", "answered", "pressed", "done", "failed", "ran-out"}

var (
	noticeKinds       = []string{"update", "answer", "action"}
	noticeSeverities  = []string{"info", "warning", "error"}
	noticeActionIDRe  = regexp.MustCompile(`^[A-Za-z0-9_.-]+$`)
	noticeCategoryRe  = regexp.MustCompile(`^[a-z0-9_-]+(\.[a-z0-9_-]+)*$`)
	noticeEffectHeads = []string{"open-panel:", "open-file:", "open-terminal:", "command:"}
)

// noticeAction is one button on a notice.
type noticeAction struct {
	ID     string `json:"id"`
	Label  string `json:"label"`
	Effect string `json:"effect"`
}

// noticeOption is one choice a question offers.
type noticeOption struct {
	ID     string `json:"id"`
	Label  string `json:"label"`
	Detail string `json:"detail,omitempty"`
	// Preview is static HTML drawn inside the option's card (a mockup, a diagram); the window sanitizes and
	// frames it. PreviewMarkdown is the same as markdown (code, a sample).
	Preview         string `json:"preview,omitempty"`
	PreviewMarkdown string `json:"previewMarkdown,omitempty"`
}

// hasPreviews: some option carries a preview, which only a post can show (not a protocol round).
func (q *noticeQuestion) hasPreviews() bool {
	for _, o := range q.Options {
		if o.Preview != "" || o.PreviewMarkdown != "" {
			return true
		}
	}
	return false
}

// noticeQuestion makes a notice ask: options to choose from and/or the user's own words. The daemon
// delivers the answer to the poster (notice wait, or a surface event under the post's thread).
type noticeQuestion struct {
	Options     []noticeOption `json:"options,omitempty"`
	Recommended []string       `json:"recommended,omitempty"`
	Multiple    bool           `json:"multiple,omitempty"`
	FreeText    *bool          `json:"freeText,omitempty"`
	// Files: it asks for files, of these kinds (empty: any). nil: it asks for none; the user can attach some all the same.
	Files *[]string `json:"files,omitempty"`
}

const (
	noticeMaxFileKinds = 16
	noticeFilesTooOld  = "this session server is too old to ask for a file, so the user is not told that you want one"
)

var noticeFileKindRe = regexp.MustCompile(`^(?i)(\.[a-z0-9]{1,16}|[a-z]{1,32}/(\*|[a-z0-9][a-z0-9.+-]{0,99}))$`)

// noticeFileKinds makes the kinds of a question from what an agent wrote; "any" is every kind.
func noticeFileKinds(kinds []string) (*[]string, error) {
	out := []string{}
	for _, k := range kinds {
		if k == "any" && len(kinds) == 1 {
			break
		}
		if !noticeFileKindRe.MatchString(k) {
			return nil, fmt.Errorf("a kind of file %q: any alone, or kinds like .pdf, image/* or application/pdf", k)
		}
		out = append(out, k)
	}
	if len(out) > noticeMaxFileKinds {
		return nil, fmt.Errorf("%d kinds of file; at most %d", len(out), noticeMaxFileKinds)
	}
	return &out, nil
}

// noticeFilesKept: the daemon took the request for a file; an older one ignores it.
func noticeFilesKept(reply json.RawMessage) bool {
	var r struct {
		Notice struct {
			Question struct {
				Files *[]string `json:"files"`
			} `json:"question"`
		} `json:"notice"`
	}
	return json.Unmarshal(reply, &r) == nil && r.Notice.Question.Files != nil
}

// noticePost is everything a post carries before it becomes params; the CLI and the MCP tool fill it.
type noticePost struct {
	Project, Kind, Severity, Category, Key, Title, Summary, Body, HTML string
	// Scope: "host" files the notice in the host's own queue (a server, a disk), not a project's.
	// Demand: what it asks of the user - ambient | outcome | decide | blocked (default: from what it says).
	Scope, Demand string
	// Terminal: the terminal it is about, when that is not the poster's (%N, process id or name). The daemon checks it.
	Terminal string
	// Owner: the name a later run proves this notice is its own by (notice_owner.go).
	Owner    string
	Actions  []noticeAction
	Question *noticeQuestion
	Errand   *noticeErrand
}

// noticeErrand is something only the user can do, at URL, while others wait for it.
type noticeErrand struct {
	URL   string `json:"url"`
	Until string `json:"until,omitempty"`
}

const noticeMaxErrandURL = 2048

const noticeErrandTooOld = "this session server is too old for an errand: it is an ordinary notice, and stays only until the user reads it"

// parseErrandUntil reads an RFC 3339 time, or a duration from now.
func parseErrandUntil(v string, now time.Time) (string, error) {
	t, err := time.Parse(time.RFC3339, v)
	if err != nil {
		d, err2 := time.ParseDuration(v)
		if err2 != nil {
			return "", fmt.Errorf("until %q: a time like 2026-12-26T17:00:00Z, or a duration like 90m", v)
		}
		t = now.Add(d)
	}
	if !t.After(now) {
		return "", fmt.Errorf("until %q is not ahead", v)
	}
	return t.UTC().Format(time.RFC3339), nil
}

func (p noticePost) validateErrand() error {
	u, err := url.Parse(p.Errand.URL)
	if err != nil || u.Scheme != "https" || u.Host == "" || u.User != nil || len(p.Errand.URL) > noticeMaxErrandURL {
		return errors.New("an errand names the https address where the user does it")
	}
	if p.Title == "" {
		return errors.New("an errand needs a title: what the user has to do")
	}
	if p.Question != nil || len(p.Actions) > 0 {
		return errors.New("an errand has one button, which goes to its place: no question and no actions")
	}
	if (p.Kind != "" && p.Kind != "action") || (p.Demand != "" && p.Demand != "blocked") {
		return errors.New("an errand is kind action, demand blocked")
	}
	return nil
}

// noticeErrandKept: the daemon took the errand; an older one ignores it.
func noticeErrandKept(reply json.RawMessage) bool {
	var r struct {
		Notice struct {
			Errand *json.RawMessage `json:"errand"`
		} `json:"notice"`
	}
	return json.Unmarshal(reply, &r) == nil && r.Notice.Errand != nil
}

// printNoticeAnswer prints an answer for a script: the chosen ids on the first line, empty when none. Every question takes
// the user's own words, also one whose script only compares the ids, so words beside an option go to stderr unless asked for.
func printNoticeAnswer(out, errOut io.Writer, choices []string, text *string, wantsWords bool) {
	fmt.Fprintln(out, strings.Join(choices, ","))
	switch {
	case text == nil || *text == "":
	case wantsWords || len(choices) == 0:
		fmt.Fprintln(out, *text)
	default:
		fmt.Fprintf(errOut, "their own words: %s\n", *text)
	}
}

// parseNoticeOption reads id=label[:detail]: split at the first "=", then at the first ":" after it.
func parseNoticeOption(s string) (noticeOption, error) {
	id, rest, ok := strings.Cut(s, "=")
	if !ok {
		return noticeOption{}, fmt.Errorf("--option %q: want id=label[:detail]", s)
	}
	label, detail, _ := strings.Cut(rest, ":")
	return noticeOption{ID: id, Label: label, Detail: strings.TrimSpace(detail)}, nil
}

func (q *noticeQuestion) validate() error {
	if len(q.Options) > noticeMaxOptions {
		return fmt.Errorf("%d options; at most %d", len(q.Options), noticeMaxOptions)
	}
	seen := map[string]bool{}
	for _, o := range q.Options {
		if o.ID == "" || len(o.ID) > noticeMaxActionID || !noticeActionIDRe.MatchString(o.ID) {
			return fmt.Errorf("option id %q: 1-%d of A-Z a-z 0-9 _ . -", o.ID, noticeMaxActionID)
		}
		if strings.TrimSpace(o.Label) == "" || utf8.RuneCountInString(o.Label) > noticeMaxLabel {
			return fmt.Errorf("option %q: label must be 1-%d characters", o.ID, noticeMaxLabel)
		}
		if utf8.RuneCountInString(o.Detail) > noticeMaxDetail {
			return fmt.Errorf("option %q: detail is at most %d characters", o.ID, noticeMaxDetail)
		}
		if utf8.RuneCountInString(o.Preview) > noticeMaxPreview || utf8.RuneCountInString(o.PreviewMarkdown) > noticeMaxPreview {
			return fmt.Errorf("option %q: a preview is at most %d characters", o.ID, noticeMaxPreview)
		}
		if seen[o.ID] {
			return fmt.Errorf("option id %q is used twice", o.ID)
		}
		seen[o.ID] = true
	}
	for _, r := range q.Recommended {
		if !seen[r] {
			return fmt.Errorf("recommended %q is not one of the options", r)
		}
	}
	if len(q.Recommended) > 1 && !q.Multiple {
		return errors.New("recommend one option unless --multiple")
	}
	if q.Multiple && len(q.Options) < 2 {
		return errors.New("--multiple needs at least two options")
	}
	if len(q.Options) == 0 && q.FreeText != nil && !*q.FreeText && q.Files == nil {
		return errors.New("a question needs options, free text or a file")
	}
	return nil
}

func oneOf(v string, allowed []string) bool {
	for _, a := range allowed {
		if v == a {
			return true
		}
	}
	return false
}

// parseNoticeAction reads id=label[:effect]: split at the first "=", then at the first ":" after it.
func parseNoticeAction(s string) (noticeAction, error) {
	id, rest, ok := strings.Cut(s, "=")
	if !ok {
		return noticeAction{}, fmt.Errorf("--action %q: want id=label:effect", s)
	}
	label, effect, hasEffect := strings.Cut(rest, ":")
	if !hasEffect {
		effect = "event"
	}
	a := noticeAction{ID: id, Label: label, Effect: effect}
	return a, validateNoticeAction(a)
}

func validateNoticeAction(a noticeAction) error {
	if a.ID == "" || len(a.ID) > noticeMaxActionID || !noticeActionIDRe.MatchString(a.ID) {
		return fmt.Errorf("action id %q: 1-%d of A-Z a-z 0-9 _ . -", a.ID, noticeMaxActionID)
	}
	if strings.TrimSpace(a.Label) == "" || utf8.RuneCountInString(a.Label) > noticeMaxLabel {
		return fmt.Errorf("action %q: label must be 1-%d characters", a.ID, noticeMaxLabel)
	}
	if a.Effect == "event" {
		return nil
	}
	for _, head := range noticeEffectHeads {
		if v, ok := strings.CutPrefix(a.Effect, head); ok {
			if strings.TrimSpace(v) == "" {
				return fmt.Errorf("action %q: effect %q names nothing", a.ID, a.Effect)
			}
			return nil
		}
	}
	return fmt.Errorf("action %q: effect %q must be event, open-panel:<id>, open-file:<path>[:<line>], open-terminal:<%%N|id|name> or command:<command line>", a.ID, a.Effect)
}

// params validates the post and builds notice.post's params. cwd is always sent: the daemon finds the
// default project from it.
func (p noticePost) params(cwd string) (map[string]any, error) {
	if p.Kind != "" && !oneOf(p.Kind, noticeKinds) {
		return nil, fmt.Errorf("kind %q: one of update, answer, action", p.Kind)
	}
	if p.Severity != "" && !oneOf(p.Severity, noticeSeverities) {
		return nil, fmt.Errorf("severity %q: one of info, warning, error", p.Severity)
	}
	if p.Category != "" && (len(p.Category) > noticeMaxCategory || !noticeCategoryRe.MatchString(p.Category)) {
		return nil, fmt.Errorf("category %q: lowercase <tool>.<kind>, at most %d characters", p.Category, noticeMaxCategory)
	}
	if len(p.Key) > noticeMaxKey {
		return nil, fmt.Errorf("key is %d characters; at most %d", len(p.Key), noticeMaxKey)
	}
	if utf8.RuneCountInString(p.Title) > noticeMaxTitle {
		return nil, fmt.Errorf("title is %d characters; at most %d", utf8.RuneCountInString(p.Title), noticeMaxTitle)
	}
	if utf8.RuneCountInString(p.Summary) > noticeMaxSummary {
		return nil, fmt.Errorf("summary is %d characters; at most %d", utf8.RuneCountInString(p.Summary), noticeMaxSummary)
	}
	if strings.ContainsAny(p.Summary, "\r\n") {
		return nil, errors.New("summary is one line")
	}
	if p.Body != "" && p.HTML != "" {
		return nil, errors.New("give a markdown body or an HTML page, not both")
	}
	if len(p.Body) > noticeMaxBody {
		return nil, fmt.Errorf("body is %d bytes; at most %d (post a report page with --html-file instead)", len(p.Body), noticeMaxBody)
	}
	if len(p.HTML) > noticeMaxHTML {
		return nil, fmt.Errorf("the page is %s; the panel takes up to %s, pictures included", sizeText(len(p.HTML)), sizeText(noticeMaxHTML))
	}
	if p.Title == "" && p.Body == "" && p.HTML == "" {
		return nil, errors.New("a notice needs a title, a body or an HTML page")
	}
	if p.Scope != "" && p.Scope != "project" && p.Scope != "host" {
		return nil, errors.New("scope is project or host")
	}
	if p.Scope == "host" && p.Project != "" {
		return nil, errors.New("a host notice names no project")
	}
	switch p.Demand {
	case "", "ambient", "outcome", "decide", "blocked":
	default:
		return nil, errors.New("demand is ambient, outcome, decide or blocked")
	}
	if len(p.Actions) > noticeMaxActions {
		return nil, fmt.Errorf("%d actions; at most %d", len(p.Actions), noticeMaxActions)
	}
	seen := map[string]bool{}
	for _, a := range p.Actions {
		if err := validateNoticeAction(a); err != nil {
			return nil, err
		}
		if seen[a.ID] {
			return nil, fmt.Errorf("action id %q is used twice", a.ID)
		}
		seen[a.ID] = true
	}
	if p.Question != nil {
		if err := p.Question.validate(); err != nil {
			return nil, err
		}
		if p.Kind != "" && p.Kind != "action" {
			return nil, errors.New("a question is kind action")
		}
		p.Kind = "action"
	}
	if p.Errand != nil {
		if err := p.validateErrand(); err != nil {
			return nil, err
		}
		p.Kind, p.Demand = "action", "blocked"
		// Where the bar is not drawn (an older window), the address is still there to press.
		if p.Body == "" && p.HTML == "" {
			p.Body = "<" + p.Errand.URL + ">"
		}
	}
	params := map[string]any{"cwd": cwd}
	if p.Errand != nil {
		params["errand"] = p.Errand
	}
	if p.Question != nil {
		params["question"] = p.Question
	}
	for k, v := range map[string]string{"project": p.Project, "kind": p.Kind, "severity": p.Severity,
		"category": p.Category, "key": p.Key, "title": p.Title, "summary": p.Summary, "body": p.Body, "html": p.HTML,
		"scope": p.Scope, "demand": p.Demand, "terminal": p.Terminal} {
		if v != "" {
			params[k] = v
		}
	}
	if len(p.Actions) > 0 {
		params["actions"] = p.Actions
	}
	return params, nil
}

// noticeRefusalText words a refusal of notice.*: data.reason, and the candidates of an ambiguous project.
// noticeRefusalReason is the reason a refused call gives, or "".
func noticeRefusalReason(err error) string {
	var d struct {
		Reason string `json:"reason"`
	}
	if rpc := (*RPCError)(nil); errors.As(err, &rpc) {
		_ = json.Unmarshal(rpc.Data, &d)
	}
	return d.Reason
}

func noticeRefusalText(err error) string {
	var rpc *RPCError
	if !errors.As(err, &rpc) {
		return err.Error()
	}
	var d struct {
		Reason     string `json:"reason"`
		Candidates []struct {
			Key  string `json:"key"`
			Name string `json:"name"`
		} `json:"candidates"`
	}
	_ = json.Unmarshal(rpc.Data, &d)
	msg := rpc.Message
	switch d.Reason {
	case "no-identity":
		msg += " (only a terminal BeagleTerm started can post: BEAGLE_PROCESS_TOKEN is not set or not this host's)"
	case "no-project":
		msg += " (name one with --project)"
	}
	if len(d.Candidates) > 0 {
		var c []string
		for _, x := range d.Candidates {
			c = append(c, fmt.Sprintf("%s (%s)", x.Name, x.Key))
		}
		msg += ": " + strings.Join(c, ", ")
	}
	// A server from before files were asked for refuses a question that only a file answers.
	if msg == "A question needs options, or freeText" {
		msg += " (" + noticeFilesTooOld + "; ask with free text)"
	}
	return msg
}

// noticeWire is the part of a notice the list prints.
type noticeWire struct {
	ID          string `json:"id"`
	ProjectName string `json:"projectName"`
	ProjectKey  string `json:"projectKey"`
	Kind        string `json:"kind"`
	Severity    string `json:"severity"`
	Title       string `json:"title"`
	Body        string `json:"body"`
	HTML        string `json:"html"`
	From        struct {
		ProcessID string `json:"processId"`
		Name      string `json:"name"`
		Agent     string `json:"agent"`
	} `json:"from"`
	CreatedAt string `json:"createdAt"`
	UpdatedAt string `json:"updatedAt"`
	ReadAt    string `json:"readAt"`
	// Ended is how a closed question ended (notice.list {closed}); empty for any other notice.
	Ended string `json:"ended"`
}

func (n noticeWire) headline(now time.Time) string {
	t := n.Title
	if t == "" {
		t = n.Body
		if n.HTML != "" {
			t = "(HTML page)"
		}
	}
	t = strings.Join(strings.Fields(localTimes(t, now)), " ")
	if utf8.RuneCountInString(t) > 60 {
		t = string([]rune(t)[:59]) + "…"
	}
	return t
}

func noticeWhen(stamp string, now time.Time) string {
	t, err := time.Parse(time.RFC3339Nano, stamp)
	if err != nil {
		return stamp
	}
	d := now.Sub(t)
	switch {
	case d < time.Minute:
		return "now"
	case d < time.Hour:
		return fmt.Sprintf("%dm ago", int(d.Minutes()))
	case d < 24*time.Hour:
		return fmt.Sprintf("%dh ago", int(d.Hours()))
	}
	return userFormats().day(t)
}

func printNoticeTable(out io.Writer, notices []noticeWire, now time.Time) {
	w := tabwriter.NewWriter(out, 0, 0, 2, ' ', 0)
	fmt.Fprintln(w, "WHEN\tKIND\tPROJECT\tTITLE\tFROM\tREAD\tID")
	for _, n := range notices {
		when := n.UpdatedAt
		if when == "" {
			when = n.CreatedAt
		}
		kind := n.Kind
		if n.Severity != "" && n.Severity != "info" {
			kind += "/" + n.Severity
		}
		from := n.From.Name
		if from == "" {
			from = n.From.Agent
		}
		if from == "" {
			from = n.From.ProcessID
		}
		read := "unread"
		if n.ReadAt != "" {
			read = "read"
		}
		if n.Ended != "" {
			read = n.Ended
		}
		project := n.ProjectName
		if project == "" {
			project = n.ProjectKey
		}
		fmt.Fprintf(w, "%s\t%s\t%s\t%s\t%s\t%s\t%s\n", noticeWhen(when, now), kind, project, n.headline(now), from, read, n.ID)
	}
	_ = w.Flush()
}

// parseNoticeTimeout reads 10m, 90s or a bare number of seconds; at most ten minutes.
func parseNoticeTimeout(v string) (time.Duration, error) {
	d, err := time.ParseDuration(v)
	if err != nil {
		secs, err2 := strconv.ParseFloat(v, 64)
		if err2 != nil {
			return 0, fmt.Errorf("--timeout %q: a duration like 10m or 90s", v)
		}
		d = time.Duration(secs * float64(time.Second))
	}
	if d <= 0 || d > noticeMaxWait {
		return 0, fmt.Errorf("--timeout must be more than 0 and at most %s", noticeMaxWait)
	}
	return d, nil
}

func init() {
	declareTargets("notice", map[string]int{"wait": 1, "takeover": 1}, "--id", "--project")
}

func cmdNotice(args []string) {
	if len(args) == 0 || args[0] == "--help" || args[0] == "-h" || args[0] == "help" {
		fmt.Fprintln(os.Stderr, noticeUsage)
		if len(args) == 0 {
			os.Exit(1)
		}
		return
	}
	host, rest := takeHostFlag(args[1:])
	asJSON := hasFlag(rest, "--json")
	rest = dropFlag(rest, "--json")
	c, err := connectForOp(host)
	if err != nil {
		fatal(err.Error())
	}
	defer c.Close()
	env := noticeEnv{stdin: readStdin, readFile: os.ReadFile, getwd: os.Getwd, now: time.Now, getenv: os.Getenv, ownersDir: noticeOwnersDir}
	f := followReplace(c, func() (*Client, error) { return connectForOp(host) })
	defer f.Close()
	os.Exit(runNotice(f, args[0], rest, asJSON, env, os.Stdout, os.Stderr))
}

// noticeEnv is what runNotice reads from outside the connection; the tests replace it.
type noticeEnv struct {
	stdin    func() (string, error)
	readFile func(string) ([]byte, error)
	getwd    func() (string, error)
	now      func() time.Time
	// getenv finds the Program Question endpoint; nil (tests of the daemon path) never uses it.
	getenv func(string) string
	// ownersDir is where owner secrets are kept.
	ownersDir func() string
}

// noticeExitNothing: a withdraw that took nothing back. A script that took a 0 for done left the notice with the user.
const noticeExitNothing = 3

const noticeOwnerTooOld = "hint: this session server is too old for --owner; the notice is posted without one, and only this process can withdraw it"

// namesFlag: name is given, as `name value` or `name=value`, with whatever value.
func namesFlag(args []string, name string) bool {
	for _, a := range args {
		if a == name || strings.HasPrefix(a, name+"=") {
			return true
		}
	}
	return false
}

// notWithdrawnText says why a withdraw took nothing back; an older server names no reason.
func notWithdrawnText(reason string) string {
	switch reason {
	case "none":
		return "nothing withdrawn: there is no such notice (the user may have cleared it)"
	case "not-yours":
		return "nothing withdrawn: another process posted it, and only that one can take it back, or a run with the same --owner"
	case "already-closed":
		return "nothing withdrawn: it is closed already"
	case "surface":
		return "nothing withdrawn: it belongs to a surface; close that instead (bctl surface close)"
	}
	return "nothing withdrawn"
}

func runNotice(c caller, sub string, args []string, asJSON bool, env noticeEnv, out, errOut io.Writer) int {
	fail := func(format string, a ...any) int {
		return failSaid(errOut, "bctl: ", format, a...)
	}
	cwd, _ := env.getwd()
	call := func(method string, params map[string]any) (json.RawMessage, int) {
		raw, err := callWithPage(c, method, params)
		if err != nil {
			return nil, fail("%s", noticeRefusalText(err))
		}
		return raw, 0
	}

	// prove adds the owner's proof to params; without --owner it adds nothing. An empty name (an unset variable in a script)
	// is refused: the notice would be nobody's to take back.
	prove := func(params map[string]any, owner string, named, issue bool) error {
		if !named {
			return nil
		}
		param, old, err := noticeOwnerParam(c, env.ownersDir(), owner, issue)
		if err != nil {
			return err
		}
		if old {
			// The notice matters more than who may take it back.
			fmt.Fprintln(errOut, noticeOwnerTooOld)
		}
		if param != nil {
			params["owner"] = param
		}
		return nil
	}

	switch sub {
	case "post":
		var p noticePost
		p.Project, args = takeStringFlag(args, "--project")
		p.Kind, args = takeStringFlag(args, "--kind")
		p.Severity, args = takeStringFlag(args, "--severity")
		p.Category, args = takeStringFlag(args, "--category")
		p.Scope, args = takeStringFlag(args, "--scope")
		p.Demand, args = takeStringFlag(args, "--demand")
		p.Terminal, args = takeStringFlag(args, "--terminal")
		p.Key, args = takeStringFlag(args, "--key")
		named := namesFlag(args, "--owner")
		p.Owner, args = takeStringFlag(args, "--owner")
		p.Title, args = takeStringFlag(args, "--title")
		p.Summary, args = takeStringFlag(args, "--summary")
		isErrand, hasUntil := namesFlag(args, "--errand"), namesFlag(args, "--until")
		errand, args := takeStringFlag(args, "--errand")
		until, args := takeStringFlag(args, "--until")
		switch {
		case isErrand:
			p.Errand = &noticeErrand{URL: errand}
			if hasUntil {
				at, err := parseErrandUntil(until, env.now())
				if err != nil {
					return fail("notice post: %v", err)
				}
				p.Errand.Until = at
			}
		case hasUntil:
			return fail("notice post: --until goes with --errand")
		}
		bodies, args := takeAllFlag(args, "--body")
		files, args := takeAllFlag(args, "--file")
		htmls, args := takeAllFlag(args, "--html")
		pageFiles, args := takeAllFlag(args, "--html-file")
		htmls = append(htmls, pageFiles...)
		actions, args := takeAllFlag(args, "--action")
		options, args := takeAllFlag(args, "--option")
		recommended, args := takeAllFlag(args, "--recommend")
		wantFiles, args := takeAllFlag(args, "--want-file")
		// --free-text is the default since every question takes the user's own words; still accepted.
		multiple, freeText, ask := hasFlag(args, "--multiple"), hasFlag(args, "--free-text"), hasFlag(args, "--ask")
		noFreeText := hasFlag(args, "--no-free-text")
		args = dropFlag(dropFlag(dropFlag(dropFlag(args, "--multiple"), "--free-text"), "--no-free-text"), "--ask")
		if noFreeText && (freeText || ask) {
			return fail("notice post: --no-free-text does not go with --free-text or --ask")
		}
		if len(options) > 0 || len(recommended) > 0 || multiple || freeText || noFreeText || ask || len(wantFiles) > 0 {
			q := &noticeQuestion{Recommended: recommended, Multiple: multiple}
			if len(wantFiles) > 0 {
				kinds, err := noticeFileKinds(wantFiles)
				if err != nil {
					return fail("notice post: --want-file: %v", err)
				}
				q.Files = kinds
			}
			for _, s := range options {
				o, err := parseNoticeOption(s)
				if err != nil {
					return fail("%v", err)
				}
				q.Options = append(q.Options, o)
			}
			if freeText || ask {
				t := true
				q.FreeText = &t
			}
			if noFreeText {
				f := false
				q.FreeText = &f
			}
			p.Question = q
		}
		if len(args) != 0 {
			return fail("notice post: unexpected %q (bctl notice --help)", strings.Join(args, " "))
		}
		if len(bodies)+len(files)+len(htmls) > 1 {
			return fail("notice post: give one of --body, --file or --html-file")
		}
		switch {
		case len(bodies) == 1:
			p.Body = bodies[0]
		case len(files) == 1:
			if files[0] == "-" {
				s, err := env.stdin()
				if err != nil {
					return fail("reading stdin: %v", err)
				}
				p.Body = s
			} else {
				b, err := readBounded(env.readFile, files[0], noticeMaxBody)
				if err != nil {
					return fail("%v", err)
				}
				p.Body = string(b)
			}
		case len(htmls) == 1:
			html, missing, err := readPage(env.readFile, htmls[0])
			if err != nil {
				return fail("%v", err)
			}
			if note := missingNote(missing); note != "" {
				fmt.Fprintln(errOut, "bctl: "+note)
			}
			p.HTML = html
		}
		for _, s := range actions {
			a, err := parseNoticeAction(s)
			if err != nil {
				return fail("%v", err)
			}
			p.Actions = append(p.Actions, a)
		}
		params, err := p.params(cwd)
		if err != nil {
			return fail("notice post: %v", err)
		}
		// A plain question goes through the open Program Question Protocol where the terminal offers it, so the
		// same command asks in any terminal that implements it; project, severity, category, summary, actions and
		// HTML are BeagleTerm's own and keep the daemon's notice.post.
		if env.getenv != nil && p.questionOnly() {
			if id, code, handled := askNoticeQuestion(p, env.getenv, out, errOut, asJSON); handled {
				_ = id
				return code
			}
		}
		if err := prove(params, p.Owner, named, true); err != nil {
			return fail("notice post: %v", err)
		}
		raw, code := call("notice.post", params)
		if code != 0 {
			return code
		}
		if terminalNotTaken(params, raw) {
			fmt.Fprintln(errOut, "bctl: "+terminalTooOld)
		}
		if p.Errand != nil && !noticeErrandKept(raw) {
			fmt.Fprintln(errOut, "hint: "+noticeErrandTooOld)
		}
		if p.Question != nil && p.Question.Files != nil && !noticeFilesKept(raw) {
			fmt.Fprintln(errOut, "hint: "+noticeFilesTooOld)
		}
		if asJSON {
			fmt.Fprintln(out, string(raw))
			return 0
		}
		var reply struct {
			Notice struct {
				ID   string `json:"id"`
				From struct {
					Owner string `json:"owner"`
				} `json:"from"`
			} `json:"notice"`
			Hint string `json:"hint"`
		}
		_ = json.Unmarshal(raw, &reply)
		// With the secret at hand an older server is not asked for one, and takes the notice without a word.
		if params["owner"] != nil && reply.Notice.From.Owner == "" {
			fmt.Fprintln(errOut, noticeOwnerTooOld)
		}
		fmt.Fprintln(out, reply.Notice.ID)
		// The daemon's note on the post's shape (an action that asks with no options) goes to stderr, so a
		// script reading the id from stdout is unaffected.
		if reply.Hint != "" {
			fmt.Fprintln(errOut, "hint: "+reply.Hint)
		}
		return 0

	case "list", "ls":
		project, rest := takeStringFlag(args, "--project")
		limit, rest := takeStringFlag(rest, "--limit")
		all, unread := hasFlag(rest, "--all"), hasFlag(rest, "--unread")
		closed := hasFlag(rest, "--closed")
		rest = dropFlag(dropFlag(dropFlag(rest, "--all"), "--unread"), "--closed")
		if len(rest) != 0 {
			return fail("notice list: unexpected %q", strings.Join(rest, " "))
		}
		if all && project != "" {
			return fail("notice list: --all and --project name different things; give one")
		}
		params := map[string]any{"cwd": cwd}
		if project != "" {
			params["project"] = project
		}
		if all {
			params["all"] = true
		}
		if unread {
			params["unread"] = true
		}
		if closed {
			params["closed"] = true
		}
		if limit != "" {
			n, err := strconv.Atoi(limit)
			if err != nil || n < 1 || n > noticeMaxListed {
				return fail("--limit must be 1-%d", noticeMaxListed)
			}
			params["limit"] = n
		}
		raw, code := call("notice.list", params)
		if code != 0 {
			return code
		}
		if asJSON {
			fmt.Fprintln(out, string(raw))
			return 0
		}
		var reply struct {
			Notices []noticeWire `json:"notices"`
		}
		if err := json.Unmarshal(raw, &reply); err != nil {
			return fail("unreadable reply: %v", err)
		}
		if closed {
			// A server from before this lists the open ones: said, not shown as ended.
			for _, n := range reply.Notices {
				if n.Ended == "" {
					return fail("notice list: this host's server is too old to list closed questions")
				}
			}
		}
		if len(reply.Notices) == 0 {
			fmt.Fprintln(errOut, "no notices")
			return 0
		}
		printNoticeTable(out, reply.Notices, env.now())
		return 0

	case "withdraw":
		id, rest := takeStringFlag(args, "--id")
		key, rest := takeStringFlag(rest, "--key")
		project, rest := takeStringFlag(rest, "--project")
		scope, rest := takeStringFlag(rest, "--scope")
		named := namesFlag(rest, "--owner")
		owner, rest := takeStringFlag(rest, "--owner")
		ifAny := hasFlag(rest, "--if-any")
		rest = dropFlag(rest, "--if-any")
		if len(rest) != 0 || (id == "") == (key == "") {
			return fail("usage: bctl notice withdraw (--id ID | --key K) [--project <ref> | --scope project|host] [--owner NAME] [--if-any]")
		}
		params := map[string]any{"cwd": cwd}
		for k, v := range map[string]string{"id": id, "key": key, "project": project, "scope": scope} {
			if v != "" {
				params[k] = v
			}
		}
		if err := prove(params, owner, named, false); err != nil {
			return fail("notice withdraw: %v", err)
		}
		raw, err := c.Call("notice.withdraw", params)
		if named && params["owner"] == nil && noticeRefusalReason(err) == "no-identity" {
			// Outside a terminal, under a name nothing was posted with yet: there is nothing of its own to take back.
			raw, err = json.RawMessage(`{"withdrawn":0,"reason":"none"}`), nil
		}
		if err != nil {
			return fail("%s", noticeRefusalText(err))
		}
		var reply struct {
			Withdrawn int    `json:"withdrawn"`
			Reason    string `json:"reason"`
		}
		if err := json.Unmarshal(raw, &reply); err != nil {
			return fail("unreadable reply: %v", err)
		}
		if asJSON {
			fmt.Fprintln(out, string(raw))
		} else {
			fmt.Fprintf(out, "withdrew %d\n", reply.Withdrawn)
			if reply.Withdrawn == 0 && !ifAny {
				fmt.Fprintln(errOut, "bctl: "+notWithdrawnText(reply.Reason))
			}
		}
		if reply.Withdrawn == 0 && !ifAny {
			return noticeExitNothing
		}
		return 0

	case "takeover":
		if len(args) != 1 || strings.HasPrefix(args[0], "-") {
			return fail("usage: bctl notice takeover <question-id>")
		}
		raw, code := call("notice.takeOver", map[string]any{"id": args[0]})
		if code != 0 {
			return code
		}
		if asJSON {
			fmt.Fprintln(out, string(raw))
			return 0
		}
		var reply struct {
			NoticeID string `json:"noticeId"`
			Title    string `json:"title"`
			Hint     string `json:"hint"`
		}
		if err := json.Unmarshal(raw, &reply); err != nil {
			return fail("unreadable reply: %v", err)
		}
		fmt.Fprintf(out, "asked the user: %s (%s)\n", reply.Title, reply.NoticeID)
		if reply.Hint != "" {
			fmt.Fprintln(errOut, "hint: "+reply.Hint)
		}
		return 0

	case "wait":
		timeout, rest := takeStringFlag(args, "--timeout")
		wantsWords := hasFlag(rest, "--free-text")
		rest = dropFlag(rest, "--free-text")
		if len(rest) != 1 {
			return fail("usage: bctl notice wait <id> [--timeout 10m] [--free-text]")
		}
		d := noticeMaxWait
		if timeout != "" {
			var err error
			if d, err = parseNoticeTimeout(timeout); err != nil {
				return fail("%v", err)
			}
		}
		if env.getenv != nil && isRoundID(rest[0]) {
			if code, known := waitNoticeQuestion(rest[0], d, env.getenv, out, errOut, asJSON, wantsWords); known {
				return code
			}
		}
		raw, err := c.Call("notice.waitAction", map[string]any{"id": rest[0], "timeoutMs": d.Milliseconds()})
		if err != nil {
			code := fail("%s", noticeRefusalText(err))
			if contains(noticeEndReasons, noticeRefusalReason(err)) {
				code = noticeExitEnded
			}
			return code
		}
		var reply struct {
			ActionID string `json:"actionId"`
			TimedOut bool   `json:"timedOut"`
			Snoozed  string `json:"snoozedUntil"`
			Answer   *struct {
				Choices []string `json:"choices"`
				Text    *string  `json:"text"`
				Files   []struct {
					Path string `json:"path"`
				} `json:"files"`
			} `json:"answer"`
		}
		_ = json.Unmarshal(raw, &reply)
		switch {
		case asJSON:
			fmt.Fprintln(out, string(raw))
		case reply.TimedOut:
		case reply.Answer != nil:
			printNoticeAnswer(out, errOut, reply.Answer.Choices, reply.Answer.Text, wantsWords)
			for _, f := range reply.Answer.Files {
				fmt.Fprintf(errOut, "file: %s\n", f.Path)
			}
		default:
			fmt.Fprintln(out, reply.ActionID)
		}
		if reply.TimedOut || reply.ActionID == "" {
			if !asJSON {
				fmt.Fprintln(errOut, "bctl: no answer before the timeout"+snoozedWords(reply.Snoozed, time.Now()))
			}
			return exitTimedOut
		}
		return 0
	}
	return fail("unknown notice command %q (bctl notice --help)", sub)
}

// readBounded reads a file, refusing one over limit bytes before it is sent anywhere.
func readBounded(read func(string) ([]byte, error), path string, limit int) ([]byte, error) {
	if path == "" {
		return nil, errors.New("no file named")
	}
	if st, err := os.Stat(path); err == nil && st.Size() > int64(limit) {
		return nil, fmt.Errorf("%s is %d bytes; at most %d", path, st.Size(), limit)
	}
	b, err := read(path)
	if err != nil {
		return nil, err
	}
	if len(b) > limit {
		return nil, fmt.Errorf("%s is %d bytes; at most %d", path, len(b), limit)
	}
	return b, nil
}
