package main

import (
	"encoding/json"
	"os"
	"path/filepath"
	"strings"
	"sync"
	"testing"
)

func noticeDaemon(t *testing.T) (string, func() []map[string]any) {
	t.Helper()
	var mu sync.Mutex
	var seen []map[string]any
	sock := serveMany(t, func(req map[string]any) []string {
		method, _ := req["method"].(string)
		params, _ := req["params"].(map[string]any)
		mu.Lock()
		seen = append(seen, map[string]any{"method": method, "params": params})
		mu.Unlock()
		id, _ := json.Marshal(req["id"])
		switch method {
		case "notice.post":
			if params["project"] == "web" {
				return []string{`{"jsonrpc":"2.0","id":` + string(id) + `,"error":{"code":-32602,"message":"project is ambiguous","data":{"reason":"ambiguous","candidates":[{"key":"k1","name":"web"}]}}}`}
			}
			return reply(req, `{"notice":{"id":"n-1"},"replaced":true}`)
		case "notice.list":
			return reply(req, `{"notices":[]}`)
		case "notice.waitAction":
			return reply(req, `{"actionId":"answer","answer":{"choices":["pg"],"labels":["Postgres"],"text":null,"via":"event"}}`)
		}
		return []string{`{"jsonrpc":"2.0","id":` + string(id) + `,"error":{"code":-32601,"message":"Method not found"}}`}
	})
	return sock, func() []map[string]any {
		mu.Lock()
		defer mu.Unlock()
		return append([]map[string]any(nil), seen...)
	}
}

func TestNoticeToolsAreListed(t *testing.T) {
	names := map[string]bool{}
	for _, tool := range mcpTools() {
		names[tool.Name] = true
	}
	for _, want := range []string{"notice_post", "notice_list", "notice_wait", "notice_takeover"} {
		if !names[want] {
			t.Errorf("missing tool %s", want)
		}
	}
}

func TestNoticePostToolSendsEveryFieldAndDefaultsAnActionsEffect(t *testing.T) {
	sock, calls := noticeDaemon(t)
	r := runMCP(t, sock, call(1, "notice_post",
		`{"kind":"action","severity":"error","category":"ci.build","key":"build","title":"Red","body":"x","project":"beagle",`+
			`"actions":[{"id":"retry","label":"Retry","effect":"command:make"},{"id":"ok","label":"OK"}]}`))
	if text, isErr := toolText(t, r["1"]); isErr || !strings.Contains(text, `"replaced":true`) {
		t.Fatalf("%q", text)
	}
	p := paramsOf(calls(), "notice.post")
	cwd, _ := os.Getwd()
	if p["kind"] != "action" || p["severity"] != "error" || p["category"] != "ci.build" || p["key"] != "build" ||
		p["title"] != "Red" || p["body"] != "x" || p["project"] != "beagle" || p["cwd"] != cwd {
		t.Fatalf("params %v", p)
	}
	acts, _ := p["actions"].([]any)
	second, _ := acts[1].(map[string]any)
	if len(acts) != 2 || second["effect"] != "event" {
		t.Fatalf("actions %v", p["actions"])
	}
}

func TestNoticePostToolReadsHTMLFile_AndRefusesBadInputUnsent(t *testing.T) {
	sock, calls := noticeDaemon(t)
	page := filepath.Join(t.TempDir(), "r.html")
	if err := os.WriteFile(page, []byte("<!DOCTYPE html><p>r</p>"), 0o600); err != nil {
		t.Fatal(err)
	}
	pageJSON, _ := json.Marshal(page)
	r := runMCP(t, sock,
		call(1, "notice_post", `{"title":"R","html_file":`+string(pageJSON)+`}`),
		call(2, "notice_post", `{"title":"R","body":"a","html":"<p/>"}`),
		call(3, "notice_post", `{}`),
		call(4, "notice_post", `{"title":"t","actions":[{"id":"a","label":"A","effect":"rm -rf"}]}`),
		call(5, "notice_post", `{"title":"t","actions":"[{\"id\":\"a\",\"label\":\"A\"}]"}`),
		call(6, "notice_post", `{"title":"t","project":"web"}`),
	)
	if text, isErr := toolText(t, r["1"]); isErr {
		t.Fatalf("%q", text)
	}
	for _, id := range []string{"2", "3", "4"} {
		if text, isErr := toolText(t, r[id]); !isErr {
			t.Errorf("call %s must be refused, got %q", id, text)
		}
	}
	if text, isErr := toolText(t, r["5"]); isErr {
		t.Fatalf("actions as a JSON string must be accepted: %q", text)
	}
	if text, isErr := toolText(t, r["6"]); !isErr || !strings.Contains(text, "web (k1)") {
		t.Fatalf("ambiguous: %q", text)
	}
	posts := 0
	for _, c := range calls() {
		if c["method"] == "notice.post" {
			posts++
		}
	}
	if posts != 3 {
		t.Fatalf("only the valid posts reach the daemon, got %d", posts)
	}
	var first map[string]any
	for _, c := range calls() {
		// The server runs tool calls concurrently, so find the html_file post by what it carried.
		if p, _ := c["params"].(map[string]any); c["method"] == "notice.post" && p["title"] == "R" {
			first = p
		}
	}
	if first["html"] != "<!DOCTYPE html><p>r</p>" || first["body"] != nil {
		t.Fatalf("html_file: %v", first)
	}
}

func TestNoticeListToolSendsTheFilters(t *testing.T) {
	sock, calls := noticeDaemon(t)
	r := runMCP(t, sock, call(1, "notice_list", `{"all":true,"unread":true,"limit":900}`))
	if text, isErr := toolText(t, r["1"]); isErr {
		t.Fatalf("%q", text)
	}
	p := paramsOf(calls(), "notice.list")
	if p["all"] != true || p["unread"] != true || p["limit"] != float64(500) || p["project"] != nil {
		t.Fatalf("params %v", p)
	}
}

func TestNoticePostToolAsksAQuestionAndWaitsForTheAnswer(t *testing.T) {
	sock, calls := noticeDaemon(t)
	r := runMCP(t, sock, call(1, "notice_post",
		`{"title":"Which database?","question":{"options":[{"id":"pg","label":"Postgres"},{"id":"sqlite","label":"SQLite"}],"recommended":"pg","free_text":true},"wait_seconds":30}`))
	text, isErr := toolText(t, r["1"])
	if isErr || !strings.Contains(text, `"choices":["pg"]`) || !strings.Contains(text, `"posted":`) {
		t.Fatalf("%q", text)
	}
	p := paramsOf(calls(), "notice.post")
	q, _ := p["question"].(map[string]any)
	rec, _ := q["recommended"].([]any)
	if p["kind"] != "action" || q["freeText"] != true || len(rec) != 1 || rec[0] != "pg" {
		t.Fatalf("params %v", p)
	}
	w := paramsOf(calls(), "notice.waitAction")
	if w["id"] != "n-1" || w["timeoutMs"] != float64(30000) {
		t.Fatalf("wait %v", w)
	}
}

func TestNoticePostTool_QuestionIsAProtocolRoundWithTheSameShape(t *testing.T) {
	sock, calls := noticeDaemon(t)
	f := newFakePQ(t, func(m string, p map[string]any) (any, map[string]any) {
		if m == "question.wait" {
			return answered([]string{"pg"}, nil), nil
		}
		return map[string]any{"id": "q_abcdefghijklmnop", "state": "open"}, nil
	})
	r := runMCPEnv(t, sock, f.env("tok"), call(1, "notice_post",
		`{"title":"Which database?","question":{"options":[{"id":"pg","label":"Postgres"},{"id":"sqlite","label":"SQLite"}],"recommended":"pg"},"wait_seconds":30}`))
	text, isErr := toolText(t, r["1"])
	if isErr || !strings.Contains(text, `"labels":["Postgres"]`) || !strings.Contains(text, `"id":"q_abcdefghijklmnop"`) ||
		!strings.Contains(text, `"actionId":"answer"`) {
		t.Fatalf("%q", text)
	}
	q := f.last("question.ask")["questions"].([]any)[0].(map[string]any)
	if q["kind"] != "choice" || f.last("question.wait")["timeout"] != float64(30) {
		t.Fatalf("ask %v", q)
	}
	for _, c := range calls() {
		if c["method"] == "notice.post" {
			t.Fatal("a question the protocol takes must not also be posted as a notice")
		}
	}
}

func TestNoticeWaitTool_RoundIdWaitsThroughTheProtocol(t *testing.T) {
	sock, calls := noticeDaemon(t)
	state := "open"
	f := newFakePQ(t, func(m string, p map[string]any) (any, map[string]any) {
		if state == "open" {
			return map[string]any{"id": "q_abcdefghijklmnop", "state": "open"}, nil
		}
		return map[string]any{"id": "q_abcdefghijklmnop", "state": state}, nil
	})
	r := runMCPEnv(t, sock, f.env("tok"), call(1, "notice_wait", `{"id":"q_abcdefghijklmnop","wait_seconds":5}`))
	if text, isErr := toolText(t, r["1"]); isErr || text != `{"timedOut":true}` {
		t.Fatalf("%q", text)
	}
	state = "dismissed"
	r = runMCPEnv(t, sock, f.env("tok"), call(2, "notice_wait", `{"id":"q_abcdefghijklmnop"}`))
	if text, isErr := toolText(t, r["2"]); !isErr || !strings.Contains(text, "dismissed") {
		t.Fatalf("%q", text)
	}
	if len(calls()) != 0 {
		t.Fatalf("daemon called: %v", calls())
	}
}

func TestNoticePostTool_FallsBackWhenTheProtocolIsMissingOrTheCallNamesAHost(t *testing.T) {
	sock, calls := noticeDaemon(t)
	f := newFakePQ(t, func(string, map[string]any) (any, map[string]any) {
		t.Error("the protocol must not be asked")
		return nil, nil
	})
	q := `"title":"Which?","question":{"options":[{"id":"pg","label":"Postgres"}]}`
	// No endpoint in the environment: the daemon's notice.
	runMCPEnv(t, sock, func(string) string { return "" }, call(1, "notice_post", `{`+q+`}`))
	// A token the endpoint refuses: the daemon's notice.
	f2 := newFakePQ(t, func(string, map[string]any) (any, map[string]any) { return nil, nil })
	runMCPEnv(t, sock, f2.env("wrong"), call(2, "notice_post", `{`+q+`}`))
	// Another host: never this terminal's endpoint.
	runMCPEnv(t, sock, f.env("tok"), call(3, "notice_post", `{`+q+`,"host":"wsl://x"}`))
	n := 0
	for _, c := range calls() {
		if c["method"] == "notice.post" {
			n++
		}
	}
	if n != 3 {
		t.Fatalf("notice.post calls = %d, want 3", n)
	}
}

func TestNoticePostTool_OptionPreviewsAreSentAndKeepItAPost(t *testing.T) {
	// A preview is drawn inside its option's card in the window; the protocol round has no previews, so a
	// question that carries one is posted as a notice even where the protocol would take it.
	sock, calls := noticeDaemon(t)
	f := newFakePQ(t, func(m string, p map[string]any) (any, map[string]any) {
		return map[string]any{"id": "q_abcdefghijklmnop", "state": "open"}, nil
	})
	r := runMCPEnv(t, sock, f.env("tok"), call(1, "notice_post",
		`{"title":"Where should questions show?","question":{"options":[{"id":"bar","label":"Top bar","preview":"<b>? 3</b>"},{"id":"inbox","label":"Inbox","previewMarkdown":"`+"`Inbox (3)`"+`"}],"recommended":"bar"}}`))
	if text, isErr := toolText(t, r["1"]); isErr {
		t.Fatalf("%q", text)
	}
	f.mu.Lock()
	for _, req := range f.requests {
		if req["method"] == "question.ask" {
			f.mu.Unlock()
			t.Fatal("a question with previews must not be asked as a protocol round")
		}
	}
	f.mu.Unlock()
	q, _ := paramsOf(calls(), "notice.post")["question"].(map[string]any)
	opts, _ := q["options"].([]any)
	if len(opts) != 2 {
		t.Fatalf("question %v", q)
	}
	first, _ := opts[0].(map[string]any)
	second, _ := opts[1].(map[string]any)
	if first["preview"] != "<b>? 3</b>" || second["previewMarkdown"] != "`Inbox (3)`" || second["preview"] != nil {
		t.Fatalf("options %v", opts)
	}
}

func TestNoticePostTool_RefusesAnOversizedPreviewUnsent(t *testing.T) {
	sock, calls := noticeDaemon(t)
	big := strings.Repeat("x", noticeMaxPreview+1)
	r := runMCP(t, sock, call(1, "notice_post",
		`{"title":"Pick","question":{"options":[{"id":"a","label":"A","preview":"`+big+`"},{"id":"b","label":"B"}]}}`))
	if text, isErr := toolText(t, r["1"]); !isErr || !strings.Contains(text, "preview") {
		t.Fatalf("%q", text)
	}
	for _, c := range calls() {
		if c["method"] == "notice.post" {
			t.Fatal("an invalid question must not be sent")
		}
	}
}

func TestNoticeQuestion_AFieldItDoesNotHaveIsRefused_NamingTheRightOne(t *testing.T) {
	for bad, want := range map[string]string{
		`{"optional":true}`:    "interview_ask (required: false)",
		`{"required":false}`:   "interview_ask (required: false)",
		`{"choices":[]}`:       `use "options"`,
		`{"Free_Text":false}`:  `use "free_text"`,
		`{"recomended":"a"}`:   `use "recommended"`,
		`{"title":"Ship it?"}`: "the notice's own title",
		`{"colour":"red"}`:     "it takes options, recommended, multiple, free_text, files",
		`{"accept":[".pdf"]}`:  `use "files"`,
	} {
		var q map[string]any
		if err := json.Unmarshal([]byte(bad), &q); err != nil {
			t.Fatal(err)
		}
		if _, err := questionArg(q); err == nil || !strings.Contains(err.Error(), want) {
			t.Errorf("%s: want an error saying %s, got %v", bad, want, err)
		}
	}
	q := map[string]any{"options": []any{map[string]any{"id": "a", "label": "A"}}, "recommended": "a", "multiple": false, "free_text": true}
	if _, err := questionArg(q); err != nil {
		t.Errorf("its own fields: %v", err)
	}
}
