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
