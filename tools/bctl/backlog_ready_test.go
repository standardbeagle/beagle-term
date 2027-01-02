package main

import (
	"encoding/json"
	"strconv"
	"strings"
	"testing"
	"time"
)

const readyListJSON = `{"items":[{"id":"bl_a","title":"Fix login","projectName":"web","state":"entered","priority":"high","planning":{"revision":3,"now":false,` +
	`"why":{"code":"overlaps","itemId":"bl_b","text":"“Other” changes 5 of the same files"},` +
	`"plan":{"summary":"Check the token first","touches":["src/login"],"commit":"abc","testedBy":"go test","questions":[],"writtenBy":"sonnet"},` +
	`"used":{"tries":1,"seconds":42,"inputTokens":100,"cachedTokens":2000,"outputTokens":300,"listCostUsd":0.12}}}],` +
	`"paused":{"global":false,"projects":[]},"maxRunning":2,"running":0}`

func TestBacklogReadyVerbsSendTheirParams(t *testing.T) {
	item := `{"item":{"id":"bl_a","state":"ready","priority":"high"}}`
	for _, tc := range []struct {
		args   []string
		method string
		want   string
	}{
		{[]string{"plan-now", "bl_a"}, "backlog.planNow", `{"id":"bl_a"}`},
		{[]string{"start", "bl_a"}, "backlog.start", `{"id":"bl_a","revision":3}`},
		{[]string{"hold", "bl_a"}, "backlog.hold", `{"held":true,"id":"bl_a"}`},
		{[]string{"release", "bl_a"}, "backlog.hold", `{"held":false,"id":"bl_a"}`},
		{[]string{"done", "bl_a"}, "backlog.finish", `{"id":"bl_a","landed":true}`},
		{[]string{"done", "bl_a", "--given-up"}, "backlog.finish", `{"id":"bl_a","landed":false}`},
		{[]string{"stay-open", "bl_a", "90"}, "backlog.stayOpen", `{"id":"bl_a","minutes":90}`},
		{[]string{"reopen", "bl_a"}, "backlog.reopen", `{"id":"bl_a"}`},
		{[]string{"stay-open", "bl_a", "0"}, "backlog.stayOpen", `{"id":"bl_a","minutes":0}`},
		{[]string{"set-plan", "bl_a", "--revision", "3", "--file", "p.json"}, "backlog.setPlan", `{"id":"bl_a","plan":{"summary":"x"},"revision":3}`},
		{[]string{"set-plan", "bl_a"}, "backlog.setPlan", `{"id":"bl_a","plan":{"summary":"piped"},"revision":0}`},
		{[]string{"release-files", "bl_a", "src/a.go", "docs"}, "backlog.releaseFiles", `{"id":"bl_a","paths":["src/a.go","docs"]}`},
		{[]string{"plans"}, "backlog.planSettings", `{}`},
		{[]string{"plans", "--off"}, "backlog.planSettings", `{"onItsOwn":false}`},
		{[]string{"plans", "--project", "web", "--shared", "docs=Write it again", "--shared", "a.lock=Run it"}, "backlog.planSettings",
			`{"project":"web","shared":[{"merge":"Write it again","path":"docs"},{"merge":"Run it","path":"a.lock"}]}`},
	} {
		c := &fakeCaller{answers: map[string][]string{"backlog.list": {readyListJSON}, "backlog.planNow": {item}, "backlog.start": {item}, "backlog.hold": {item},
			"backlog.finish": {item}, "backlog.stayOpen": {item}, "backlog.reopen": {item}, "backlog.setPlan": {item}, "backlog.releaseFiles": {item}, "backlog.planSettings": {`{"plans":{"onItsOwn":true,"writer":true}}`}}}
		code, _, errOut := runBacklogTest(t, c, backlogTestEnv(`{"summary":"piped"}`, false, map[string]string{"p.json": `{"summary":"x"}`}), tc.args...)
		got, _ := json.Marshal(c.last(tc.method))
		if code != 0 || string(got) != tc.want {
			t.Errorf("%v: exit %d %q sent %s, want %s", tc.args, code, errOut, got, tc.want)
		}
	}
}

func TestBacklogPlansKeepsTheBranchOfAProject(t *testing.T) {
	for _, tc := range []struct{ branch, reply, says string }{
		{"develop", `{"plans":null,"baseBranch":"develop"}`, "the branch develop"},
		{"", `{"plans":null,"baseBranch":null}`, "the repository's default branch"},
		{"develop", `{"plans":null}`, "too old"},
	} {
		c := &fakeCaller{answers: map[string][]string{"backlog.planSettings": {tc.reply}}}
		code, out, errOut := runBacklogTest(t, c, backlogTestEnv("", true, nil), "plans", "--project", "web", "--branch", tc.branch)
		if (code == 0) == (tc.says == "too old") || !strings.Contains(out+errOut, tc.says) {
			t.Errorf("%q: exit %d %q %q", tc.branch, code, out, errOut)
		}
		if p := c.last("backlog.planSettings"); p["baseBranch"] != tc.branch || p["project"] != "web" {
			t.Errorf("params %v", p)
		}
	}
	c := &fakeCaller{answers: map[string][]string{}}
	if code, _, errOut := runBacklogTest(t, c, backlogTestEnv("", true, nil), "plans", "--branch", "develop"); code == 0 || !strings.Contains(errOut, "need --project") {
		t.Errorf("exit %d %q", code, errOut)
	}
}

func TestBacklogShowPrintsWhatAQuestionOffers(t *testing.T) {
	list := strings.Replace(readyListJSON, `"questions":[]`, `"questions":["Keep it?","Which store?"],"choices":[{"question":"Which store?",`+
		`"options":[{"label":"SQLite","detail":"one file"},{"label":"Files"}],"recommended":"SQLite","why":"It is there already"}]`, 1)
	c := &fakeCaller{answers: map[string][]string{"backlog.list": {list}}}
	code, out, errOut := runBacklogTest(t, c, backlogTestEnv("", true, nil), "show", "bl_a")
	want := "Questions for the user:\n  Keep it?\n  Which store?\n    - SQLite: one file (recommended)\n    - Files\n    Why: It is there already\n"
	if code != 0 || !strings.Contains(out, want) {
		t.Errorf("exit %d %q printed %q", code, errOut, out)
	}
}

func TestBacklogShowSaysWhichFilesWereReleasedAndWhen(t *testing.T) {
	at := time.Date(2027, 1, 1, 12, 5, 0, 0, time.UTC)
	list := strings.Replace(readyListJSON, `"used":`, `"released":[{"path":"src/login/a.go","at":`+strconv.FormatInt(at.UnixMilli(), 10)+`}],"releasedTotal":3,"used":`, 1)
	c := &fakeCaller{answers: map[string][]string{"backlog.list": {list}}}
	code, out, errOut := runBacklogTest(t, c, backlogTestEnv("", true, nil), "show", "bl_a")
	want := "Released, and held only while it changes them:\n  src/login/a.go (" + clockText(at, time.Now()) + ")\n  and 2 more\n"
	if code != 0 || !strings.Contains(out, want) {
		t.Errorf("exit %d %q printed %q", code, errOut, out)
	}
}

func TestBacklogReleaseFilesNeedsAPath(t *testing.T) {
	for _, args := range [][]string{{"release-files"}, {"release-files", "bl_a"}, {"release-files", "bl_a", "--all"}} {
		c := &fakeCaller{answers: map[string][]string{}}
		if code, _, out := runBacklogTest(t, c, backlogTestEnv("", true, nil), args...); code == 0 || !strings.Contains(out, "release-files ID PATH") {
			t.Errorf("%v: exit %d, %q", args, code, out)
		}
	}
}

func TestBacklogStayOpenNeedsATime(t *testing.T) {
	for _, args := range [][]string{{"stay-open", "bl_a"}, {"stay-open", "bl_a", "soon"}, {"stay-open", "bl_a", "-5"}, {"stay-open"}} {
		c := &fakeCaller{answers: map[string][]string{}}
		if code, _, out := runBacklogTest(t, c, backlogTestEnv("", true, nil), args...); code == 0 || !strings.Contains(out, "stay-open ID MINUTES") {
			t.Errorf("%v: exit %d, %q", args, code, out)
		}
	}
}

func TestBacklogListSaysWhatBecomesOfAFinishedSession(t *testing.T) {
	list := `{"items":[
 {"id":"bl_1","project":"k","projectName":"web","title":"One","priority":"high","state":"running","processId":"p-1","slot":{"held":false,"text":"finished, waiting for you"},"close":{"step":"keptOpen","text":"finished, stays open: pull request #7 is a draft"}},
 {"id":"bl_2","project":"k","projectName":"web","title":"Two","priority":"high","state":"finished","processId":"p-2","close":{"step":"closed","text":"closed by itself","at":"2026-12-29T12:05:00Z"}}],
 "paused":{"global":false,"projects":[]},"maxRunning":2,"running":0}`
	c := &fakeCaller{answers: map[string][]string{"backlog.list": {list}}}
	code, out, _ := runBacklogTest(t, c, backlogTestEnv("", true, nil), "list", "--all")
	if code != 0 || !strings.Contains(out, "finished, stays open: pull request #7 is a draft") || !strings.Contains(out, "closed by itself ("+clockText(time.Date(2026, 12, 29, 12, 5, 0, 0, time.UTC), time.Now())+")") || strings.Contains(out, "waiting for you") {
		t.Errorf("exit %d: %s", code, out)
	}
}

func TestBacklogListShowsWhatEndedWithoutClosing(t *testing.T) {
	list := `{"items":[
 {"id":"bl_1","project":"k","projectName":"web","title":"One","priority":"high","state":"finished","exitCode":0,"unclosed":"ended without closing"},
 {"id":"bl_2","project":"k","projectName":"web","title":"Two","priority":"high","state":"finished","exitCode":0,"unclosed":null}],
 "paused":{"global":false,"projects":[]},"maxRunning":2,"running":0}`
	c := &fakeCaller{answers: map[string][]string{"backlog.list": {list}}}
	code, out, _ := runBacklogTest(t, c, backlogTestEnv("", true, nil), "list")
	if code != 0 || !strings.Contains(out, "bctl backlog done bl_1 [--given-up]: ended without closing") || strings.Contains(out, "bl_2") {
		t.Errorf("exit %d: %s", code, out)
	}
	if kept := string(filterFinished(json.RawMessage(list))); !strings.Contains(kept, "bl_1") || strings.Contains(kept, "bl_2") {
		t.Errorf("an agent's list has %s", kept)
	}
}

func TestBacklogDoneWithinTheTurnSaysWhenItCounts(t *testing.T) {
	for planning, want := range map[string]string{`{"saidDone":true}`: "once your turn is over", `{"landing":"landed"}`: "its files are free"} {
		c := &fakeCaller{answers: map[string][]string{"backlog.finish": {`{"item":{"id":"bl_a","state":"running","priority":"high","planning":` + planning + `}}`}}}
		if code, _, out := runBacklogTest(t, c, backlogTestEnv("", true, nil), "done", "bl_a"); code != 0 || !strings.Contains(out, want) {
			t.Errorf("exit %d, no %q in %q", code, want, out)
		}
	}
}

func TestBacklogGivenUpSaysThatItsTaskIsNotDone(t *testing.T) {
	for item, want := range map[string]string{
		`"state":"running","unsolved":true,"planning":{"saidDone":true}`:                    "files are free once its turn is over",
		`"state":"finished","unsolved":true,"exitCode":0,"planning":{"landing":"given-up"}`: "its task will not be marked done",
	} {
		c := &fakeCaller{answers: map[string][]string{"backlog.finish": {`{"item":{"id":"bl_a","priority":"high",` + item + `}}`}}}
		if code, _, out := runBacklogTest(t, c, backlogTestEnv("", true, nil), "done", "bl_a", "--given-up"); code != 0 || !strings.Contains(out, want) {
			t.Errorf("exit %d, no %q in %q", code, want, out)
		}
	}
}

func TestBacklogShowSaysWhatIsRefactoredFirst(t *testing.T) {
	for first, want := range map[string]string{
		`{"what":"One reader","serves":["bl_a","bl_b"]}`: "Refactored first: One reader\nIt serves: bl_a, bl_b\n",
		`{"what":"The code is ready","serves":[]}`:       "Nothing is refactored first: The code is ready\n",
	} {
		list := strings.Replace(readyListJSON, `"plan":{`, `"plan":{"refactorFirst":`+first+`,`, 1)
		c := &fakeCaller{answers: map[string][]string{"backlog.list": {list}}}
		if code, out, _ := runBacklogTest(t, c, backlogTestEnv("", true, nil), "show", "bl_a"); code != 0 || !strings.Contains(out, want) {
			t.Errorf("exit %d, no %q in %q", code, want, out)
		}
	}
}

func TestBacklogShowSaysThatNothingChanges(t *testing.T) {
	list := strings.Replace(readyListJSON, `"touches":["src/login"]`, `"touches":[],"changesNothing":true`, 1)
	c := &fakeCaller{answers: map[string][]string{"backlog.list": {list}}}
	if code, out, _ := runBacklogTest(t, c, backlogTestEnv("", true, nil), "show", "bl_a"); code != 0 || !strings.Contains(out, "Changes: nothing in the repository\n") {
		t.Errorf("exit %d, %q", code, out)
	}
}

func TestBacklogPlansProposesDocumentsToShare(t *testing.T) {
	c := &fakeCaller{answers: map[string][]string{"backlog.planSettings": {`{"plans":{"onItsOwn":true,"writer":true,` +
		`"proposedShared":[{"path":"v2/DESIGN.md","merge":"Keep both changes.","changes":36,"days":7}]}}`}}}
	code, out, _ := runBacklogTest(t, c, backlogTestEnv("", true, nil), "plans", "--project", "web")
	want := "could be shared  v2/DESIGN.md: changed 36 times on main in 7 days  (--shared 'v2/DESIGN.md=Keep both changes.')\n"
	if code != 0 || !strings.Contains(out, want) || !strings.Contains(out, "replaces the project's list") {
		t.Errorf("exit %d, no %q in %q", code, want, out)
	}
}

func TestBacklogReadyRefusesBadUsageUnsent(t *testing.T) {
	for _, args := range [][]string{{"show"}, {"plan-now", "a", "b"}, {"start", "--x"}, {"done"}, {"set-plan", "bl_a", "--revision", "x"},
		{"set-plan", "bl_a"}, {"plans", "--on", "--off"}, {"plans", "--shared", "a=b"}, {"plans", "--project", "p", "--shared", "a"}} {
		c := &fakeCaller{}
		if code, _, _ := runBacklogTest(t, c, backlogTestEnv("not json", false, nil), args...); code == 0 || len(c.calls) != 0 {
			t.Errorf("%v: exit %d calls %v", args, code, c.calls)
		}
	}
}

func TestBacklogShowPrintsThePlanAndWhyItIsNotReady(t *testing.T) {
	c := &fakeCaller{answers: map[string][]string{"backlog.list": {readyListJSON}}}
	code, out, errOut := runBacklogTest(t, c, backlogTestEnv("", true, nil), "show", "bl_a")
	if code != 0 {
		t.Fatalf("exit %d %q", code, errOut)
	}
	for _, want := range []string{"changes 5 of the same files", "Check the token first", "revision 3", "1 try, 42 s", "$0.12"} {
		if !strings.Contains(out, want) {
			t.Errorf("no %q in\n%s", want, out)
		}
	}
	if code, _, _ := runBacklogTest(t, c, backlogTestEnv("", true, nil), "show", "bl_x"); code != exitNotFound {
		t.Errorf("an unknown item: exit %d", code)
	}
	if _, out, _ := runBacklogTest(t, c, backlogTestEnv("", true, nil), "list"); !strings.Contains(out, "“Other” changes 5 of the same files") {
		t.Errorf("the list must say why it is not ready:\n%s", out)
	}
}

func TestBacklogShowNamesTheCommonFilesAndWhatBringsThem(t *testing.T) {
	list := strings.Replace(readyListJSON, `of the same files"}`, `of the same files","filesTotal":5,"files":[{"path":"src/login/a.go","by":"plan","otherBy":"branch"},{"path":"src/login/b.go","by":"both","otherBy":"plan"}]}`, 1)
	c := &fakeCaller{answers: map[string][]string{"backlog.list": {list}}}
	code, out, errOut := runBacklogTest(t, c, backlogTestEnv("", true, nil), "show", "bl_a")
	want := "In common with bl_b:\n  src/login/a.go (here: plan; there: branch)\n  src/login/b.go (here: plan and branch; there: plan)\n  and 3 more\n"
	if code != 0 || !strings.Contains(out, want) {
		t.Errorf("exit %d %q printed %q", code, errOut, out)
	}
}

func TestBacklogReadyToolsAreListed(t *testing.T) {
	names := map[string]bool{}
	for _, tool := range mcpTools() {
		names[tool.Name] = true
	}
	for _, want := range []string{"backlog_set_plan", "backlog_release_files", "backlog_plan_now", "backlog_start", "backlog_hold", "backlog_done"} {
		if !names[want] {
			t.Errorf("missing tool %s", want)
		}
	}
}

func TestBacklogNoteSaysWhatAnItemWaitsBehind(t *testing.T) {
	behind := "You put back “First”, which it waits behind, so its turn may never come"
	for _, tc := range []struct{ planning, want string }{
		{`{"problem":"The planning agent gave no answer","why":{"code":"waits-for","text":"Waits. ` + behind + `"},"waitsBehind":"` + behind + `"}`, "The planning agent gave no answer. Waits. " + behind},
		{`{"now":true,"why":{"code":"planned-again","text":"x"},"waitsBehind":"` + behind + `"}`, "being planned. " + behind},
		{`{"now":true}`, "being planned"},
		{`{"problem":"No answer","why":{"code":"no-plan","text":"No plan yet"}}`, "No answer"},
	} {
		var p backlogPlanning
		if err := json.Unmarshal([]byte(tc.planning), &p); err != nil {
			t.Fatal(err)
		}
		if got := p.note(); got != tc.want {
			t.Errorf("%s: %q, want %q", tc.planning, got, tc.want)
		}
	}
}
