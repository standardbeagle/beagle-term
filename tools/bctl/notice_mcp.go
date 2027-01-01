package main

import (
	"encoding/json"
	"errors"
	"fmt"
	"os"
	"sort"
	"time"
)

// The notice MCP tools: the project's notice queue, as `bctl notice post|list` (notice_cli.go).
// The poster is the terminal the agent runs in, which the daemon knows from its token.

const noticeUseWhen = "Use it for whatever must not get lost in your terminal's scrollback: a status update on long " +
	"work, a direct answer to something the user asked, a finished report, and anything the user must do " +
	"(kind action). When an update needs a decision, the update IS the question: one decision -> question.options " +
	"(recommended first, a one-line consequence in each option's detail, a preview when it is visual); a list of " +
	"decisions -> interview_ask, one card each. Never put a \"Decide\" list in a body: an action notice with no " +
	"options and no actions can only be answered in free text, and the reply's hint says so. Kind update is only " +
	"for news that needs nothing from the user. Title: the question itself, under ~80 characters; summary: one " +
	"sentence; body: at most ~5 short lines of context, no stacked bold headings, findings in a separate update. "

func noticeMCPTools() []mcpTool {
	return []mcpTool{
		{
			Name:        "notice_post",
			Annotations: toTheUser,
			Description: "Post a notice to this project's notice queue in the BeagleTerm window, where the user sees " +
				"it per project whatever terminal they are looking at, in the Inbox and on their phone - use it instead of ending a turn " +
				"with \"done\", \"blocked\" or a question in your terminal. " + noticeUseWhen +
				"kind: update (default; progress, results), answer (a direct reply to the user), action (the user " +
				"must do something — add actions for it). A post with the same key replaces your earlier notice in " +
				"place instead of stacking: give a status that changes a stable key. body is markdown (64 KB); for a " +
				"report or design page pass html_file instead: it is shown in the notice itself, on the phone too, with the question's options " +
				"beside it. To ask the user something " +
				"and get the answer back, pass question: options they choose from (with your recommendation), or " +
				"none, for their own words; they answer it in the window, in place, and wait_seconds waits for it " +
				"(else call notice_wait; an answer you do not wait for comes to your mailbox); a plain question (no project, severity, category, summary, html or actions) " +
				"goes through the terminal's Program Question Protocol where it offers one, and its id is then the round's " +
				"q_… (notice_wait takes it the same way). A kind-action notice with no question and no actions takes a free-text " +
				"reply (to notice_wait and your mailbox), and only that reply resolves it - the fallback, not a shape to " +
				"choose. Returns {notice, replaced, hint?, answerComes?} (hint: the daemon's note when the post asks something the user cannot answer in place; answerComes: where the answer goes if you do not wait) and, when you " +
				"waited, the answer: {choices, labels, text} for a question, {actionId} for a pressed action.",
			InputSchema: schema(map[string]map[string]any{
				"title":     str("One line the queue shows (up to 200 characters)."),
				"summary":   str("A one-line TL;DR (up to 200 characters) the rail and inbox show instead of the body. Default: the title."),
				"body":      str("Markdown, up to 64 KB. Not with html."),
				"html":      str("A whole HTML page as text. Not with body. Prefer html_file."),
				"html_file": str("A path to an HTML file on this host: a report or design page with its pictures, up to 16 MB (relative <img> files are put in; scripts and styles inline). Add question to ask over it."),
				"kind":      {"type": "string", "enum": noticeKinds, "description": "update (default) | answer | action (the user must act)."},
				"severity":  {"type": "string", "enum": noticeSeverities, "description": "info (default) | warning | error."},
				"category":  str("<tool>.<kind>, lowercase, e.g. kw.verify or ci.build."),
				"key":       str("A stable key (up to 128): posting it again replaces that notice instead of adding one."),
				"project":   str("A project key, name or path. Default: the project of your working directory."),
				"scope":     {"type": "string", "enum": []string{"project", "host"}, "description": "project (default) | host: about this machine as a whole (its server, its disk), filed in the host's own queue. A host notice names no project."},
				"demand":    {"type": "string", "enum": []string{"ambient", "outcome", "decide", "blocked"}, "description": "What it asks of the user, which decides where the window shows it: ambient (only in its queue and history), outcome (To review), decide (the choice is theirs: Needs you, until they answer it or put it away), blocked (something is stuck, which is an agent's to pick up: To review, unless it also asks a question). Default: from what it says - a question, or a title, summary or last line ending in a question mark, is under Needs you, anything else, kind action too, under To review."},
				"terminal":  str(aboutTerminal),
				"question": map[string]any{
					"type": "object",
					"description": "Makes it a question (kind action). {options: [{id, label, detail?, preview?, previewMarkdown?}] (up to 8; id like an " +
						"action id, label up to 80, detail up to 300; preview: static HTML drawn inside the option's card - a " +
						"mockup, a diagram - and previewMarkdown: code or a sample, each up to 16384 characters), recommended: id or [ids], multiple: true to let " +
						"them pick several, free_text: false for options only: by default a box for their own words ends the question, " +
						"and what they write comes with their choice or alone (then choices is empty: read text, never assume your recommendation), files: true to ask for a file, or the kinds you can use, like [\".pdf\", \"image/*\"] (an extension rather than a full type: computers name types differently): the answer has " +
						"files: [{path, name, size, type}], paths on this host (with free_text: false and no options, only a file answers)}.",
				},
				"errand": map[string]any{
					"type": "object",
					"description": "For what only the user can do at another place while you wait (a release to approve, a sign-in, a permission): {url: the https address, " +
						"until?: when it is too late, a time (RFC 3339) or a duration like 90m}. With a title, and no question or actions. It stands above everything in the window and on " +
						"the phone, with one button there, until it is done: a GitHub run's approval is looked up; anything else the user says is done, or you withdraw it.",
				},
				"wait_seconds": num("Wait up to this many seconds (max 600) for the user's answer or press, and return it."),
				"actions": map[string]any{
					"type": "array",
					"description": "Up to 8 buttons: [{id, label, effect}]. id: A-Z a-z 0-9 _ . - (64); label up to 80. " +
						"effect: event (default; the press is reported to you only), open-panel:<id>, " +
						"open-file:<path>[:<line>] (also opened in the viewer), open-terminal:<%N|process id|name> (the window also goes there), " +
						"command:<command line> (reported to you; the window never runs it).",
					"items": map[string]any{"type": "object"},
				},
			}),
			handler: func(s *mcpServer, a map[string]any) (string, error) {
				p := noticePost{Project: strArg(a, "project"), Kind: strArg(a, "kind"), Severity: strArg(a, "severity"),
					Category: strArg(a, "category"), Key: strArg(a, "key"), Title: strArg(a, "title"),
					Summary: strArg(a, "summary"), Scope: strArg(a, "scope"), Demand: strArg(a, "demand"), Terminal: strArg(a, "terminal"),
					Body: strArg(a, "body"), HTML: strArg(a, "html")}
				note := ""
				if f := strArg(a, "html_file"); f != "" {
					if p.HTML != "" {
						return "", errors.New("pass html or html_file, not both")
					}
					html, missing, err := readPage(os.ReadFile, f)
					if err != nil {
						return "", err
					}
					p.HTML, note = html, missingNote(missing)
				}
				raw, ok, err := objArg(a, "actions")
				if err != nil {
					return "", err
				}
				if ok {
					b, _ := json.Marshal(raw)
					if err := json.Unmarshal(b, &p.Actions); err != nil {
						return "", fmt.Errorf("actions must be [{id, label, effect}]: %v", err)
					}
					for i := range p.Actions {
						if p.Actions[i].Effect == "" {
							p.Actions[i].Effect = "event"
						}
					}
				}
				if q, ok, err := objArg(a, "question"); err != nil {
					return "", err
				} else if ok {
					question, err := questionArg(q)
					if err != nil {
						return "", err
					}
					p.Question = question
				}
				if e, ok, err := objArg(a, "errand"); err != nil {
					return "", err
				} else if ok {
					m, _ := e.(map[string]any)
					p.Errand = &noticeErrand{URL: strArg(m, "url")}
					if until := strArg(m, "until"); until != "" {
						if p.Errand.Until, err = parseErrandUntil(until, time.Now()); err != nil {
							return "", err
						}
					}
				}
				cwd, _ := os.Getwd()
				params, err := p.params(cwd)
				if err != nil {
					return "", err
				}
				wait := numArg(a, "wait_seconds", 0)
				// A post that only asks a question is asked as a Program Question round where the terminal offers
				// the protocol, exactly as `bctl notice post --option` does; otherwise, or where it is not
				// available, it is posted as a notice.
				if env := s.pqEnv(a); env != nil && p.questionOnly() {
					if out, handled, err := mcpAskRound(p, env, wait); handled {
						return out, err
					}
				}
				if wait <= 0 {
					reply, err := noticeCall(s, a, "notice.post", params)
					if err == nil && p.Errand != nil && !noticeErrandKept(json.RawMessage(reply)) {
						note = noticeErrandTooOld
					}
					if err == nil && p.Question != nil && p.Question.Files != nil && !noticeFilesKept(json.RawMessage(reply)) {
						note = noticeFilesTooOld
					}
					return withNote(reply, note, err)
				}
				return s.withClient(a, func(c *Client) (string, error) {
					posted, err := callWithPage(c, "notice.post", params)
					if err != nil {
						return "", errors.New(noticeRefusalText(err))
					}
					var reply struct {
						Notice struct {
							ID string `json:"id"`
						} `json:"notice"`
					}
					_ = json.Unmarshal(posted, &reply)
					if p.Errand != nil && !noticeErrandKept(posted) {
						note = noticeErrandTooOld
					}
					if p.Question != nil && p.Question.Files != nil && !noticeFilesKept(posted) {
						note = noticeFilesTooOld
					}
					answer, err := noticeWait(c, reply.Notice.ID, wait)
					if err != nil {
						return "", err
					}
					return withNote(fmt.Sprintf(`{"posted":%s,"answer":%s}`, withTerminalNote(params, posted), answer), note, nil)
				})
			},
		},
		{
			Name: "notice_wait",
			Description: "Wait for the user to answer one of your notices (a question) or press one of its actions. " +
				"Returns {actionId, answer: {choices, labels, text, via, files?: [{path, name, size, type?}]}} for an answer (files: what the user attached, read them at path; they can come without a choice or text), {actionId} for a press (\"done\": the errand was done), " +
				"{timedOut: true} when the wait ran out (call it again; snoozedUntil: the user put it off until then), or an error when the user dismissed it, or an errand failed or ran out.",
			InputSchema: schema(map[string]map[string]any{
				"id":           str("The notice id notice_post returned."),
				"wait_seconds": num("Wait up to this many seconds (max 600; default 600)."),
			}, "id"),
			Annotations: readOnly,
			handler: func(s *mcpServer, a map[string]any) (string, error) {
				id := strArg(a, "id")
				if id == "" {
					return "", errors.New("id is required")
				}
				if env := s.pqEnv(a); env != nil && isRoundID(id) {
					_, r, err := pqWaitRound(id, waitDuration(numArg(a, "wait_seconds", 0)), env)
					if err == nil {
						return roundWaitWire(r, nil)
					}
					if !roundUnknown(err) {
						return "", err
					}
				}
				return s.withClient(a, func(c *Client) (string, error) {
					return noticeWait(c, id, numArg(a, "wait_seconds", 0))
				})
			},
		},
		{
			Name: "notice_list",
			Description: "List notices in this project's notice queue (newest first): yours and other agents', with " +
				"whether the user has read each and which action they pressed. all: every project on this host.",
			InputSchema: schema(map[string]map[string]any{
				"project": str("A project key, name or path. Default: the project of your working directory."),
				"all":     flag("Every project on this host."),
				"unread":  flag("Only notices the user has not read."),
				"closed":  flag("The questions that have ended instead, each with how (ended): answered, dismissed, withdrawn or poster-gone."),
				"limit":   num("At most this many (1-500)."),
			}),
			Annotations: readOnly,
			handler: func(s *mcpServer, a map[string]any) (string, error) {
				cwd, _ := os.Getwd()
				params := map[string]any{"cwd": cwd}
				if p := strArg(a, "project"); p != "" {
					params["project"] = p
				}
				if boolArg(a, "all") {
					params["all"] = true
				}
				if boolArg(a, "unread") {
					params["unread"] = true
				}
				if boolArg(a, "closed") {
					params["closed"] = true
				}
				if n := numArg(a, "limit", 0); n > 0 {
					if n > noticeMaxListed {
						n = noticeMaxListed
					}
					params["limit"] = int(n)
				}
				listed, err := noticeCall(s, a, "notice.list", params)
				if err == nil && boolArg(a, "closed") && !allEnded(listed) {
					return "", errors.New("this host's server is too old to list closed questions")
				}
				return listed, err
			},
		},
		{
			Name: "notice_takeover",
			Description: "You go on with the work of an agent that ENDED, in another conversation: ask the user whether you get " +
				"its open questions, the answers it has not read and its messages, instead of asking them again. The user sees one " +
				"card that names you both, and decides; nothing is yours before. A message in your mailbox says how it ended. " +
				"An agent that was resumed gets them by itself: do not call this for your own conversation. " +
				"Returns {asked, noticeId, title, hint}.",
			InputSchema: schema(map[string]map[string]any{
				"id": str("The id of any one question that agent asked (notice_list)."),
			}, "id"),
			handler: func(s *mcpServer, a map[string]any) (string, error) {
				id := strArg(a, "id")
				if id == "" {
					return "", errors.New("id is required")
				}
				return noticeCall(s, a, "notice.takeOver", map[string]any{"id": id})
			},
		},
	}
}

// allEnded: every notice of a reply says how it ended. A server from before {closed} lists the open ones instead.
func allEnded(listed string) bool {
	var reply struct {
		Notices []noticeWire `json:"notices"`
	}
	if json.Unmarshal([]byte(listed), &reply) != nil {
		return false
	}
	for _, n := range reply.Notices {
		if n.Ended == "" {
			return false
		}
	}
	return true
}

func noticeCall(s *mcpServer, a map[string]any, method string, params map[string]any) (string, error) {
	return s.withClient(a, func(c *Client) (string, error) {
		r, err := callWithPage(c, method, params)
		if err != nil {
			return "", errors.New(noticeRefusalText(err))
		}
		return withTerminalNote(params, r), nil
	})
}

// aboutTerminal describes the terminal argument of every tool that posts something for the user.
const aboutTerminal = "The terminal this is about, when it is not yours: %N, a process id or a name. \"Go to terminal\" then goes there " +
	"and says its name. Name it whenever you ask the user to do something in another terminal. One that does not run is an error."

// terminalTooOld is said when a daemon took a post and not the terminal it is about: an older one ignores the field.
const terminalTooOld = "the session server is older than \"terminal\": this was posted, but \"Go to terminal\" leads to YOUR terminal. " +
	"Say in the text which terminal you mean."

// terminalNotTaken reports whether params named a terminal and the record the daemon answered with has none.
func terminalNotTaken(params map[string]any, reply []byte) bool {
	if name, _ := params["terminal"].(string); name == "" {
		return false
	}
	type record struct {
		Terminal json.RawMessage `json:"terminal"`
	}
	var r struct{ Notice, Surface record }
	if json.Unmarshal(reply, &r) != nil {
		return false
	}
	taken := func(x record) bool { return len(x.Terminal) > 0 && string(x.Terminal) != "null" }
	return !taken(r.Notice) && !taken(r.Surface)
}

// withTerminalNote adds the note to a tool's reply, for an author who sees nothing else.
func withTerminalNote(params map[string]any, reply []byte) string {
	var m map[string]json.RawMessage
	if !terminalNotTaken(params, reply) || json.Unmarshal(reply, &m) != nil {
		return string(reply)
	}
	m["warning"], _ = json.Marshal(terminalTooOld)
	out, _ := json.Marshal(m)
	return string(out)
}

// answerComesHint is where an answer goes when the asker does not wait (AnswerMail.ComesHint in the daemon).
const answerComesHint = `If you do not wait for it (notice_wait), the answer comes to your mailbox, from "user (answer)".`

// mcpAskRound asks p as a round and, with wait, waits for it. Replies keep notice_post's shape ({notice: {id},
// round} posted; {posted, answer} waited), so an agent reads either path the same way.
func mcpAskRound(p noticePost, env func(string) string, wait float64) (string, bool, error) {
	raw, r, handled, err := pqAskNotice(p, env)
	if !handled {
		return "", false, nil
	}
	if err != nil {
		return "", true, err
	}
	posted := fmt.Sprintf(`{"notice":{"id":%q},"round":%s}`, r.ID, raw)
	if wait <= 0 {
		// The daemon's notice.post says the same in answerComes.
		return fmt.Sprintf(`{"notice":{"id":%q},"round":%s,"answerComes":%q}`, r.ID, raw, answerComesHint), true, nil
	}
	_, done, err := pqWaitRound(r.ID, waitDuration(wait), env)
	if err != nil {
		return "", true, err
	}
	answer, err := roundWaitWire(done, p.Question.Options)
	if err != nil {
		return "", true, err
	}
	return fmt.Sprintf(`{"posted":%s,"answer":%s}`, posted, answer), true, nil
}

// waitDuration is notice_wait's bound: seconds, capped at the daemon's, the cap when 0 or less.
func waitDuration(seconds float64) time.Duration {
	if seconds > 0 && seconds < noticeMaxWait.Seconds() {
		return time.Duration(seconds * float64(time.Second))
	}
	return noticeMaxWait
}

// noticeWait waits on notice.waitAction for up to seconds (the daemon's bound when 0 or more), returning its reply.
func noticeWait(c *Client, id string, seconds float64) (string, error) {
	d := waitDuration(seconds)
	r, err := c.Call("notice.waitAction", map[string]any{"id": id, "timeoutMs": d.Milliseconds()})
	if err != nil {
		return "", errors.New(noticeRefusalText(err))
	}
	return string(r), nil
}

var noticeQuestionFields = []string{"options", "recommended", "multiple", "free_text", "freeText", "files"}

// noticeQuestionFieldFor names the field meant by some that are often sent instead.
var noticeQuestionFieldFor = map[string]string{"choices": "options", "items": "options", "recommendation": "recommended",
	"default": "recommended", "multi": "multiple", "allowOther": "free_text", "allow_other": "free_text", "text": "free_text",
	"file": "files", "attachments": "files", "accept": "files", "want_file": "files"}

// checkNoticeQuestionFields refuses a field a notice's question does not have, naming the right one: ignored, it left the
// agent believing it was honoured.
func checkNoticeQuestionFields(q map[string]any) error {
	names := make([]string, 0, len(q))
	for k := range q {
		names = append(names, k)
	}
	sort.Strings(names)
	for _, k := range names {
		switch {
		case contains(noticeQuestionFields, k):
			continue
		case k == "optional" || k == "required" || k == "skippable":
			return fmt.Errorf("unknown field %q in question: a notice asks one question, and the user may always dismiss it; "+
				"to ask several with an optional one among them use interview_ask (required: false)", k)
		case k == "title" || k == "question" || k == "prompt" || k == "body":
			return fmt.Errorf("unknown field %q in question: the notice's own title is the question, and its body the context", k)
		}
		if right := nearestField(k, noticeQuestionFields, noticeQuestionFieldFor); right != "" {
			return fmt.Errorf("unknown field %q in question: use %q", k, right)
		}
		return fmt.Errorf("unknown field %q in question: it takes options, recommended, multiple, free_text, files", k)
	}
	return nil
}

// questionArg reads an MCP question object ({options, recommended, multiple, free_text, files}).
func questionArg(raw any) (*noticeQuestion, error) {
	if m, ok := raw.(map[string]any); ok {
		if err := checkNoticeQuestionFields(m); err != nil {
			return nil, err
		}
	}
	b, _ := json.Marshal(raw)
	var in struct {
		Options     []noticeOption  `json:"options"`
		Recommended json.RawMessage `json:"recommended"`
		Multiple    bool            `json:"multiple"`
		FreeText    *bool           `json:"free_text"`
		FreeText2   *bool           `json:"freeText"`
		Files       json.RawMessage `json:"files"`
	}
	if err := json.Unmarshal(b, &in); err != nil {
		return nil, fmt.Errorf("question must be {options: [{id, label, detail, preview, previewMarkdown}], recommended, multiple, free_text, files}: %v", err)
	}
	q := &noticeQuestion{Options: in.Options, Multiple: in.Multiple, FreeText: in.FreeText}
	if q.FreeText == nil {
		q.FreeText = in.FreeText2
	}
	if len(in.Recommended) > 0 && string(in.Recommended) != "null" {
		var one string
		if json.Unmarshal(in.Recommended, &one) == nil {
			q.Recommended = []string{one}
		} else if err := json.Unmarshal(in.Recommended, &q.Recommended); err != nil {
			return nil, errors.New("question.recommended is an option id or a list of them")
		}
	}
	switch v := string(in.Files); v {
	case "", "null", "false":
	case "true":
		q.Files = &[]string{}
	default:
		var kinds []string
		var one string
		if json.Unmarshal(in.Files, &one) == nil {
			kinds = []string{one}
		} else if json.Unmarshal(in.Files, &kinds) != nil {
			return nil, errors.New("question.files is true, or the kinds of file you can use, like [\".pdf\", \"image/*\"]")
		}
		files, err := noticeFileKinds(kinds)
		if err != nil {
			return nil, fmt.Errorf("question.files: %v", err)
		}
		q.Files = files
	}
	return q, nil
}
