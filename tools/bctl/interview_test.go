package main

import (
	"bytes"
	"encoding/json"
	"fmt"
	"regexp"
	"strings"
	"testing"
	"time"
)

func mustJSON(t *testing.T, s string) []any {
	t.Helper()
	var x []any
	if err := json.Unmarshal([]byte(s), &x); err != nil {
		t.Fatal(err)
	}
	return x
}

const twoQuestions = `[
  {"id":"store","title":"Keep the log in SQLite?","kind":"choice","confidence":"high",
   "options":[{"id":"sqlite","label":"SQLite","recommended":true},{"id":"jsonl","label":"JSONL file"}]},
  {"title":"Anything the log must never hold?"}
]`

func answerEvent(round int, answers string) string {
	return `{"events":[{"type":"action","actionId":"answer","values":{"round":` + itoa(round) + `,"sid":"x","answers":` + answers + `}}]}`
}

func itoa(n int) string { b, _ := json.Marshal(n); return string(b) }

func TestInterviewQuestions_DefaultsAreFilledAndMistakesAreErrorsNow(t *testing.T) {
	qs, err := normalizeQuestions(mustJSON(t, `[
	  {"title":"Free words"},
	  {"title":"Pick","options":["A","B"]},
	  {"title":"Ship it?","kind":"confirm","recommended":"yes"},
	  {"title":"Both?","kind":"multi","options":[{"id":"x","label":"X","recommended":true},{"id":"y","label":"Y","recommended":true}]},
	  {"title":"How sure?","kind":"scale","min":1,"max":5,"confidence":"med"}]`))
	if err != nil {
		t.Fatal(err)
	}
	if qs[0]["kind"] != "text" || qs[0]["id"] != "q1" || qs[1]["kind"] != "choice" {
		t.Fatalf("defaults: %v / %v", qs[0], qs[1])
	}
	if o := qs[1]["options"].([]any)[1].(map[string]any); o["id"] != "o2" || o["label"] != "B" {
		t.Fatalf("a bare label is an option with an id: %v", o)
	}
	if n := len(qs[2]["options"].([]any)); n != 2 {
		t.Fatalf("confirm gets yes/no: %d", n)
	}
	if r := qs[3]["recommended"].([]any); len(r) != 2 {
		t.Fatalf("options marked recommended are the recommendation: %v", r)
	}
	if qs[4]["confidence"] != "medium" {
		t.Fatalf("med is medium: %v", qs[4]["confidence"])
	}

	for bad, want := range map[string]string{
		`[]`: "at least one",
		`[{"id":"a","title":"x"},{"id":"a","title":"y"}]`: "unique",
		`[{"title":""}]`:                                                         "needs a title",
		`[{"title":"x","kind":"slider"}]`:                                        "not one of",
		`[{"title":"x","options":["only"]}]`:                                     "2 to 12",
		`[{"title":"x","options":["a","b"],"recommended":"zz"}]`:                 "option ids",
		`[{"title":"x","options":[{"id":"other","label":"o"},"b"]}]`:             "not \"other\"",
		`[{"title":"x","kind":"rank","options":["a","b"],"recommended":["o1"]}]`: "every option once",
		`[{"title":"x","kind":"scale","min":5,"max":1}]`:                         "below max",
	} {
		if _, err := normalizeQuestions(mustJSON(t, bad)); err == nil || !strings.Contains(err.Error(), want) {
			t.Errorf("%s: want an error about %q, got %v", bad, want, err)
		}
	}
	many := make([]any, maxInterviewQuestions+1)
	for i := range many {
		many[i] = map[string]any{"title": "q"}
	}
	if _, err := normalizeQuestions(many); err == nil {
		t.Error("more than a round's worth of questions must be refused")
	}
}

func TestInterviewQuestions_OptionalIsRequiredFalse_AndTheLastAnythingElseIsOptional(t *testing.T) {
	const pick = `{"id":"pick","title":"Pick","options":["A","B"]},`
	for q, want := range map[string]any{
		`{"title":"More?","optional":true}`:                            false,
		`{"title":"More?","optional":false}`:                           true,
		`{"title":"More?","optional":true,"required":false}`:           false,
		`{"title":"More?","required":false}`:                           false,
		`{"title":"More?"}`:                                            nil,
		`{"title":"Anything else?"}`:                                   false,
		`{"title":"anything else I should know","kind":"text"}`:        false,
		`{"title":"Anything else?","required":true}`:                   true,
		`{"title":"Anything else?","optional":false}`:                  true,
		`{"title":"Anything else to drop?","options":["Logs","None"]}`: nil,
		`{"title":"Is there anything else to delete?"}`:                nil,
	} {
		qs, err := normalizeQuestions(mustJSON(t, `[`+pick+q+`]`))
		if err != nil {
			t.Errorf("%s: %v", q, err)
			continue
		}
		if qs[1]["required"] != want {
			t.Errorf("%s: required is %v, want %v", q, qs[1]["required"], want)
		}
		if _, left := qs[1]["optional"]; left {
			t.Errorf("%s: the page reads required only", q)
		}
	}
	qs, err := normalizeQuestions(mustJSON(t, `[{"title":"Anything else?"},{"title":"Pick","options":["A","B"]}]`))
	if err != nil || qs[0]["required"] != nil {
		t.Fatalf("only the round's last question is optional by its title: %v %v", qs, err)
	}
}

func TestInterviewQuestions_AFieldNoQuestionHasIsRefused_NamingTheRightOne(t *testing.T) {
	for bad, want := range map[string]string{
		`{"title":"x","skippable":true}`:                  `use "optional"`,
		`{"title":"x","Required":false}`:                  `use "required"`,
		`{"title":"x","recomended":"o1"}`:                 `use "recommended"`,
		`{"title":"x","allow_other":false}`:               `use "allowOther"`,
		`{"title":"x","description":"y"}`:                 `use "body"`,
		`{"title":"x","multiple":true}`:                   `kind: "multi"`,
		`{"title":"x","colour":"red"}`:                    "a question takes id, title, kind",
		`{"title":"x","optional":true,"required":true}`:   "contradict",
		`{"title":"x","optional":false,"required":false}`: "contradict",
		`{"title":"x","optional":"yes"}`:                  "true or false",
	} {
		if _, err := normalizeQuestions(mustJSON(t, `[`+bad+`]`)); err == nil || !strings.Contains(err.Error(), want) {
			t.Errorf("%s: want an error saying %s, got %v", bad, want, err)
		}
	}
	// Every field the schema offers is one the check knows.
	for _, tool := range interviewMCPTools() {
		if tool.Name != "interview_ask" {
			continue
		}
		props := tool.InputSchema["properties"].(map[string]any)["questions"].(map[string]any)["items"].(map[string]any)["properties"].(map[string]any)
		for k := range props {
			if !contains(questionFields, k) {
				t.Errorf("the schema offers %q, which is refused", k)
			}
		}
		for _, k := range questionFields {
			if props[k] == nil {
				t.Errorf("%q is taken but not in the schema", k)
			}
		}
	}
}

func TestInterview_AnOptionalQuestionLeftEmpty_IsSettled_NotAskedAgain(t *testing.T) {
	const questions = `[{"id":"store","title":"Store?","options":["SQLite","JSONL"]},
	  {"id":"name","title":"A name for it","required":false},{"id":"more","title":"Anything else?"}]`
	for name, sent := range map[string]string{
		"this window":      `{"leftEmpty":true,"seconds":0}`,
		"an older window":  `{"text":"","seconds":0}`,
		"an older partial": `{"skipped":true,"seconds":0}`,
	} {
		t.Run(name, func(t *testing.T) {
			t.Setenv("BEAGLE_PROCESS_ID", "p1")
			c := &fakeCaller{answers: map[string][]string{
				"surface.list": {`{"surfaces":[]}`},
				"surface.waitEvent": {`{"events":[]}`, `{"events":[{"type":"action","actionId":"answer","values":{"round":1,
				  "answers":{"store":{"choice":"o1","seconds":10},"name":{"leftEmpty":true,"note":"you name it","seconds":2},"more":` + sent + `}}}]}`},
			}}
			res, err := runInterview(c, interviewRequest{Questions: mustJSON(t, questions)})
			if err != nil {
				t.Fatal(err)
			}
			if res["skipped"] != nil || res["hint"] != nil || fmt.Sprint(res["leftEmpty"]) != "[name more]" {
				t.Fatalf("skipped %v, hint %v, leftEmpty %v", res["skipped"], res["hint"], res["leftEmpty"])
			}
			more := res["answers"].([]any)[2].(map[string]any)
			if more["leftEmpty"] != true || more["skipped"] != nil || more["unanswered"] != nil {
				t.Fatalf("answer: %v", more)
			}
			if text := res["text"].(string); !strings.Contains(text, "Anything else?: (left empty)") || !strings.Contains(text, "A name for it: (left empty) — you name it") ||
				strings.Contains(text, "ask again") {
				t.Fatalf("text: %q", text)
			}
			// It holds the next round back no more than an answered one: ten seconds a question asks for eight.
			if res["nextRoundHint"] != maxRoundHint {
				t.Fatalf("nextRoundHint %v", res["nextRoundHint"])
			}
			// A decision log line only where the user said something.
			if h := c.last("surface.update")["data"].(map[string]any)["history"].([]any); len(h) != 2 {
				t.Fatalf("history: %v", h)
			}
		})
	}
}

func TestInterview_TheUsersOwnWordsComeBackAlsoAlone(t *testing.T) {
	t.Setenv("BEAGLE_PROCESS_ID", "p1")
	c := &fakeCaller{answers: map[string][]string{
		"surface.list": {`{"surfaces":[]}`},
		"surface.waitEvent": {`{"events":[]}`,
			`{"events":[{"type":"action","surfaceId":"interview","actionId":"answer","values":{"round":1,` +
				`"answers":{"store":{"skipped":true},"q2":{"skipped":true}},"note":"stop: use the old importer"}}]}`},
	}}
	res, err := runInterview(c, interviewRequest{Title: "Event log", Questions: mustJSON(t, twoQuestions)})
	if err != nil {
		t.Fatal(err)
	}
	if res["status"] != "answered" || res["note"] != "stop: use the old importer" || len(res["skipped"].([]string)) != 2 {
		t.Fatalf("own words alone: %v", res)
	}
}

func TestInterview_TheFirstRoundPostsThePage_AndTheAnswerComesBackResolved(t *testing.T) {
	t.Setenv("BEAGLE_PROCESS_ID", "p1")
	c := &fakeCaller{answers: map[string][]string{
		"surface.list": {`{"surfaces":[]}`},
		"surface.waitEvent": {`{"events":[]}`, answerEvent(1,
			`{"store":{"choice":"sqlite","note":"WAL on"},"q2":{"text":"secrets"}}`)},
	}}
	res, err := runInterview(c, interviewRequest{Title: "Event log", Questions: mustJSON(t, twoQuestions)})
	if err != nil {
		t.Fatal(err)
	}
	post := c.last("surface.post")
	if post == nil || post["kind"] != "frame" || post["id"] != defaultInterviewID {
		t.Fatalf("the first round posts the page: %v", post)
	}
	data := post["data"].(map[string]any)
	if data["app"] != interviewApp || data["html"] != interviewHTML || data["round"].(float64) != 1 || data["status"] != "asking" {
		t.Fatalf("page data: round %v status %v app %v", data["round"], data["status"], data["app"])
	}
	// The queue is drained before the question goes up, so an old press cannot answer it.
	if c.calls[1].method != "surface.waitEvent" || c.calls[1].params["waitMs"] != nil || c.calls[2].method != "surface.post" {
		t.Fatalf("order: %s %v, %s", c.calls[1].method, c.calls[1].params, c.calls[2].method)
	}

	if res["status"] != "answered" {
		t.Fatalf("status %v", res["status"])
	}
	answers := res["answers"].([]any)
	first := answers[0].(map[string]any)
	if first["label"] != "SQLite" || first["acceptedRecommendation"] != true || first["note"] != "WAL on" {
		t.Fatalf("first answer: %v", first)
	}
	if second := answers[1].(map[string]any); second["text"] != "secrets" {
		t.Fatalf("second answer: %v", second)
	}
	if text := res["text"].(string); !strings.Contains(text, "1. Keep the log in SQLite?: SQLite (recommended) — WAL on") {
		t.Fatalf("decision lines: %q", text)
	}

	// The page is told the agent has the answers, and the decision log holds them.
	upd := c.last("surface.update")
	ud := upd["data"].(map[string]any)
	if ud["status"] != "thinking" || len(ud["history"].([]any)) != 2 || ud["html"] != interviewHTML {
		t.Fatalf("after the answer: status %v history %v", ud["status"], ud["history"])
	}
}

func TestInterview_TheNextRoundUpdatesThePageInPlace_AndKeepsTheLog(t *testing.T) {
	t.Setenv("BEAGLE_PROCESS_ID", "p1")
	existing := `{"surfaces":[
	  {"id":"interview","ownerProcessId":"p2","kind":"frame","data":{"app":"` + interviewApp + `","round":7}},
	  {"id":"interview","ownerProcessId":"p1","kind":"frame","state":"fresh","data":{"app":"` + interviewApp + `","round":1,
	   "status":"thinking","title":"Event log","history":[{"round":1,"id":"store","title":"Keep the log in SQLite?","answer":"SQLite"}]}}]}`
	c := &fakeCaller{answers: map[string][]string{
		"surface.list": {existing},
		"surface.waitEvent": {`{"events":[]}`,
			// A late press from round 1 is not an answer to round 2.
			answerEvent(1, `{"retention":{"choice":"o1"}}`),
			answerEvent(2, `{"retention":{"choice":"o2"}}`)},
	}}
	res, err := runInterview(c, interviewRequest{Questions: mustJSON(t, `[{"id":"retention","title":"Keep how long?","options":["A day","A week"]}]`)})
	if err != nil {
		t.Fatal(err)
	}
	if c.last("surface.post") != nil {
		t.Fatal("a later round must update the page, not post a new one (that would reload it)")
	}
	if res["round"] != 2 || res["answers"].([]any)[0].(map[string]any)["label"] != "A week" {
		t.Fatalf("round 2's answer: %v", res)
	}
	h := c.last("surface.update")["data"].(map[string]any)["history"].([]any)
	if len(h) != 2 || h[0].(map[string]any)["answer"] != "SQLite" {
		t.Fatalf("the log carries over: %v", h)
	}
	if c.last("surface.update")["data"].(map[string]any)["title"] != "Event log" {
		t.Fatal("the title carries over")
	}
}

func TestInterview_EachRoundSaysItsTerminal_AndARepaintDoesNot(t *testing.T) {
	t.Setenv("BEAGLE_PROCESS_ID", "p1")
	existing := `{"surfaces":[{"id":"interview","ownerProcessId":"p1","kind":"frame","state":"fresh","data":{"app":"` + interviewApp + `","round":1,"status":"thinking"}}]}`
	for _, named := range []string{"neon", ""} {
		c := &fakeCaller{answers: map[string][]string{
			"surface.list":      {existing},
			"surface.waitEvent": {`{"events":[]}`, answerEvent(2, `{"retention":{"choice":"o2"}}`)},
		}}
		if _, err := runInterview(c, interviewRequest{Terminal: named, Questions: mustJSON(t, `[{"id":"retention","title":"Keep how long?","options":["A day","A week"]}]`)}); err != nil {
			t.Fatal(err)
		}
		var updates []map[string]any
		for _, call := range c.calls {
			if call.method == "surface.update" {
				updates = append(updates, call.params)
			}
		}
		if len(updates) < 2 {
			t.Fatalf("a round and its repaint: %d updates", len(updates))
		}
		// null, not nothing: the daemon keeps what is not named, and these questions are not about the last round's terminal.
		var want any
		if named != "" {
			want = named
		}
		if got, sent := updates[0]["terminal"]; !sent || got != want {
			t.Fatalf("the round's terminal: %v (sent %v), want %v", got, sent, want)
		}
		// Its terminal may have ended by now, and naming it would refuse the whole repaint.
		if got, sent := updates[len(updates)-1]["terminal"]; sent {
			t.Fatalf("the repaint named a terminal: %v", got)
		}
	}
}

func TestInterview_DismissedTimeoutAndAWaitWithNothingUp(t *testing.T) {
	t.Setenv("BEAGLE_PROCESS_ID", "p1")
	c := &fakeCaller{answers: map[string][]string{
		"surface.list":      {`{"surfaces":[]}`},
		"surface.waitEvent": {`{"events":[]}`, `{"events":[{"type":"dismissed"}]}`},
	}}
	res, err := runInterview(c, interviewRequest{Questions: mustJSON(t, twoQuestions)})
	if err != nil || res["status"] != "dismissed" {
		t.Fatalf("dismissed: %v %v", res, err)
	}

	now := time.Unix(0, 0)
	clock := func() time.Time { now = now.Add(4 * time.Second); return now }
	c = &fakeCaller{answers: map[string][]string{"surface.list": {`{"surfaces":[]}`}, "surface.waitEvent": {`{"events":[]}`}}}
	res, err = runInterview(c, interviewRequest{Questions: mustJSON(t, twoQuestions), Wait: 10, Now: clock})
	if err != nil || res["status"] != "timeout" {
		t.Fatalf("timeout: %v %v", res, err)
	}

	until := "2026-12-25T15:00:00Z"
	c = &fakeCaller{answers: map[string][]string{"surface.list": {`{"surfaces":[]}`}, "surface.waitEvent": {`{"events":[],"snoozedUntil":"` + until + `"}`}}}
	res, err = runInterview(c, interviewRequest{Questions: mustJSON(t, twoQuestions), Wait: 10, Now: clock})
	if err != nil || res["status"] != "timeout" || res["snoozedUntil"] != until {
		t.Fatalf("snoozed: %v %v", res, err)
	}

	c = &fakeCaller{answers: map[string][]string{"surface.list": {`{"surfaces":[]}`}}}
	if _, err := runInterview(c, interviewRequest{}); err == nil || !strings.Contains(err.Error(), "no question is waiting") {
		t.Fatalf("a bare wait with nothing up: %v", err)
	}
}

func TestInterview_SummaryEditsComeBack_AndDoneClosesWithoutWaiting(t *testing.T) {
	t.Setenv("BEAGLE_PROCESS_ID", "p1")
	up := `{"surfaces":[{"id":"interview","ownerProcessId":"p1","kind":"frame","data":{"app":"` + interviewApp + `","round":2,"status":"thinking"}}]}`
	c := &fakeCaller{answers: map[string][]string{
		"surface.list": {up},
		"surface.waitEvent": {`{"events":[]}`, `{"events":[{"type":"action","actionId":"revise","values":{"round":3,
		  "edits":[{"id":"s1","from":"SQLite","to":"SQLite, WAL"}],"note":"and vacuum weekly"}}]}`},
	}}
	res, err := runInterview(c, interviewRequest{Summary: map[string]any{"items": []any{"SQLite", map[string]any{"text": "a week", "provenance": "answer"}}}})
	if err != nil {
		t.Fatal(err)
	}
	if res["status"] != "revise" || res["note"] != "and vacuum weekly" || len(res["edits"].([]any)) != 1 {
		t.Fatalf("revise: %v", res)
	}
	sum := c.calls[2].params["data"].(map[string]any)["summary"].(map[string]any)
	if items := sum["items"].([]any); items[0].(map[string]any)["id"] != "s1" || items[1].(map[string]any)["provenance"] != "answer" {
		t.Fatalf("summary items: %v", items)
	}

	c = &fakeCaller{answers: map[string][]string{"surface.list": {up}}}
	msg := "Writing the migration now."
	res, err = runInterview(c, interviewRequest{Done: &msg})
	if err != nil || res["status"] != "done" {
		t.Fatalf("done: %v %v", res, err)
	}
	for _, call := range c.calls {
		if call.method == "surface.waitEvent" {
			t.Fatal("done must not wait for the user")
		}
	}
	if d := c.last("surface.update")["data"].(map[string]any); d["status"] != "done" || d["doneText"] != msg {
		t.Fatalf("done data: %v", d)
	}
}

func TestInterview_EndAndRevisitSayWhatTheUserWants(t *testing.T) {
	t.Setenv("BEAGLE_PROCESS_ID", "p1")
	c := &fakeCaller{answers: map[string][]string{
		"surface.list": {`{"surfaces":[]}`},
		"surface.waitEvent": {`{"events":[]}`, `{"events":[{"type":"action","actionId":"end","values":{"round":1,
		  "answers":{"store":{"delegated":true}}}}]}`},
	}}
	res, err := runInterview(c, interviewRequest{Questions: mustJSON(t, twoQuestions)})
	if err != nil || res["status"] != "ended" {
		t.Fatalf("end: %v %v", res, err)
	}
	if a := res["answers"].([]any); a[0].(map[string]any)["delegated"] != true || a[1].(map[string]any)["unanswered"] != true {
		t.Fatalf("what was said before ending: %v", a)
	}

	up := `{"surfaces":[{"id":"interview","ownerProcessId":"p1","kind":"frame","data":{"app":"` + interviewApp + `","round":1,"status":"thinking",
	  "history":[{"round":1,"id":"store","title":"Store?","answer":"SQLite"}]}}]}`
	c = &fakeCaller{answers: map[string][]string{
		"surface.list":      {up},
		"surface.waitEvent": {`{"events":[]}`, `{"events":[{"type":"action","actionId":"revisit","values":{"round":2,"question":"store"}}]}`},
	}}
	res, err = runInterview(c, interviewRequest{Questions: mustJSON(t, `[{"title":"Next?"}]`)})
	if err != nil || res["status"] != "revisit" || res["question"] != "store" || res["previous"].(map[string]any)["answer"] != "SQLite" {
		t.Fatalf("revisit: %v %v", res, err)
	}
}

func TestInterviewCLI_ReadsQuestionsFromStdin_AndExitsByOutcome(t *testing.T) {
	t.Setenv("BEAGLE_PROCESS_ID", "p1")
	c := &fakeCaller{answers: map[string][]string{
		"surface.list":      {`{"surfaces":[]}`},
		"surface.waitEvent": {`{"events":[]}`, answerEvent(1, `{"store":{"choice":"jsonl"}}`)},
	}}
	var out, errOut bytes.Buffer
	code := runInterviewCLI(c, "ask", []string{"plan", "--questions", "-", "--title", "T"},
		func() (string, error) { return `{"questions":` + twoQuestions + `}`, nil }, &out, &errOut)
	if code != 0 || !strings.Contains(out.String(), `"label": "JSONL file"`) {
		t.Fatalf("exit %d: %s %s", code, out.String(), errOut.String())
	}
	if c.last("surface.post")["id"] != "plan" {
		t.Fatal("the positional id names the interview")
	}

	c = &fakeCaller{answers: map[string][]string{"surface.list": {`{"surfaces":[]}`}, "surface.waitEvent": {`{"events":[]}`, `{"events":[{"type":"dismissed"}]}`}}}
	if code := runInterviewCLI(c, "ask", []string{"--questions", twoQuestions}, nil, &out, &errOut); code != exitDismissed {
		t.Fatalf("dismissed exits %d", code)
	}
	if code := runInterviewCLI(&fakeCaller{}, "ask", nil, nil, &out, &errOut); code != 1 {
		t.Fatal("ask without questions is a usage error")
	}
	c = &fakeCaller{answers: map[string][]string{"surface.list": {`{"surfaces":[]}`}}}
	if code := runInterviewCLI(c, "done", []string{"All", "set"}, nil, &out, &errOut); code != 0 ||
		c.last("surface.post")["data"].(map[string]any)["doneText"] != "All set" {
		t.Fatalf("done takes the rest as the message: %d", code)
	}
}

// The page answers with exactly the actions the Go side handles, and reaches nothing outside itself.
func TestInterviewPage_SpeaksTheActionsGoHandles_AndLoadsNothing(t *testing.T) {
	sent := map[string]bool{}
	for _, m := range regexp.MustCompile(`send\('([a-z]+)'`).FindAllStringSubmatch(interviewHTML, -1) {
		sent[m[1]] = true
	}
	// go('confirm' | 'revise') sends through a variable.
	for _, k := range []string{"confirm", "revise"} {
		if strings.Contains(interviewHTML, "'"+k+"'") {
			sent[k] = true
		}
	}
	for _, want := range []string{"answer", "end", "revisit", "confirm", "revise"} {
		if !sent[want] {
			t.Errorf("the page never sends %q", want)
		}
	}
	for _, banned := range []string{"fetch(", "XMLHttpRequest", "src=\"http", "@import", "WebSocket"} {
		if strings.Contains(interviewHTML, banned) {
			t.Errorf("the page must reach nothing outside itself: %s", banned)
		}
	}
	if !strings.Contains(interviewHTML, "window.beagle.onData") || !strings.Contains(interviewHTML, "window.beagle.action") {
		t.Error("the page talks through the frame bridge")
	}
	if len(interviewHTML) > 128*1024 {
		t.Errorf("the page is %d bytes; it is resent with every round", len(interviewHTML))
	}
}

// What the user did to an optional question reaches the agent, finished or not. (The page's own side of it, that it sends such
// an answer at all: interview-page.test.ts in the window's tests.)
func TestInterview_AnOptionalQuestionBegun_IsNotCalledEmpty(t *testing.T) {
	const chart = `{"id":"q","title":"Right?","kind":"chart","required":false,"chart":{"type":"bar","categories":["Mon","Tue"],"series":[{"id":"s","label":"Sales","values":[1,2]}]}}`
	const sketch = `{"id":"q","title":"Draw it","kind":"sketch","required":false}`
	for name, c := range map[string]struct{ question, sent, text string }{
		"notes on a chart, no verdict": {chart, `{"annotations":[{"series":"s","from":1,"tag":"wrong","note":"too low"}]}`, "too low"},
		"a sketch that is lost":        {sketch, `{"sketch":{"upload":"never-arrived"}}`, "(no answer)"},
	} {
		t.Run(name, func(t *testing.T) {
			t.Setenv("BEAGLE_PROCESS_ID", "p1")
			f := &fakeCaller{answers: map[string][]string{
				"surface.list":      {`{"surfaces":[]}`},
				"surface.waitEvent": {`{"events":[]}`, answerEvent(1, `{"q":`+c.sent+`}`)},
			}}
			res, err := runInterview(f, interviewRequest{Questions: mustJSON(t, "["+c.question+"]")})
			if err != nil {
				t.Fatal(err)
			}
			a := res["answers"].([]any)[0].(map[string]any)
			if a["leftEmpty"] != nil || res["leftEmpty"] != nil || !strings.Contains(res["text"].(string), c.text) {
				t.Fatalf("answer %v, text %q", a, res["text"])
			}
			if name == "a sketch that is lost" && (a["mediaErrors"] == nil || a["unanswered"] != true) {
				t.Fatalf("the loss is not said: %v", a)
			}
		})
	}
}

func TestInterview_ARankTheUserAddedTo_ComesBackLabelled_AndJunkIsDropped(t *testing.T) {
	t.Setenv("BEAGLE_PROCESS_ID", "p1")
	qs := `[{"id":"order","title":"Order these","kind":"rank","options":["Speed","Safety"],"recommended":["o1","o2"]}]`
	c := &fakeCaller{answers: map[string][]string{
		"surface.list": {`{"surfaces":[]}`},
		"surface.waitEvent": {`{"events":[]}`, answerEvent(1, `{"order":{"order":["o2","added-1","o1","added-2","bogus"],`+
			`"added":[{"id":"added-1","label":"  Cost  "},{"id":"added-2","label":""},{"id":"o1","label":"hijack"},{"id":"evil","label":"x"}]}}`)},
	}}
	res, err := runInterview(c, interviewRequest{Questions: mustJSON(t, qs)})
	if err != nil {
		t.Fatal(err)
	}
	a := res["answers"].([]any)[0].(map[string]any)
	labels := fmt.Sprint(a["labels"])
	if labels != "[Safety Cost Speed]" || fmt.Sprint(a["order"]) != "[o2 added-1 o1]" {
		t.Fatalf("order %v labels %v", a["order"], labels)
	}
	if fmt.Sprint(a["added"]) != "[Cost]" || a["acceptedRecommendation"] == true {
		t.Fatalf("added %v accepted %v", a["added"], a["acceptedRecommendation"])
	}
}

func TestInterviewQuestions_BucketsAndPickOrder_AreCheckedNow(t *testing.T) {
	qs, err := normalizeQuestions(mustJSON(t, `[
	  {"id":"scope","title":"Sort the scope","kind":"buckets","buckets":["Must",{"id":"wont","label":"Won't"}],
	   "options":[{"id":"auth","label":"Auth","bucket":"b1"},{"id":"sso","label":"SSO","bucket":"wont"},"Audit log"]},
	  {"id":"top","title":"Pick your top two, in order","kind":"pickorder","max":2,
	   "options":[{"id":"a","label":"A","recommended":true},{"id":"b","label":"B"},{"id":"c","label":"C","recommended":true}]}]`))
	if err != nil {
		t.Fatal(err)
	}
	b := qs[0]
	if bl := b["buckets"].([]any); bl[0].(map[string]any)["id"] != "b1" || bl[1].(map[string]any)["label"] != "Won't" {
		t.Fatalf("buckets are normalised: %v", bl)
	}
	rec := b["recommended"].(map[string]any)
	if fmt.Sprint(rec["b1"]) != "[auth]" || fmt.Sprint(rec["wont"]) != "[sso]" {
		t.Fatalf("an item's bucket is the recommendation: %v", rec)
	}
	if _, has := b["options"].([]any)[0].(map[string]any)["bucket"]; has {
		t.Fatal("the bucket hint moves into recommended")
	}
	p := qs[1]
	if p["min"] != 1.0 || p["max"] != 2.0 || fmt.Sprint(p["recommended"]) != "[a c]" {
		t.Fatalf("pickorder defaults: min %v max %v rec %v", p["min"], p["max"], p["recommended"])
	}

	for bad, want := range map[string]string{
		`[{"title":"x","kind":"buckets","buckets":["only"],"options":["a"]}]`:                                   "2 to 6 buckets",
		`[{"title":"x","kind":"buckets","buckets":["A","B"],"options":[]}]`:                                     "1 to 24",
		`[{"title":"x","kind":"buckets","buckets":["A","B"],"options":[{"label":"a","bucket":"zz"}]}]`:          "not one of the buckets",
		`[{"title":"x","kind":"buckets","buckets":["A","B"],"options":["a"],"recommended":{"b1":["o1","o1"]}}]`: "placed twice",
		`[{"title":"x","kind":"pickorder","options":["a","b"],"min":3}]`:                                        "min <= max",
		`[{"title":"x","kind":"pickorder","options":["a","b","c"],"max":1,"recommended":["o1","o2"]}]`:          "between min and max",
		`[{"title":"x","kind":"pickorder","options":["a","b"],"recommended":["o1","o1"]}]`:                      "twice",
	} {
		if _, err := normalizeQuestions(mustJSON(t, bad)); err == nil || !strings.Contains(err.Error(), want) {
			t.Errorf("%s: want an error about %q, got %v", bad, want, err)
		}
	}
}

func TestInterview_BucketsAndPickOrderAnswers_ComeBackLabelled(t *testing.T) {
	t.Setenv("BEAGLE_PROCESS_ID", "p1")
	qs := `[{"id":"scope","title":"Sort the scope","kind":"buckets","buckets":[{"id":"must","label":"Must"},{"id":"wont","label":"Won't"}],
	   "options":[{"id":"auth","label":"Auth","bucket":"must"},{"id":"sso","label":"SSO","bucket":"wont"},{"id":"log","label":"Audit log"}]},
	  {"id":"top","title":"Top two","kind":"pickorder","max":2,"options":["A","B","C"],"recommended":["o3","o1"]}]`
	c := &fakeCaller{answers: map[string][]string{
		"surface.list": {`{"surfaces":[]}`},
		"surface.waitEvent": {`{"events":[]}`, answerEvent(1, `{
		  "scope":{"buckets":{"must":["auth","added-1","bogus"],"wont":["sso","auth"]},"added":[{"id":"added-1","label":"Billing"}]},
		  "top":{"order":["o3","o1"]}}`)},
	}}
	res, err := runInterview(c, interviewRequest{Questions: mustJSON(t, qs)})
	if err != nil {
		t.Fatal(err)
	}
	a := res["answers"].([]any)
	scope := a[0].(map[string]any)
	if fmt.Sprint(scope["buckets"]) != "map[must:[auth added-1] wont:[sso]]" {
		t.Fatalf("buckets: %v", scope["buckets"])
	}
	if fmt.Sprint(scope["labels"]) != "map[must:[Auth Billing] wont:[SSO]]" || fmt.Sprint(scope["added"]) != "[Billing]" {
		t.Fatalf("labels %v added %v", scope["labels"], scope["added"])
	}
	if fmt.Sprint(scope["unplaced"]) != "[Audit log]" || scope["acceptedRecommendation"] == true {
		t.Fatalf("unplaced %v accepted %v", scope["unplaced"], scope["acceptedRecommendation"])
	}
	top := a[1].(map[string]any)
	if fmt.Sprint(top["labels"]) != "[C A]" || top["acceptedRecommendation"] != true {
		t.Fatalf("pickorder: %v", top)
	}
	if text := res["text"].(string); !strings.Contains(text, "Sort the scope: Must: Auth, Billing; Won't: SSO") ||
		!strings.Contains(text, "Top two: C > A (recommended)") {
		t.Fatalf("decision lines: %q", text)
	}
}

func TestInterview_SendWhatIAnswered_SkipsComeBackToAskLater_WithTimesAndAHint(t *testing.T) {
	t.Setenv("BEAGLE_PROCESS_ID", "p1")
	c := &fakeCaller{answers: map[string][]string{
		"surface.list": {`{"surfaces":[]}`},
		"surface.waitEvent": {`{"events":[]}`, `{"events":[{"type":"action","actionId":"answer","values":{"round":1,"partial":true,
		  "answers":{"store":{"choice":"sqlite","seconds":40.4},"q2":{"skipped":true,"note":"depends on the store","seconds":3}}}}]}`},
	}}
	res, err := runInterview(c, interviewRequest{Questions: mustJSON(t, twoQuestions)})
	if err != nil {
		t.Fatal(err)
	}
	if res["status"] != "answered" || fmt.Sprint(res["skipped"]) != "[q2]" {
		t.Fatalf("status %v skipped %v", res["status"], res["skipped"])
	}
	a := res["answers"].([]any)
	if first := a[0].(map[string]any); first["seconds"] != 40.0 {
		t.Fatalf("seconds: %v", first["seconds"])
	}
	if second := a[1].(map[string]any); second["skipped"] != true || second["unanswered"] != nil {
		t.Fatalf("skipped answer: %v", second)
	}
	// One answered, one skipped: the next round holds no more than the user got through (at least 2).
	if res["nextRoundHint"] != 2 {
		t.Fatalf("nextRoundHint %v", res["nextRoundHint"])
	}
	if h := c.last("surface.update")["data"].(map[string]any)["history"].([]any); len(h) != 1 {
		t.Fatalf("a skipped question is not a decision: %v", h)
	}
	// A note on a question left open is said all the same.
	if a[1].(map[string]any)["note"] != "depends on the store" || !strings.Contains(res["text"].(string), "(skipped, ask again later) — depends on the store") {
		t.Fatalf("text: %q", res["text"])
	}
}

func TestNextRoundHint_IsTwoMinutesOfAttention_CappedBySkips(t *testing.T) {
	ans := func(specs ...string) []any {
		var out []any
		for _, s := range specs {
			m := map[string]any{}
			if s == "skip" {
				m["skipped"] = true
			} else if s != "" {
				var v float64
				fmt.Sscan(s, &v)
				m["seconds"] = v
			}
			out = append(out, m)
		}
		return out
	}
	for _, tc := range []struct {
		name string
		in   []any
		want int
	}{
		{"quick answers ask for more", ans("10", "12", "14", "12"), 8},
		{"slow answers ask for fewer", ans("60", "60", "60"), 2},
		{"forty seconds each is three", ans("40", "40", "40", "40", "40"), 3},
		{"skips cap the hint at what was answered", ans("10", "10", "10", "skip", "skip"), 3},
		{"no timings: one more than asked", ans("", "", ""), 4},
		{"everything skipped: the floor", ans("skip", "skip"), 2},
	} {
		if got := nextRoundHint(tc.in); got != tc.want {
			t.Errorf("%s: got %d, want %d", tc.name, got, tc.want)
		}
	}
}

func TestClip_CountsCharacters_AndNeverCutsOne(t *testing.T) {
	long := strings.Repeat("語", 4000)
	if clip(long, 4000) != long || clip(long+"x", 4000) != long || clip("abc", 2) != "ab" || clip("語", 1) != "語" {
		t.Fatal("clip")
	}
}

func TestInterview_FilesOnAnAnswerComeBackWithIt(t *testing.T) {
	t.Setenv("BEAGLE_PROCESS_ID", "p1")
	c := &fakeCaller{answers: map[string][]string{
		"surface.list": {`{"surfaces":[]}`},
		"surface.waitEvent": {`{"events":[]}`,
			`{"events":[{"eventId":"e1","type":"action","actionId":"answer","values":{"round":1,"answers":{},"attachedFiles":[{"path":"/f/a.png","question":"store"}]}}]}`},
	}}
	res, err := runInterview(c, interviewRequest{Title: "Event log", Questions: mustJSON(t, twoQuestions)})
	if err != nil {
		t.Fatal(err)
	}
	if b, _ := json.Marshal(res["files"]); string(b) != `[{"path":"/f/a.png","question":"store"}]` {
		t.Fatalf("files %s in %v", b, res)
	}
}
