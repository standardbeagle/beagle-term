package main

import (
	_ "embed"
	"encoding/json"
	"errors"
	"fmt"
	"io"
	"math"
	"os"
	"regexp"
	"sort"
	"strconv"
	"strings"
	"time"
)

// bctl interview: a back-and-forth with the user in a page beside the agent's terminal.
//
// The agent asks a round of questions (every decision it can ask now, each with its recommendation);
// the page shows them as cards, previews and sliders; the user's answers come straight back to the
// waiting agent. No server, no file to watch, no "copy this into the chat": the page is a frame
// surface, its answers are surface actions, and the daemon carries both, so an agent on a WSL or SSH
// host asks in the window exactly as a local one does. The conversation (round, decision log) lives
// in the surface's own data on the daemon, so each call picks up where the last one left off, from
// a CLI process or an MCP server alike.

//go:embed interview.html
var interviewHTML string

const (
	interviewApp          = "beagle-interview/1"
	defaultInterviewID    = "interview"
	maxInterviewQuestions = 12
	maxInterviewOptions   = 12
	maxInterviewHistory   = 100
	maxInterviewText      = 4000
	maxInterviewLabel     = 200
	maxAddedRankItems     = 12
	maxBucketItems        = 24
	maxBuckets            = 6
	maxAnswerSeconds      = 3600.0
	// nextRoundHint sizes a round to about this much of the user's active attention.
	roundBudgetSeconds = 120.0
	minRoundHint       = 2
	maxRoundHint       = 8
)

var interviewKinds = map[string]bool{"choice": true, "multi": true, "text": true, "confirm": true, "scale": true, "rank": true,
	"buckets": true, "pickorder": true, "statechart": true, "tree": true, "chart": true, "sketch": true}

const interviewKindList = "choice, multi, text, confirm, scale, rank, buckets, pickorder, statechart, tree, chart, sketch"

var interviewIDRe = regexp.MustCompile(`^[A-Za-z0-9_.:-]{1,64}$`)
var interviewConfidence = map[string]bool{"high": true, "medium": true, "low": true}

// interviewRequest is one call: a round of questions, a summary to confirm, a closing note, or
// (none of those) a further wait for the round already up.
type interviewRequest struct {
	Self      string
	ID        string
	Title     string
	Intro     string
	Questions []any
	Summary   map[string]any
	Done      *string
	Placement string
	// Terminal: the terminal the questions are about, when that is not the asker's. Named again with each round of questions.
	Terminal string
	Wait     float64
	// Page is a report to read beside the questions (--html-file). It stays through later rounds until another replaces it.
	Page string
	Now  func() time.Time
}

// ---- validation -----------------------------------------------------------------------------------

// clip keeps the first n characters of s, not bytes: the page counts characters, and half of one is no text.
func clip(s string, n int) string {
	if len(s) <= n {
		return s
	}
	for i := range s {
		if n--; n < 0 {
			return s[:i]
		}
	}
	return s
}

// normalizeQuestions checks the agent's questions and fills in defaults, so a mistake is an error to
// the agent now rather than a card the user cannot answer.
func normalizeQuestions(raw []any) ([]map[string]any, error) {
	if len(raw) == 0 {
		return nil, errors.New("questions must hold at least one question")
	}
	if len(raw) > maxInterviewQuestions {
		return nil, fmt.Errorf("at most %d questions a round; ask the rest in the next one", maxInterviewQuestions)
	}
	seen := map[string]bool{}
	out := make([]map[string]any, 0, len(raw))
	for i, r := range raw {
		q, ok := r.(map[string]any)
		if !ok {
			return nil, fmt.Errorf("question %d is not an object", i+1)
		}
		q = cloneMap(q)
		where := fmt.Sprintf("question %d", i+1)
		id, _ := q["id"].(string)
		if id == "" {
			id = fmt.Sprintf("q%d", i+1)
			q["id"] = id
		}
		if !interviewIDRe.MatchString(id) || seen[id] {
			return nil, fmt.Errorf("%s: id %q must be unique, letters, digits and - _ . :", where, id)
		}
		seen[id] = true
		where = fmt.Sprintf("question %q", id)
		if err := checkQuestionFields(q); err != nil {
			return nil, fmt.Errorf("%s: %v", where, err)
		}
		title, _ := q["title"].(string)
		if strings.TrimSpace(title) == "" {
			return nil, fmt.Errorf("%s needs a title (the question itself)", where)
		}
		for _, k := range []string{"title", "body", "why", "placeholder"} {
			if s, ok := q[k].(string); ok {
				q[k] = clip(s, maxInterviewText)
			}
		}
		opts, _ := q["options"].([]any)
		kind, _ := q["kind"].(string)
		if kind == "" {
			kind = "text"
			if len(opts) > 0 {
				kind = "choice"
			}
		}
		if !interviewKinds[kind] {
			return nil, fmt.Errorf("%s: kind %q is not one of %s", where, kind, interviewKindList)
		}
		q["kind"] = kind
		// The usual last question. Asked as required it held the whole round until something was written in it.
		if _, said := q["required"]; !said && kind == "text" && i == len(raw)-1 && anythingElseRe.MatchString(title) {
			q["required"] = false
		}
		if c, ok := q["confidence"].(string); ok && c != "" {
			if c == "med" {
				c = "medium"
			}
			if !interviewConfidence[c] {
				return nil, fmt.Errorf("%s: confidence is high, medium or low", where)
			}
			q["confidence"] = c
		}
		if kind == "confirm" && len(opts) == 0 {
			opts = []any{map[string]any{"id": "yes", "label": "Yes"}, map[string]any{"id": "no", "label": "No"}}
		}
		optIDs := map[string]bool{}
		var bucketIDs map[string]bool
		if kind == "buckets" {
			var err error
			if bucketIDs, err = normalizeBuckets(q); err != nil {
				return nil, fmt.Errorf("%s: %v", where, err)
			}
		} else {
			delete(q, "buckets")
		}
		// The kinds that carry their own structure instead of options.
		structured := map[string]func(map[string]any) error{"statechart": normalizeStatechart, "tree": normalizeTree,
			"chart": normalizeChart, "sketch": normalizeSketch}
		for k, field := range map[string]string{"statechart": "states", "tree": "tree", "chart": "chart", "sketch": "voice"} {
			if k != kind {
				delete(q, field)
				if k == "statechart" {
					delete(q, "arrows")
				}
			}
		}
		if norm := structured[kind]; norm != nil {
			if err := norm(q); err != nil {
				return nil, fmt.Errorf("%s: %v", where, err)
			}
		}
		if kind == "choice" || kind == "multi" || kind == "confirm" || kind == "rank" || kind == "pickorder" || kind == "buckets" {
			lo, hi, what := 2, maxInterviewOptions, "options"
			if kind == "buckets" {
				lo, hi, what = 1, maxBucketItems, "items (options)"
			}
			if len(opts) < lo || len(opts) > hi {
				return nil, fmt.Errorf("%s: a %s question needs %d to %d %s", where, kind, lo, hi, what)
			}
			norm := make([]any, 0, len(opts))
			for j, o := range opts {
				var om map[string]any
				switch v := o.(type) {
				case string:
					om = map[string]any{"id": fmt.Sprintf("o%d", j+1), "label": v}
				case map[string]any:
					om = cloneMap(v)
				default:
					return nil, fmt.Errorf("%s: option %d must be a label or {id, label}", where, j+1)
				}
				oid, _ := om["id"].(string)
				if oid == "" {
					oid = fmt.Sprintf("o%d", j+1)
					om["id"] = oid
				}
				if !interviewIDRe.MatchString(oid) || optIDs[oid] || oid == "other" {
					return nil, fmt.Errorf("%s: option id %q must be unique (and not \"other\")", where, oid)
				}
				optIDs[oid] = true
				if l, _ := om["label"].(string); strings.TrimSpace(l) == "" {
					return nil, fmt.Errorf("%s: option %q needs a label", where, oid)
				}
				// A buckets item may name the bucket recommended for it: the recommendation, said per item.
				if b, ok := om["bucket"].(string); ok {
					delete(om, "bucket")
					if kind == "buckets" {
						if !bucketIDs[b] {
							return nil, fmt.Errorf("%s: option %q names bucket %q, which is not one of the buckets", where, oid, b)
						}
						m, _ := q["recommended"].(map[string]any)
						if m == nil {
							m = map[string]any{}
						}
						l, _ := m[b].([]any)
						m[b] = append(l, oid)
						q["recommended"] = m
					}
				}
				// An option marked recommended is the question's recommendation, said either way.
				if rec, _ := om["recommended"].(bool); rec {
					delete(om, "recommended")
					if kind == "multi" || kind == "rank" || kind == "pickorder" {
						l, _ := q["recommended"].([]any)
						q["recommended"] = append(l, oid)
					} else if q["recommended"] == nil {
						q["recommended"] = oid
					}
				}
				norm = append(norm, om)
			}
			q["options"] = norm
		} else {
			delete(q, "options")
		}
		if kind == "pickorder" {
			lo, hi := int(numOr(q["min"], 1)), int(numOr(q["max"], float64(len(optIDs))))
			if lo < 1 || hi > len(optIDs) || lo > hi {
				return nil, fmt.Errorf("%s: pick between min and max options, 1 <= min <= max <= %d", where, len(optIDs))
			}
			q["min"], q["max"] = float64(lo), float64(hi)
		}
		if err := checkRecommendation(q, kind, optIDs, bucketIDs); err != nil {
			return nil, fmt.Errorf("%s: %v", where, err)
		}
		if kind == "scale" {
			lo, hi := numOr(q["min"], 0), numOr(q["max"], 10)
			if lo >= hi {
				return nil, fmt.Errorf("%s: min must be below max", where)
			}
			q["min"], q["max"] = lo, hi
		}
		out = append(out, q)
	}
	return out, nil
}

// questionFields are the fields a question takes; the MCP schema and the usage text describe them.
var questionFields = []string{"id", "title", "kind", "body", "why", "placeholder", "multiline", "options", "recommended", "confidence",
	"allowOther", "allowAdd", "required", "optional", "min", "max", "step", "value", "labels", "buckets", "states", "arrows", "tree", "chart", "voice"}

// questionFieldFor names the field meant by some that are often sent instead.
var questionFieldFor = map[string]string{"question": "title", "prompt": "title", "text": "title", "label": "title", "type": "kind",
	"description": "body", "detail": "body", "details": "body", "context": "body", "reason": "why", "choices": "options", "items": "options",
	"recommendation": "recommended", "default": "recommended", "skippable": "optional", "mandatory": "required", "free_text": "allowOther",
	"freeText": "allowOther", "allow_other": "allowOther", "allow_add": "allowAdd", "columns": "buckets", "transitions": "arrows"}

var anythingElseRe = regexp.MustCompile(`(?i)^\s*anything else\b`)

// checkQuestionFields refuses a field no question has: ignored, it left the agent believing it was honoured (an
// `optional: true` the user then had to fill in). `optional: true` is `required: false`, said the other way round.
func checkQuestionFields(q map[string]any) error {
	names := make([]string, 0, len(q))
	for k := range q {
		names = append(names, k)
	}
	sort.Strings(names)
	for _, k := range names {
		if contains(questionFields, k) {
			continue
		}
		if k == "multiple" {
			return errors.New(`unknown field "multiple": use kind: "multi"`)
		}
		if right := nearestField(k, questionFields, questionFieldFor); right != "" {
			return fmt.Errorf("unknown field %q: use %q", k, right)
		}
		return fmt.Errorf("unknown field %q: a question takes %s", k, strings.Join(questionFields, ", "))
	}
	for _, k := range []string{"required", "optional"} {
		if v, given := q[k]; given {
			if v == nil {
				delete(q, k)
			} else if _, ok := v.(bool); !ok {
				return fmt.Errorf("%s is true or false", k)
			}
		}
	}
	if optional, given := q["optional"].(bool); given {
		if required, both := q["required"].(bool); both && required == optional {
			return fmt.Errorf("required: %v and optional: %v contradict each other; give required alone", required, optional)
		}
		q["required"] = !optional
		delete(q, "optional")
	}
	return nil
}

// nearestField is the known field an unknown one stands for: by its usual other name, or one written differently or
// mistyped by a letter or two. Empty when nothing is near.
func nearestField(name string, known []string, other map[string]string) string {
	if right := other[name]; right != "" {
		return right
	}
	plain := func(s string) string {
		return strings.ToLower(strings.NewReplacer("_", "", "-", "", " ", "").Replace(s))
	}
	best, at := "", 3
	for _, k := range known {
		if d := editDistance(plain(name), plain(k)); d < at && d*3 <= len(k) {
			best, at = k, d
		}
	}
	return best
}

// editDistance counts the letters to add, drop or change to make one word the other.
func editDistance(a, b string) int {
	row := make([]int, len(b)+1)
	for j := range row {
		row[j] = j
	}
	for i := 1; i <= len(a); i++ {
		diagonal := row[0]
		row[0] = i
		for j := 1; j <= len(b); j++ {
			change := diagonal
			if a[i-1] != b[j-1] {
				change++
			}
			diagonal = row[j]
			row[j] = min(change, row[j]+1, row[j-1]+1)
		}
	}
	return row[len(b)]
}

// normalizeBuckets checks a buckets question's columns: 2 to 6, each a label or {id, label}.
func normalizeBuckets(q map[string]any) (map[string]bool, error) {
	raw, _ := q["buckets"].([]any)
	if len(raw) < 2 || len(raw) > maxBuckets {
		return nil, fmt.Errorf("a buckets question needs 2 to %d buckets (e.g. Must, Should, Won't)", maxBuckets)
	}
	ids := map[string]bool{}
	norm := make([]any, 0, len(raw))
	for j, b := range raw {
		var bm map[string]any
		switch v := b.(type) {
		case string:
			bm = map[string]any{"id": fmt.Sprintf("b%d", j+1), "label": v}
		case map[string]any:
			bm = cloneMap(v)
		default:
			return nil, fmt.Errorf("bucket %d must be a label or {id, label}", j+1)
		}
		bid, _ := bm["id"].(string)
		if bid == "" {
			bid = fmt.Sprintf("b%d", j+1)
			bm["id"] = bid
		}
		if !interviewIDRe.MatchString(bid) || ids[bid] {
			return nil, fmt.Errorf("bucket id %q must be unique, letters, digits and - _ . :", bid)
		}
		l, _ := bm["label"].(string)
		if strings.TrimSpace(l) == "" {
			return nil, fmt.Errorf("bucket %q needs a label", bid)
		}
		bm["label"] = clip(l, maxInterviewLabel)
		ids[bid] = true
		norm = append(norm, bm)
	}
	q["buckets"] = norm
	return ids, nil
}

func checkRecommendation(q map[string]any, kind string, optIDs, bucketIDs map[string]bool) error {
	r, has := q["recommended"]
	if !has || r == nil {
		return nil
	}
	switch kind {
	case "choice", "confirm":
		s, ok := r.(string)
		if !ok || !optIDs[s] {
			return fmt.Errorf("recommended must be one of the option ids")
		}
	case "multi", "rank", "pickorder":
		l, ok := r.([]any)
		if !ok {
			return fmt.Errorf("recommended must be a list of option ids")
		}
		seen := map[string]bool{}
		for _, x := range l {
			s, _ := x.(string)
			if !optIDs[s] {
				return fmt.Errorf("recommended names %v, which is not an option", x)
			}
			if seen[s] && kind == "pickorder" {
				return fmt.Errorf("recommended names %q twice", s)
			}
			seen[s] = true
		}
		if kind == "rank" && len(l) != len(optIDs) {
			return fmt.Errorf("a recommended ranking lists every option once")
		}
		if kind == "pickorder" && (len(l) < int(numOr(q["min"], 1)) || len(l) > int(numOr(q["max"], float64(len(optIDs))))) {
			return fmt.Errorf("a recommended pick holds between min and max options, in order")
		}
	case "buckets":
		m, ok := r.(map[string]any)
		if !ok {
			return fmt.Errorf("recommended must be {bucketId: [option ids]}")
		}
		placed := map[string]bool{}
		for b, v := range m {
			if !bucketIDs[b] {
				return fmt.Errorf("recommended names bucket %q, which is not one of the buckets", b)
			}
			l, ok := v.([]any)
			if !ok {
				return fmt.Errorf("recommended[%q] must be a list of option ids", b)
			}
			for _, x := range l {
				s, _ := x.(string)
				if !optIDs[s] || placed[s] {
					return fmt.Errorf("recommended places %v, which is not an option or is placed twice", x)
				}
				placed[s] = true
			}
		}
	case "text":
		if _, ok := r.(string); !ok {
			return fmt.Errorf("recommended is the suggested text")
		}
	case "tree":
		return checkTreeRecommendation(q)
	case "statechart", "chart", "sketch":
		return fmt.Errorf("a %s question has no recommendation (for a statechart, the chart itself is your claim)", kind)
	case "scale":
		if _, ok := r.(float64); !ok {
			return fmt.Errorf("recommended is a number")
		}
	}
	return nil
}

func numOr(v any, def float64) float64 {
	if f, ok := v.(float64); ok {
		return f
	}
	return def
}

func cloneMap(m map[string]any) map[string]any {
	out := make(map[string]any, len(m))
	for k, v := range m {
		out[k] = v
	}
	return out
}

// ---- the surface's own state ------------------------------------------------------------------

// selfProcessID is the terminal this bctl acts as: --as / "as", else the one it runs in.
func selfProcessID(self string) string {
	if self != "" && !strings.HasPrefix(self, "%") {
		return self
	}
	return os.Getenv("BEAGLE_PROCESS_ID")
}

// currentInterview reads back the interview surface this terminal already has up, if any.
func currentInterview(c caller, self, id string) (map[string]any, bool, error) {
	owner := selfProcessID(self)
	if owner == "" {
		return nil, false, nil
	}
	raw, err := c.Call("surface.list", map[string]any{"pages": true})
	if err != nil {
		return nil, false, errors.New(msgRefusalText(err))
	}
	var reply struct {
		Surfaces []struct {
			ID      string         `json:"id"`
			Owner   string         `json:"ownerProcessId"`
			Kind    string         `json:"kind"`
			State   string         `json:"state"`
			Data    map[string]any `json:"data"`
			Emitter struct {
				ProcessID string `json:"processId"`
			} `json:"emitter"`
		} `json:"surfaces"`
	}
	if err := json.Unmarshal(raw, &reply); err != nil {
		return nil, false, err
	}
	for _, s := range reply.Surfaces {
		if s.ID != id || (s.Owner != owner && s.Emitter.ProcessID != owner) || s.Kind != "frame" || s.State == "closed" {
			continue
		}
		if app, _ := s.Data["app"].(string); app != interviewApp {
			return nil, false, nil
		}
		delete(s.Data, "page") // the daemon's name for the page, not ours to send back
		return s.Data, true, nil
	}
	return nil, false, nil
}

// publish posts the page the first time and updates its data after; the same html never reloads it.
func publish(c caller, req interviewRequest, data map[string]any, exists bool) error {
	_, err := publishSaying(c, req, data, exists, false)
	return err
}

// publishSaying is publish, with what the asker should hear about the page (an older daemon took no terminal).
// Only a new round names its terminal: the daemon keeps it for a repaint, which must also work once that terminal has ended.
func publishSaying(c caller, req interviewRequest, data map[string]any, exists, newRound bool) (string, error) {
	data["app"] = interviewApp
	// The window draws the questions itself (data.app). The page is what a window that cannot is given; with a report it is the
	// report, shown beside them, and an update that sends none keeps the one that is up.
	reading, _ := data["report"].(bool)
	switch {
	case req.Page != "":
		data["report"], data["html"] = true, req.Page
	case !reading:
		data["html"] = interviewHTML
	}
	params := map[string]any{"as": req.Self, "id": req.ID, "data": data}
	if req.Title != "" {
		params["title"] = req.Title
	}
	method := "surface.update"
	if !exists {
		method = "surface.post"
		params["kind"], params["carrier"] = "frame", "rpc"
		if params["title"] == nil {
			params["title"] = "Questions"
		}
	}
	if req.Placement != "" {
		params["placement"] = req.Placement
	}
	if newRound && req.Terminal != "" {
		params["terminal"] = req.Terminal
	} else if newRound && exists && len(req.Questions) > 0 {
		// New questions are about what they name: an earlier round's terminal would send the user to the wrong one.
		params["terminal"] = nil
	}
	raw, err := callWithPage(c, method, params)
	if err != nil {
		return "", errors.New(msgRefusalText(err))
	}
	if terminalNotTaken(params, raw) {
		return terminalTooOld, nil
	}
	return "", nil
}

// ---- one call ---------------------------------------------------------------------------------

// runInterview asks (or summarises, or closes) and waits for the user. The result is what the agent
// reads: status answered | confirmed | revise | revisit | ended | dismissed | timeout | taken | done.
func runInterview(c caller, req interviewRequest) (map[string]any, error) {
	if req.ID == "" {
		req.ID = defaultInterviewID
	}
	if !interviewIDRe.MatchString(req.ID) {
		return nil, fmt.Errorf("id %q: letters, digits and - _ . :, up to 64", req.ID)
	}
	if req.Now == nil {
		req.Now = time.Now
	}
	if req.Wait <= 0 || req.Wait > 600 {
		req.Wait = 600
	}
	cur, exists, err := currentInterview(c, req.Self, req.ID)
	if err != nil {
		return nil, err
	}
	data, asked := map[string]any{}, map[string]any{}
	if exists {
		for k, v := range cur {
			data[k], asked[k] = v, v
		}
	}
	round := int(numOr(data["round"], 0))
	if req.Title != "" {
		data["title"] = req.Title
	}
	if req.Intro != "" {
		data["intro"] = clip(req.Intro, 4*maxInterviewText)
	}

	switch {
	case req.Done != nil:
		data["status"], data["doneText"] = "done", clip(*req.Done, maxInterviewText)
		delete(data, "questions")
		delete(data, "summary")
		if err := publish(c, req, data, exists); err != nil {
			return nil, err
		}
		return map[string]any{"status": "done", "round": round}, nil

	case len(req.Questions) > 0:
		qs, err := normalizeQuestions(req.Questions)
		if err != nil {
			return nil, err
		}
		round++
		forgetUploads(uploadKey(req))
		data["round"], data["status"], data["questions"] = round, "asking", qs
		delete(data, "summary")
		if req.Intro == "" && round > 1 {
			delete(data, "intro")
		}

	case req.Summary != nil:
		s, err := normalizeSummary(req.Summary)
		if err != nil {
			return nil, err
		}
		round++
		data["round"], data["status"], data["summary"] = round, "summary", s
		delete(data, "questions")

	default:
		// Nothing new: keep waiting for the round already up (after a timeout).
		if !exists {
			// The page went with a restarted daemon; an answer given before that is still kept.
			if out, err := unreadInterviewAnswer(c, req); err != nil || out != nil {
				return out, err
			}
		}
		if st, _ := data["status"].(string); !exists || (st != "asking" && st != "summary") {
			// Another wait may have had the answer: say so, and where it is kept.
			if !exists || st == "thinking" {
				if out, err := takenInterviewAnswer(c, req, round); err != nil || out != nil {
					return out, err
				}
			}
			return nil, errors.New("no question is waiting for an answer: pass questions or a summary")
		}
		return waitForInterview(c, req, data, round)
	}

	// An old press must not answer a new question: drain what is queued for this surface first.
	old, err := waitSurfaceEvents(c, map[string]any{"as": req.Self, "surfaceId": req.ID})
	if err != nil {
		return nil, err
	}
	note, err := publishSaying(c, req, data, exists, true)
	if err != nil {
		return nil, err
	}
	// Acknowledged with the next wait, once the new round is up. Answers among them were never read: the agent gets
	// them beside the new round's, never as it.
	old.ackLater(len(old.ids))
	earlier := earlierRounds(old, asked)
	out, err := waitForInterview(c, req, data, round)
	if err != nil {
		return nil, withEarlier(err, earlier)
	}
	if len(earlier) > 0 {
		// Before any the wait itself came across.
		more, _ := out["earlier"].([]any)
		out["earlier"] = append(earlier, more...)
	}
	if note != "" && out["warning"] == nil {
		out["warning"] = note
	}
	return out, nil
}

// earlierRounds are the answers to earlier rounds nobody had read. asked is the page as it was before the new round,
// which labels the answers to the round it shows.
func earlierRounds(old *surfaceEvents, asked map[string]any) []any {
	var reply struct {
		Events []interviewEvent `json:"events"`
	}
	_ = json.Unmarshal(old.raw, &reply)
	return earlierAnswers(reply.Events, asked)
}

// earlierAnswers is earlierRounds over events already read.
func earlierAnswers(events []interviewEvent, asked map[string]any) []any {
	var out []any
	for _, e := range events {
		if e.ActionID == nil || *e.ActionID == "upload" {
			continue
		}
		round := int(numOr(e.Values["round"], -1))
		a := map[string]any{"round": round, "action": *e.ActionID, "values": e.Values}
		if (*e.ActionID == "answer" || *e.ActionID == "end") && round == int(numOr(asked["round"], 0)) && asked["questions"] != nil {
			answers, lines, _ := resolveAnswers(asked, e.Values, round, nil)
			delete(a, "values")
			if files := e.Values[attachedFilesKey]; files != nil {
				a["files"] = files
			}
			a["answers"], a["text"] = answers, strings.Join(lines, "\n")
			if note, _ := e.Values["note"].(string); note != "" {
				a["note"] = clip(note, maxInterviewText)
			}
		}
		out = append(out, a)
	}
	return out
}

// unreadInterviewAnswer returns an answer whose page is gone, with what the user sent as the page sent it, or nil.
func unreadInterviewAnswer(c caller, req interviewRequest) (map[string]any, error) {
	old, err := waitSurfaceEvents(c, map[string]any{"as": req.Self, "surfaceId": req.ID})
	if err != nil {
		return nil, err
	}
	earlier := earlierRounds(old, nil)
	old.ackAll()
	if len(earlier) == 0 {
		return nil, nil
	}
	return map[string]any{"status": "answered", "earlier": earlier,
		"hint": "The session server restarted after the user answered, so the page is gone: read `earlier`, by question id."}, nil
}

func normalizeSummary(s map[string]any) (map[string]any, error) {
	out := map[string]any{}
	if md, ok := s["markdown"].(string); ok {
		out["markdown"] = clip(md, 4*maxInterviewText)
	}
	raw, _ := s["items"].([]any)
	if len(raw) > 40 {
		return nil, errors.New("a summary holds at most 40 items")
	}
	items := make([]any, 0, len(raw))
	seen := map[string]bool{}
	for i, r := range raw {
		var it map[string]any
		switch v := r.(type) {
		case string:
			it = map[string]any{"text": v}
		case map[string]any:
			it = cloneMap(v)
		default:
			return nil, fmt.Errorf("summary item %d must be text or {id, text, provenance?}", i+1)
		}
		id, _ := it["id"].(string)
		if id == "" {
			id = fmt.Sprintf("s%d", i+1)
			it["id"] = id
		}
		if !interviewIDRe.MatchString(id) || seen[id] {
			return nil, fmt.Errorf("summary item id %q must be unique", id)
		}
		seen[id] = true
		text, _ := it["text"].(string)
		if strings.TrimSpace(text) == "" {
			return nil, fmt.Errorf("summary item %q needs text", id)
		}
		it["text"] = clip(text, maxInterviewText)
		items = append(items, it)
	}
	if len(items) == 0 && out["markdown"] == nil {
		return nil, errors.New("a summary needs markdown or items")
	}
	out["items"] = items
	return out, nil
}

// takenInterviewAnswer is what a wait is told when the answer has gone to somebody else: the newest closed review of
// this interview, when the user submitted it. Nil when there is none to name.
func takenInterviewAnswer(c caller, req interviewRequest, round int) (map[string]any, error) {
	raw, err := c.Call("surface.archiveList", map[string]any{"as": req.Self})
	if err != nil {
		return nil, err
	}
	var reply struct {
		Entries []struct {
			ArchiveID string `json:"archiveId"`
			ID        string `json:"id"`
			Owner     string `json:"ownerProcessId"`
			Outcome   string `json:"outcome"`
		} `json:"entries"`
	}
	if err := json.Unmarshal(raw, &reply); err != nil {
		return nil, err
	}
	owner := selfProcessID(req.Self)
	for _, e := range reply.Entries { // newest first
		if e.ID != req.ID || e.Owner != owner {
			continue
		}
		if e.Outcome != "submitted" {
			break
		}
		out := map[string]any{"status": "taken", "archiveId": e.ArchiveID,
			"hint": "The user answered and another wait already has it: read it with `bctl surface archived " + e.ArchiveID + "`."}
		if round > 0 {
			out["round"] = round
		}
		return out, nil
	}
	return nil, nil
}

type interviewEvent struct {
	Type     string         `json:"type"`
	ActionID *string        `json:"actionId"`
	Values   map[string]any `json:"values"`
}

// waitForInterview waits on the round that is up: another ask on the same interview may put up a newer one while this
// wait runs, and its answer is this wait's too. Answers to rounds it has moved past come back as `earlier`.
func waitForInterview(c caller, req interviewRequest, data map[string]any, round int) (out map[string]any, err error) {
	deadline := req.Now().Add(time.Duration(req.Wait * float64(time.Second)))
	snoozed := ""
	var passed []any
	defer func() {
		if len(passed) == 0 {
			return
		}
		if err != nil {
			err = withEarlier(err, passed)
		} else if out != nil {
			out["earlier"] = passed
		}
	}()
	follow := func() error {
		cur, exists, err := currentInterview(c, req.Self, req.ID)
		if err == nil && exists && int(numOr(cur["round"], 0)) > round {
			data, round = cur, int(numOr(cur["round"], 0))
		}
		return err
	}
	for {
		left := deadline.Sub(req.Now())
		if left <= 0 {
			if err := follow(); err != nil {
				return nil, err
			}
			out = map[string]any{"status": "timeout", "round": round,
				"hint": "The question is still up. Call again with no questions to keep waiting."}
			if snoozed != "" {
				out["snoozedUntil"] = snoozed
				out["hint"] = "The user put the question off until snoozedUntil. Go on with other work; call again with no questions to keep waiting."
			}
			return out, nil
		}
		got, err := waitSurfaceEvents(c, map[string]any{"as": req.Self, "surfaceId": req.ID, "waitMs": int(left / time.Millisecond),
			"tellAnswered": true})
		if err != nil {
			return nil, err
		}
		var reply struct {
			Events   *[]interviewEvent `json:"events"`
			Snoozed  string            `json:"snoozedUntil"`
			Answered bool              `json:"answered"`
		}
		if err := json.Unmarshal(got.raw, &reply); err != nil {
			return nil, err
		}
		snoozed = reply.Snoozed
		if reply.Events == nil {
			return nil, errors.New("the daemon's surface.waitEvent reply has no events")
		}
		// An empty reply is the daemon's wait running out; the loop asks again until the deadline.
		for i, e := range *reply.Events {
			if e.Type == "dismissed" {
				got.ack(i + 1)
				// The round that was dismissed, from a daemon that says it.
				return map[string]any{"status": "dismissed", "round": int(numOr(e.Values["round"], float64(round)))}, nil
			}
			if e.ActionID == nil {
				continue
			}
			of := int(numOr(e.Values["round"], -1))
			if of > round {
				if err := follow(); err != nil {
					return nil, err
				}
			}
			if of != round {
				// Never dropped: what the user sent reaches a caller, with its own round.
				passed = append(passed, earlierAnswers((*reply.Events)[i:i+1], data)...)
				continue
			}
			if *e.ActionID == "upload" {
				// A part of a sketch or a recording, ahead of the answer that names it. A part that is
				// out of bounds is dropped: the answer then reports the upload incomplete.
				_ = takeUploadPart(uploadKey(req), round, e.Values)
				continue
			}
			// Acknowledged once the answer is worked out (a recording is transcribed first): a bctl that dies
			// before that leaves it for the next one.
			out, err := interviewOutcome(c, req, data, round, *e.ActionID, e.Values)
			got.ack(i + 1)
			return out, err
		}
		got.ackLater(len(got.ids))
		if reply.Answered && len(*reply.Events) == 0 {
			was := round
			if err := follow(); err != nil {
				return nil, err
			}
			if round != was && (data["status"] == "asking" || data["status"] == "summary") {
				continue
			}
			taken, err := takenInterviewAnswer(c, req, round)
			if err == nil && taken == nil {
				err = errors.New("the question has its answer, which another wait was given")
			}
			return taken, err
		}
	}
}

// interviewOutcome records an answer in the decision log, tells the page the agent has it, and
// gives the agent the answers with their labels resolved.
func interviewOutcome(c caller, req interviewRequest, data map[string]any, round int, action string, values map[string]any) (map[string]any, error) {
	out := map[string]any{"round": round}
	if note, _ := values["note"].(string); note != "" {
		out["note"] = clip(note, maxInterviewText)
	}
	if files := values[attachedFilesKey]; files != nil {
		out["files"] = files
	}
	history, _ := data["history"].([]any)
	// Another wait on the same round has taken it up already: the page and its log stand as that one left them.
	takenUp := data["status"] == "thinking"
	switch action {
	case "answer", "end":
		media := materializeMedia(req, data, values, round, func() {
			data["status"], data["statusText"] = "thinking", "Saving your sketch and transcribing what you said"
			_ = publish(c, req, data, true)
		})
		answers, lines, entries := resolveAnswers(data, values, round, media)
		out["answers"], out["text"] = answers, strings.Join(lines, "\n")
		history = append(history, entries...)
		out["status"] = "answered"
		var skipped, leftEmpty []string
		total, timed := 0.0, false
		for _, x := range answers {
			m, _ := x.(map[string]any)
			if m["skipped"] == true {
				skipped = append(skipped, fmt.Sprint(m["id"]))
			}
			if m["leftEmpty"] == true {
				leftEmpty = append(leftEmpty, fmt.Sprint(m["id"]))
			}
			if s, ok := m["seconds"].(float64); ok {
				total, timed = total+s, true
			}
		}
		if timed {
			out["seconds"] = total
		}
		if len(leftEmpty) > 0 {
			out["leftEmpty"] = leftEmpty
		}
		if action == "end" {
			out["status"] = "ended"
			out["hint"] = "The user has heard enough questions: decide the rest yourself, then call interview_done."
		} else {
			out["nextRoundHint"] = nextRoundHint(answers)
			if len(skipped) > 0 {
				out["skipped"] = skipped
				out["hint"] = fmt.Sprintf("The user sent what they had answered. Ask the %d skipped question(s) in a later round, "+
					"after what their answers unlock; keep the next round to about nextRoundHint questions.", len(skipped))
			}
		}
	case "confirm", "revise":
		out["status"] = map[string]string{"confirm": "confirmed", "revise": "revise"}[action]
		if edits, ok := values["edits"].([]any); ok && len(edits) > 0 {
			out["edits"] = edits
		}
	case "revisit":
		qid, _ := values["question"].(string)
		out["status"], out["question"] = "revisit", qid
		for _, h := range history {
			if m, _ := h.(map[string]any); m != nil && m["id"] == qid {
				out["previous"] = m
			}
		}
		out["hint"] = "Ask that question again (a new round), taking the earlier answer as the starting point."
	default:
		return nil, fmt.Errorf("the page sent %q, which this bctl does not know", action)
	}
	if len(history) > maxInterviewHistory {
		history = history[len(history)-maxInterviewHistory:]
	}
	data["history"] = history
	data["status"], data["statusText"] = "thinking", "Got it. The agent is working on your answers"
	if action == "confirm" {
		data["statusText"] = "Confirmed. The agent is carrying on"
	}
	if takenUp {
		return out, nil
	}
	// The answer is already the agent's; a failure to repaint the page must not lose it.
	if err := publish(c, req, data, true); err != nil {
		out["warning"] = "answer received, but the page could not be updated: " + err.Error()
	}
	return out, nil
}

// resolveAnswers turns the page's answers into the agent's: option labels, whether the
// recommendation was taken, and one decision-log line each.
//
// media holds what materializeMedia saved for each sketch question (nil when there are none).
func resolveAnswers(data map[string]any, values map[string]any, round int, media map[string]map[string]any) ([]any, []string, []any) {
	given, _ := values["answers"].(map[string]any)
	qs := questionList(data)
	var answers, entries []any
	var lines []string
	for i, x := range qs {
		q, _ := x.(map[string]any)
		if q == nil {
			continue
		}
		id, _ := q["id"].(string)
		title, _ := q["title"].(string)
		kind, _ := q["kind"].(string)
		a, _ := given[id].(map[string]any)
		if a == nil {
			a = map[string]any{}
		}
		label := map[string]string{}
		if opts, ok := q["options"].([]any); ok {
			for _, o := range opts {
				if om, _ := o.(map[string]any); om != nil {
					oid, _ := om["id"].(string)
					l, _ := om["label"].(string)
					label[oid] = l
				}
			}
		}
		res := map[string]any{"id": id, "title": title, "kind": kind}
		var said string
		accepted := false
		rec := q["recommended"]
		switch {
		case a["delegated"] == true:
			res["delegated"] = true
			said = "you decide"
		case kind == "choice" || kind == "confirm":
			ch, _ := a["choice"].(string)
			if ch == "other" {
				other, _ := a["other"].(string)
				res["other"] = clip(other, maxInterviewText)
				said = other
			} else if ch != "" {
				res["choice"], res["label"] = ch, label[ch]
				said, accepted = label[ch], rec == ch
			}
		case kind == "multi":
			var ids, labels []string
			if l, ok := a["choices"].([]any); ok {
				for _, c := range l {
					if s, _ := c.(string); label[s] != "" {
						ids, labels = append(ids, s), append(labels, label[s])
					}
				}
			}
			res["choices"], res["labels"] = ids, labels
			said = strings.Join(labels, ", ")
			if other, _ := a["other"].(string); other != "" {
				res["other"] = clip(other, maxInterviewText)
				said = strings.TrimPrefix(said+", "+other, ", ")
			}
			if rl, ok := rec.([]any); ok && len(rl) == len(ids) {
				accepted = true
				for _, r := range rl {
					accepted = accepted && contains(ids, fmt.Sprint(r))
				}
			}
		case kind == "text":
			t, _ := a["text"].(string)
			res["text"] = clip(t, maxInterviewText)
			said, accepted = t, rec != nil && rec == t
		case kind == "scale":
			if v, ok := a["value"].(float64); ok {
				res["value"] = v
				said, accepted = strconv.FormatFloat(v, 'f', -1, 64), rec == v
			}
		case kind == "rank" || kind == "pickorder":
			var ids, labels []string
			if kind == "rank" {
				if added := readAddedItems(a, label); len(added) > 0 {
					res["added"] = added
				}
			}
			seen := map[string]bool{}
			if l, ok := a["order"].([]any); ok {
				for _, c := range l {
					if s, _ := c.(string); label[s] != "" && !seen[s] {
						seen[s] = true
						ids, labels = append(ids, s), append(labels, label[s])
					}
				}
			}
			res["order"], res["labels"] = ids, labels
			said = strings.Join(labels, " > ")
			if rl, ok := rec.([]any); ok && len(rl) == len(ids) {
				accepted = true
				for k, r := range rl {
					accepted = accepted && fmt.Sprint(r) == ids[k]
				}
			}
		case kind == "buckets":
			if added := readAddedItems(a, label); len(added) > 0 {
				res["added"] = added
			}
			placed, labels := map[string]any{}, map[string]any{}
			given, _ := a["buckets"].(map[string]any)
			seen := map[string]bool{}
			var parts []string
			bl, _ := q["buckets"].([]any)
			for _, b := range bl {
				bm, _ := b.(map[string]any)
				bid, _ := bm["id"].(string)
				blabel, _ := bm["label"].(string)
				ids, names := []string{}, []string{}
				if l, ok := given[bid].([]any); ok {
					for _, x := range l {
						if s, _ := x.(string); label[s] != "" && !seen[s] {
							seen[s] = true
							ids, names = append(ids, s), append(names, label[s])
						}
					}
				}
				placed[bid], labels[bid] = ids, names
				if len(names) > 0 {
					parts = append(parts, blabel+": "+strings.Join(names, ", "))
				}
			}
			var unplaced []string
			opts, _ := q["options"].([]any)
			for _, o := range opts {
				om, _ := o.(map[string]any)
				if oid, _ := om["id"].(string); !seen[oid] {
					unplaced = append(unplaced, label[oid])
				}
			}
			res["buckets"], res["labels"] = placed, labels
			if len(parts) > 0 && len(unplaced) > 0 {
				res["unplaced"] = unplaced
			}
			said = strings.Join(parts, "; ")
			if rm, ok := rec.(map[string]any); ok && len(parts) > 0 {
				accepted = len(unplaced) == 0
				for bid, v := range rm {
					rl, _ := v.([]any)
					got, _ := placed[bid].([]string)
					accepted = accepted && len(rl) == len(got)
					for _, r := range rl {
						accepted = accepted && contains(got, fmt.Sprint(r))
					}
				}
			}
		case kind == "statechart":
			said = resolveStatechart(q, a, res)
		case kind == "tree":
			said, accepted = resolveTree(q, a, res)
		case kind == "chart":
			said = resolveChart(q, a, res)
		case kind == "sketch":
			said = resolveSketch(a, media[id], res)
		}
		if secs, ok := a["seconds"].(float64); ok && secs >= 0 {
			res["seconds"] = math.Round(math.Min(secs, maxAnswerSeconds))
		}
		note, _ := a["note"].(string)
		if note != "" {
			res["note"] = clip(note, maxInterviewText)
		}
		// An optional question without an answer is settled, however the page sent it: the user had nothing to say. Not where
		// they did, and it was lost (a sketch that could not be saved) or is in no column yet (an item of their own).
		nothing := said == "" && res["mediaErrors"] == nil && res["added"] == nil
		if q["required"] == false && res["delegated"] == nil && (a["leftEmpty"] == true || a["skipped"] == true || nothing) {
			res["leftEmpty"] = true
			answers = append(answers, res)
			line := fmt.Sprintf("%d. %s: (left empty)", i+1, title)
			if note != "" {
				line += " — " + note
				entries = append(entries, map[string]any{"round": round, "id": id, "title": title, "answer": "(left empty)", "note": clip(note, 400)})
			}
			lines = append(lines, line)
			continue
		}
		if a["skipped"] == true && res["delegated"] == nil {
			// Sent with "Send what I've answered": not answered yet, to be asked in a later round.
			res["skipped"] = true
			delete(res, "unanswered")
			answers = append(answers, res)
			line := fmt.Sprintf("%d. %s: (skipped, ask again later)", i+1, title)
			if note != "" {
				line += " — " + note
			}
			lines = append(lines, line)
			continue
		}
		if said == "" && res["delegated"] == nil {
			res["unanswered"] = true
			said = "(no answer)"
		}
		if accepted {
			res["acceptedRecommendation"] = true
		}
		answers = append(answers, res)
		line := fmt.Sprintf("%d. %s: %s", i+1, title, said)
		if accepted {
			line += " (recommended)"
		}
		if note != "" {
			line += " — " + note
		}
		lines = append(lines, line)
		entry := map[string]any{"round": round, "id": id, "title": title, "answer": said}
		if accepted {
			entry["accepted"] = true
		}
		if note != "" {
			entry["note"] = clip(note, 400)
		}
		entries = append(entries, entry)
	}
	return answers, lines, entries
}

// readAddedItems reads the items the user added to a rank or buckets question (the page's Add): only
// an "added-" id, labelled, not an existing option, at most maxAddedRankItems. Each is labelled in
// `label` so the order or placement that names it resolves.
func readAddedItems(a map[string]any, label map[string]string) []string {
	var added []string
	l, _ := a["added"].([]any)
	for _, x := range l {
		m, _ := x.(map[string]any)
		aid, _ := m["id"].(string)
		al, _ := m["label"].(string)
		al = strings.TrimSpace(clip(al, maxInterviewLabel))
		if len(added) >= maxAddedRankItems || !strings.HasPrefix(aid, "added-") || len(aid) > 32 || al == "" || label[aid] != "" {
			continue
		}
		label[aid] = al
		added = append(added, al)
	}
	return added
}

// nextRoundHint suggests how many questions the next round should hold, from how this one went.
//
// A round is sized to about two minutes of the user's active attention (roundBudgetSeconds): the
// page measures the active seconds spent on each question, so the hint is that budget over the mean
// time an answered question took. A question the user skipped ("Send what I've answered") says the
// round was more than they wanted, so the hint never exceeds what they did answer. An optional one
// left empty says nothing of the kind, and has no time worth counting. Without timings
// (a page that does not measure), a fully answered round earns one more question. Always 2 to 8.
func nextRoundHint(answers []any) int {
	asked, answered, skipped := 0, 0, 0
	secs, timed := 0.0, 0
	for _, x := range answers {
		m, _ := x.(map[string]any)
		if m == nil {
			continue
		}
		asked++
		if m["skipped"] == true {
			skipped++
			continue
		}
		if m["leftEmpty"] == true {
			continue
		}
		answered++
		if s, ok := m["seconds"].(float64); ok && s > 0 {
			secs += s
			timed++
		}
	}
	hint := asked + 1
	if timed > 0 {
		hint = int(math.Round(roundBudgetSeconds / math.Max(secs/float64(timed), 1)))
	}
	if skipped > 0 && hint > answered {
		hint = answered
	}
	return max(minRoundHint, min(maxRoundHint, hint))
}

func contains(l []string, s string) bool {
	for _, x := range l {
		if x == s {
			return true
		}
	}
	return false
}

// ---- bctl interview … --------------------------------------------------------------------

const interviewUsage = `bctl interview — ask the user questions in a page beside this terminal, round by round

  bctl interview ask [<id>] --questions <json|-> [--title t] [--intro md] [--wait 600] [--placement p]
                        [--terminal <%N|id|name>]   (the terminal they are about, when not this one)
                        [--html-file <page.html>]   A report or design to read, shown beside the questions
        Show a round of questions and wait. Prints the answers as JSON (labels resolved, the decision
        line for each in "text"). Exit 0 answered, 2 dismissed, 124 timed out (the round stays up).
  bctl interview wait [<id>] [--wait 600]       Keep waiting for the round that is up, newer ones too. Prints status
        taken, with the archive id to read, when another wait already has the answer.
  bctl interview summary [<id>] --summary <json|-> [--wait 600]
        Ask the user to confirm what you understood: {markdown?, items:[{id, text, provenance?}]}.
        Prints status confirmed or revise, with the user's edits.
  bctl interview done [--id <id>] [<message>|-]  Close the round: "Continuing in the terminal", the log stays
  bctl interview close [<id>]                  Remove the page

Questions: [{id, title, kind?, body?, why?, options?, recommended?, confidence?, allowOther?, ...}].
kind: choice (default with options) | multi | text (default without) | confirm | scale {min,max,step,labels} | rank
      | buckets {buckets: [Must, Should, Won't]; options are the items} | pickorder {min?, max?}
      | statechart {states: [label|{id,label,initial?,final?}], arrows: [{from,to,label?,breaks?,mayBreak?}] (<=20)}
      | tree {tree: {title, branches: [{label, recommended?, next?: {node} | outcome?}]}}
      | chart {chart: {type: bar|line, categories: [...], series: [{label, values: [...]}]}}
      | sketch {voice?: true}: a canvas plus a recording, transcribed on this host (BEAGLE_TRANSCRIBE).
An option is a label or {id, label, detail?, recommended?, bucket? (buckets), preview? (HTML), previewMarkdown?}.
"required": false (or "optional": true) marks a question Optional: the round is sent without it, and it comes back
"leftEmpty", which is an answer. A last text question titled "Anything else..." is optional unless "required": true.
A field no question has is refused.
Start with 3-5 questions; each answer says the active "seconds" it took, and "nextRoundHint" sizes the
next round. Questions the user did not get to come back "skipped": ask them in a later round.
Every round ends with a field for the user's own words. They come back as "note", also alone, with every question skipped;
when your last question is itself "Anything else...", they are its "text".
The id defaults to "interview" (or pass --id). Every command takes --host and --as.`

func init() {
	declareTargets("interview", map[string]int{"ask": 1, "wait": 1, "summary": 1, "close": 1}, "--id")
}

func cmdInterview(args []string) {
	if len(args) == 0 || args[0] == "--help" || args[0] == "-h" || args[0] == "help" {
		fmt.Fprintln(os.Stderr, interviewUsage)
		if len(args) == 0 {
			os.Exit(1)
		}
		return
	}
	host, rest := takeHostFlag(args[1:])
	c, err := connectForOp(host)
	if err != nil {
		fatal(err.Error())
	}
	defer c.Close()
	f := followReplace(c, func() (*Client, error) { return connectForOp(host) })
	defer f.Close()
	os.Exit(runInterviewCLI(f, args[0], rest, readStdin, os.Stdout, os.Stderr))
}

func runInterviewCLI(c caller, sub string, args []string, stdin func() (string, error), out, errOut io.Writer) int {
	fail := func(format string, a ...any) int {
		return failSaid(errOut, "bctl: ", format, a...)
	}
	self, args := takeStringFlag(args, "--as")
	title, args := takeStringFlag(args, "--title")
	intro, args := takeStringFlag(args, "--intro")
	placement, args := takeStringFlag(args, "--placement")
	terminal, args := takeStringFlag(args, "--terminal")
	waitS, args := takeStringFlag(args, "--wait")
	questions, args := takeStringFlag(args, "--questions")
	summary, args := takeStringFlag(args, "--summary")
	pageFile, args := takeStringFlag(args, "--html-file")
	wait := 600.0
	if waitS != "" {
		w, err := strconv.ParseFloat(waitS, 64)
		if err != nil || w <= 0 || w > 600 {
			return fail("--wait must be 1-600 seconds, not %q", waitS)
		}
		wait = w
	}
	readJSON := func(v string) (any, error) {
		if v == "-" {
			s, err := stdin()
			if err != nil {
				return nil, err
			}
			v = s
		}
		var x any
		if err := json.Unmarshal([]byte(v), &x); err != nil {
			return nil, fmt.Errorf("not JSON: %v", err)
		}
		return x, nil
	}
	id, args := takeStringFlag(args, "--id")
	req := interviewRequest{Self: self, ID: id, Title: title, Intro: intro, Placement: placement, Terminal: terminal, Wait: wait}
	if sub != "done" {
		if len(args) > 0 && req.ID == "" && !strings.HasPrefix(args[0], "-") {
			req.ID, args = args[0], args[1:]
		}
		if len(args) > 0 {
			return fail("unexpected %q (bctl interview --help)", args[0])
		}
	}
	switch sub {
	case "ask":
		if questions == "" {
			return fail("ask needs --questions <json|->")
		}
		x, err := readJSON(questions)
		if err != nil {
			return fail("--questions: %v", err)
		}
		if m, ok := x.(map[string]any); ok {
			x = m["questions"]
		}
		l, ok := x.([]any)
		if !ok {
			return fail("--questions must be a list of questions, or {questions: [...]}")
		}
		req.Questions = l
		if pageFile != "" {
			html, missing, err := readPage(os.ReadFile, pageFile)
			if err != nil {
				return fail("%v", err)
			}
			if note := missingNote(missing); note != "" {
				fmt.Fprintln(errOut, "bctl: "+note)
			}
			req.Page = html
		}
	case "wait":
	case "summary":
		if summary == "" {
			return fail("summary needs --summary <json|->")
		}
		x, err := readJSON(summary)
		if err != nil {
			return fail("--summary: %v", err)
		}
		m, ok := x.(map[string]any)
		if !ok {
			return fail("--summary must be {markdown?, items: [...]}")
		}
		req.Summary = m
	case "done":
		msg := strings.Join(args, " ")
		if msg == "-" {
			s, err := stdin()
			if err != nil {
				return fail("%v", err)
			}
			msg = s
		}
		if msg == "" {
			msg = "Finished. Continuing in the terminal."
		}
		req.Done = &msg
	case "close":
		id := req.ID
		if id == "" {
			id = defaultInterviewID
		}
		if _, err := c.Call("surface.close", map[string]any{"as": self, "id": id}); err != nil {
			return fail("%s", msgRefusalText(err))
		}
		return 0
	default:
		return fail("unknown interview command %q (bctl interview --help)", sub)
	}
	res, err := runInterview(c, req)
	if err != nil {
		return fail("%v", err)
	}
	// Read by people and agents, not embedded in HTML: "Safety > Speed" stays readable, not \u003e.
	enc := json.NewEncoder(out)
	enc.SetEscapeHTML(false)
	enc.SetIndent("", "  ")
	_ = enc.Encode(res)
	switch res["status"] {
	case "dismissed":
		return exitDismissed
	case "timeout":
		return 124
	}
	return 0
}

// ---- MCP --------------------------------------------------------------------------------------

func interviewMCPTools() []mcpTool {
	asProp := str("Your own address (%N or processId). Only when not running inside a BeagleTerm terminal.")
	idProp := str("The interview's id (default \"interview\"). Use one id per conversation.")
	waitProp := num("How long to wait for the answer, up to 600 seconds (the default).")
	question := map[string]any{
		"type": "object",
		"properties": map[string]any{
			"id":    str("Stable id for this question (letters, digits, - _ . :)."),
			"title": str("The question, phrased so that accepting the recommendation answers it."),
			"kind": map[string]any{"type": "string", "enum": []string{"choice", "multi", "text", "confirm", "scale", "rank", "buckets", "pickorder", "statechart", "tree", "chart", "sketch"},
				"description": "choice (one option; the default when options are given), multi (several), text (own words; the default without options), confirm (yes/no), scale (a slider: min, max, step, labels {min, max}), rank (order the options), buckets (sort the options into named columns given in buckets, e.g. Must/Should/Won't; the user may add items), pickorder (choose min..max options, then rank only the chosen), statechart (confirm or correct a lifecycle drawn from states and arrows), tree (the user walks a decision tree), chart (the user reacts to a small bar/line chart, annotating points), sketch (the user draws and talks; the recording is transcribed on your host)."},
			"body":        str("Context in markdown: what you found, what each choice costs."),
			"why":         str("One line: why this decision matters."),
			"options":     map[string]any{"type": "array", "description": "Labels, or {id, label, detail?, recommended?, bucket? (buckets: the bucket id you recommend), preview? (static HTML: a mockup, a diagram), previewMarkdown? (code, a sample)}. 2-12 (buckets: 1-24 items).", "items": map[string]any{}},
			"buckets":     map[string]any{"type": "array", "description": "buckets only: 2-6 columns, labels or {id, label}.", "items": map[string]any{}},
			"states":      map[string]any{"type": "array", "description": "statechart only: 2-16 states in the operator's words, labels or {id, label, detail?, initial?, final?}.", "items": map[string]any{}},
			"arrows":      map[string]any{"type": "array", "description": "statechart only: 1-20 transitions {from, to (state id or label), label?, breaks? (what it breaks, or true), mayBreak?}.", "items": map[string]any{}},
			"tree":        map[string]any{"type": "object", "description": "tree only: the root node {title, body?, branches: [{label, detail?, recommended?, next?: node, outcome?}]}; 2-8 branches a node, up to 40 nodes, 6 deep."},
			"chart":       map[string]any{"type": "object", "description": "chart only: {type: bar|line, categories: [x labels, up to 40], series: [{id?, label, values: [number|null per category]}] (1-6), unit?, yLabel?}."},
			"voice":       flag("sketch only: offer a recording beside the canvas (default true)."),
			"min":         num("scale: the low end. pickorder: the fewest options to pick (default 1)."),
			"max":         num("scale: the high end. pickorder: the most options to pick (default all)."),
			"recommended": map[string]any{"description": "Your recommendation: an option id (choice, confirm), a list of ids (multi, rank; pickorder: the chosen ids in order), {bucketId: [ids]} (buckets), text (text), a number (scale). tree: mark branches recommended instead. statechart, chart and sketch take none."},
			"confidence":  map[string]any{"type": "string", "enum": []string{"high", "medium", "low"}, "description": "How sure you are of the recommendation."},
			"allowOther":  flag("Offer a \"something else\" box (default true for choice and multi)."),
			"required":    flag("Default true. False marks the question Optional: the user sends the round without it, and it comes back leftEmpty (nothing to add: do not ask again). A last text question titled \"Anything else...\" is optional unless you pass true."),
			"optional":    flag("The same said the other way round: optional: true is required: false."),
			"placeholder": str("text only: the hint inside the empty field."),
			"multiline":   flag("text only: false for a one-line field."),
			"step":        num("scale only: the slider's step."),
			"value":       num("scale only: where the slider starts (default: your recommendation)."),
			"labels":      map[string]any{"type": "object", "description": "scale only: {min, max}, what the two ends mean."},
			"allowAdd":    flag("buckets only: false keeps the user from adding items of their own."),
		},
		"required": []string{"title"},
	}
	return []mcpTool{
		{
			Name:        "interview_ask",
			Annotations: toTheUser,
			Description: "Ask the user a round of questions in a page beside your terminal and wait for the answers, which " +
				"come straight back to you, from any host. The form for any update that needs two or more decisions: one card " +
				"per decision (a yes/no is kind confirm), the title the question itself (under ~80 characters), recommended set, " +
				"and why in one line - never a \"Decide\" list in a notice body or numbered questions in your reply. Start with a small round (3-5 questions, the most important " +
				"decisions first), each with your recommendation, and keep facts for yourself to look up; then size each " +
				"next round by nextRoundHint (at most 12). The user can pick, rank, sort into buckets, slide, write their own " +
				"answer, add a note, say \"you decide\", send only what they have answered, or end the interview. Returns " +
				"{status: answered | ended | revisit | dismissed | timeout | taken (another wait has the answer: the hint says where to read it), answers: [{id, title, choice|choices|text|value|order|" +
				"buckets|confirmed+corrections|path+steps+outcome|verdict+annotations|sketch+audio+transcript, label(s), other?, " +
				"note?, delegated?, acceptedRecommendation?, skipped?, leftEmpty? (an optional question they had nothing to say to: settled), seconds?}], note: what the user added in their own words at the " +
				"end of the round (it can come alone, every question skipped: read it first; when your last question is itself an \"Anything else\" field, they are its text), files?: [{path, name, size, type?, question?}] (what the user attached, read them at path; they can come alone), skipped: [ids to ask " +
				"again later], nextRoundHint: how many questions to ask next, text: one decision line per question}. Call again " +
				"with new questions for the next round: the decision log carries over. With no questions it keeps waiting for " +
				"the round already up. Finish with interview_summary (confirm what you understood) and interview_done.",
			InputSchema: schema(map[string]map[string]any{
				"id":           idProp,
				"title":        str("The interview's title (kept for later rounds)."),
				"intro":        str("Markdown shown above this round's questions."),
				"questions":    {"type": "array", "items": question, "description": "This round's questions."},
				"html_file":    str("A report or design page to read beside the questions: a path to an HTML file on this host, pictures included, up to 16 MB. It stays through later rounds; pass it again only to replace it."),
				"placement":    {"type": "string", "enum": []string{"panel", "pinned", "overlay", "inline"}},
				"terminal":     str(aboutTerminal),
				"wait_seconds": waitProp,
				"as":           asProp,
			}),
			handler: func(s *mcpServer, a map[string]any) (string, error) {
				req := interviewRequest{Self: strArg(a, "as"), ID: strArg(a, "id"), Title: strArg(a, "title"),
					Intro: strArg(a, "intro"), Placement: strArg(a, "placement"),
					Terminal: strArg(a, "terminal"), Wait: numArg(a, "wait_seconds", 600)}
				q, ok, err := objArg(a, "questions")
				if err != nil {
					return "", err
				}
				if ok {
					l, isList := q.([]any)
					if !isList {
						return "", errors.New("questions must be a list")
					}
					req.Questions = l
				}
				note := ""
				if f := strArg(a, "html_file"); f != "" {
					if len(req.Questions) == 0 {
						return "", errors.New("html_file goes with questions")
					}
					html, missing, err := readPage(os.ReadFile, f)
					if err != nil {
						return "", err
					}
					req.Page, note = html, missingNote(missing)
				}
				reply, err := interviewCall(s, a, req)
				return withNote(reply, note, err)
			},
		},
		{
			Name: "interview_summary",
			Description: "Show the user what you understood from the interview, line by line, and wait for them to confirm " +
				"it or correct it: each line is editable, and a provenance tag says where it came from (file:, git:, " +
				"answer, guess). Returns {status: confirmed | revise, edits: [{id, from, to}], note?}. Confirmed with edits means " +
				"\"right, as corrected\": take the edits as given. Revise means ask again. Act only on a confirmed summary.",
			InputSchema: schema(map[string]map[string]any{
				"id":       idProp,
				"markdown": str("Optional text above the lines."),
				"items": {"type": "array", "description": "The lines: text, or {id, text, provenance?}.",
					"items": map[string]any{}},
				"wait_seconds": waitProp,
				"as":           asProp,
			}, "items"),
			handler: func(s *mcpServer, a map[string]any) (string, error) {
				sum := map[string]any{}
				if md := strArg(a, "markdown"); md != "" {
					sum["markdown"] = md
				}
				items, _, err := objArg(a, "items")
				if err != nil {
					return "", err
				}
				sum["items"] = items
				req := interviewRequest{Self: strArg(a, "as"), ID: strArg(a, "id"), Summary: sum, Wait: numArg(a, "wait_seconds", 600)}
				return interviewCall(s, a, req)
			},
		},
		{
			Name:        "interview_done",
			Annotations: toTheUser,
			Description: "End the interview page: it shows your closing line (\"Continuing in the terminal\" by default) and " +
				"keeps the decision log visible. Call it when you stop asking, so no stale question is left up.",
			InputSchema: schema(map[string]map[string]any{
				"id":      idProp,
				"message": str("Markdown to show, e.g. what you are doing next."),
				"as":      asProp,
			}),
			handler: func(s *mcpServer, a map[string]any) (string, error) {
				msg := strArg(a, "message")
				if msg == "" {
					msg = "Finished. Continuing in the terminal."
				}
				return interviewCall(s, a, interviewRequest{Self: strArg(a, "as"), ID: strArg(a, "id"), Done: &msg})
			},
		},
	}
}

func interviewCall(s *mcpServer, a map[string]any, req interviewRequest) (string, error) {
	return s.withClient(a, func(c *Client) (string, error) {
		f := followReplace(c, func() (*Client, error) { return s.dial(strArg(a, "host")) })
		defer f.Close()
		res, err := runInterview(f, req)
		if err != nil {
			return "", err
		}
		b, err := json.Marshal(res)
		return string(b), err
	})
}
