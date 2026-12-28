package main

import (
	"bytes"
	"encoding/json"
	"strings"
	"testing"
)

// fakeCaller answers each method from a script and records what it was asked, in order.
type fakeCaller struct {
	answers map[string][]string
	calls   []struct {
		method string
		params map[string]any
	}
}

func (f *fakeCaller) Call(method string, params any) (json.RawMessage, error) {
	b, _ := json.Marshal(params)
	var p map[string]any
	_ = json.Unmarshal(b, &p)
	f.calls = append(f.calls, struct {
		method string
		params map[string]any
	}{method, p})
	q := f.answers[method]
	if len(q) == 0 {
		return json.RawMessage(`{}`), nil
	}
	a := q[0]
	if len(q) > 1 {
		f.answers[method] = q[1:]
	}
	if strings.HasPrefix(a, "ERR:") {
		// "ERR:<message>[|<data json>]" is the daemon's error reply, as the real client returns it.
		msg, data, _ := strings.Cut(strings.TrimPrefix(a, "ERR:"), "|")
		return nil, &RPCError{Code: -32602, Message: msg, Data: json.RawMessage(data)}
	}
	return json.RawMessage(a), nil
}

func (f *fakeCaller) last(method string) map[string]any {
	for i := len(f.calls) - 1; i >= 0; i-- {
		if f.calls[i].method == method {
			return f.calls[i].params
		}
	}
	return nil
}

func runSurfaceTest(t *testing.T, c *fakeCaller, stdin string, args ...string) (int, string, string) {
	t.Helper()
	var out, errOut bytes.Buffer
	code := runSurface(c, args[0], args[1:], false, func() (string, error) { return stdin, nil }, &out, &errOut)
	return code, out.String(), errOut.String()
}

func TestSurfacePinReadsStdinAndPinsAsTheTerminal(t *testing.T) {
	c := &fakeCaller{}
	code, _, errOut := runSurfaceTest(t, c, "**green**", "pin", "-", "--title", "CI")
	if code != 0 {
		t.Fatalf("exit %d: %s", code, errOut)
	}
	p := c.last("surface.post")
	data, _ := p["data"].(map[string]any)
	if p["as"] != "" || p["placement"] != "pinned" || p["id"] != "note" || data["markdown"] != "**green**" || p["title"] != "CI" {
		t.Fatalf("params %v", p)
	}
}

func TestSurfacePost_KeepsAnAnsweredPageOnlyForAStatedReason(t *testing.T) {
	for _, keep := range []string{"", "You compare it tomorrow"} {
		args := []string{"post", "p", "--kind", "frame", "--data", `{"html":"x"}`}
		if keep != "" {
			args = append(args, "--keep", keep)
		}
		c := &fakeCaller{}
		if code, _, errOut := runSurfaceTest(t, c, "", args...); code != 0 {
			t.Fatalf("exit %d: %s", code, errOut)
		}
		if got, has := c.last("surface.post")["keep"]; has != (keep != "") || (has && got != keep) {
			t.Fatalf("keep %q sent as %v", keep, got)
		}
	}
}

func TestSurfacePostRefusesDataThatIsNotJSON(t *testing.T) {
	c := &fakeCaller{}
	code, _, errOut := runSurfaceTest(t, c, "", "post", "t", "--kind", "table", "--data", "{rows")
	if code != 1 || !strings.Contains(errOut, "must be JSON") || len(c.calls) != 0 {
		t.Fatalf("exit %d %q calls=%d", code, errOut, len(c.calls))
	}
}

func TestSurfaceAsk_EndsWithTheUsersOwnWords_AndKeepsStdoutToTheChoice(t *testing.T) {
	ask := func(event string, flags ...string) (*fakeCaller, string, string) {
		c := &fakeCaller{answers: map[string][]string{"surface.waitEvent": {`{"events":[]}`, `{"events":[` + event + `]}`}}}
		code, out, errOut := runSurfaceTest(t, c, "", append([]string{"ask", "q", "Ship it?"}, flags...)...)
		if code != 0 {
			t.Fatalf("exit %d %q", code, errOut)
		}
		return c, out, errOut
	}
	c, out, errOut := ask(`{"type":"action","surfaceId":"q","actionId":"approve","values":{"comment":"after lunch"}}`)
	if out != "approve\n" || !strings.Contains(errOut, "comment: after lunch") {
		t.Fatalf("out %q err %q", out, errOut)
	}
	post := c.last("surface.post")
	data, _ := post["data"].(map[string]any)
	if fields, _ := data["fields"].([]any); post["kind"] != "form" || data["markdown"] != "Ship it?" || len(fields) != 1 {
		t.Fatalf("post %v", post)
	}
	if _, out, _ = ask(`{"type":"action","surfaceId":"q","actionId":"own-words","values":{"comment":"neither"}}`); out != "own-words\nneither\n" {
		t.Fatalf("words alone: out %q", out)
	}
	if c, _, _ = ask(`{"type":"action","surfaceId":"q","actionId":"approve"}`, "--no-comment"); c.last("surface.post")["kind"] != "markdown" {
		t.Fatalf("--no-comment: %v", c.last("surface.post"))
	}
}

func TestSurfaceAsk_SaysTheWordsOfAnAnswerNobodyRead(t *testing.T) {
	c := &fakeCaller{answers: map[string][]string{"surface.waitEvent": {
		`{"events":[{"type":"action","surfaceId":"q","actionId":"own-words","values":{"comment":"ask me tomorrow"}}]}`,
		`{"events":[{"type":"action","surfaceId":"q","actionId":"approve"}]}`}}}
	code, out, errOut := runSurfaceTest(t, c, "", "ask", "q", "Ship it?")
	if code != 0 || out != "approve\n" || !strings.Contains(errOut, "earlier comment: ask me tomorrow") {
		t.Fatalf("exit %d out %q err %q", code, out, errOut)
	}
}

func TestWithOwnWords_LeavesAFormThatEndsOpen_AndOtherKinds(t *testing.T) {
	for _, p := range []map[string]any{
		{"kind": "form", "data": map[string]any{"fields": []any{map[string]any{"name": "why", "type": "textarea"}}}},
		{"kind": "table", "data": map[string]any{"rows": []any{}}},
	} {
		before, _ := json.Marshal(p)
		withOwnWords(p)
		if after, _ := json.Marshal(p); string(after) != string(before) {
			t.Fatalf("%s became %s", before, after)
		}
	}
	p := map[string]any{"kind": "form", "data": map[string]any{"fields": []any{map[string]any{"name": "n", "type": "number"}}}}
	withOwnWords(p)
	if f := p["data"].(map[string]any)["fields"].([]any); len(f) != 2 || len(p["actions"].([]any)) != 1 {
		t.Fatalf("%v", p)
	}
}

func TestWithOwnWords_LeavesTheAskersActionsAsTheyAre(t *testing.T) {
	of := func(n int, id string) map[string]any {
		var actions []any
		for range n {
			actions = append(actions, map[string]any{"id": id, "label": "Discuss"})
		}
		p := map[string]any{"kind": "markdown", "data": map[string]any{"markdown": "?"}, "actions": actions}
		withOwnWords(p)
		return p
	}
	// A choice called "comment" is the asker's own; the words sent alone have an id of theirs.
	if a := of(1, "comment")["actions"].([]any); len(a) != 2 || a[1].(map[string]any)["id"] != ownWordsAlone {
		t.Fatalf("%v", a)
	}
	// An action of the asker's own called "own-words" would be taken for BeagleTerm's: that question stays as it was asked.
	if p := of(1, ownWordsAlone); p["kind"] != "markdown" || len(p["actions"].([]any)) != 1 {
		t.Fatalf("%v", p)
	}
	// A form that already asks for a comment as its last field gets the button, not a second field.
	p := map[string]any{"kind": "form", "data": map[string]any{"fields": []any{map[string]any{"name": ownWords, "type": "textarea"}}}}
	if withOwnWords(p); len(p["actions"].([]any)) != 1 || len(p["data"].(map[string]any)["fields"].([]any)) != 1 {
		t.Fatalf("%v", p)
	}
	// The daemon refuses a seventeenth action: the field stays, the button is left out.
	if p := of(maxSurfaceActions, "x"); len(p["actions"].([]any)) != maxSurfaceActions || p["kind"] != "form" {
		t.Fatalf("%v", p)
	}
}

func TestSurfaceAskWithChoicesAndAComment_PrintsTheAnswerAndTheComment(t *testing.T) {
	c := &fakeCaller{answers: map[string][]string{
		"surface.waitEvent": {`{"events":[]}`, `{"events":[{"type":"action","surfaceId":"q","actionId":"b","values":{"comment":"because"}}]}`},
	}}
	code, out, errOut := runSurfaceTest(t, c, "", "ask", "q", "Which?", "--choice", "a=Alpha", "--choice", "b=Beta", "--comment", "--wait", "30")
	if code != 0 || out != "b\nbecause\n" {
		t.Fatalf("exit %d out %q err %q", code, out, errOut)
	}
	post := c.last("surface.post")
	actions, _ := post["actions"].([]any)
	if post["kind"] != "form" || len(actions) != 3 {
		t.Fatalf("post %v", post)
	}
	if first, _ := actions[0].(map[string]any); first["style"] != "primary" || first["label"] != "Alpha" {
		t.Fatalf("first action %v", actions[0])
	}
	if w := c.last("surface.waitEvent")["waitMs"]; w != float64(30000) {
		t.Fatalf("waitMs %v", w)
	}
}

func TestSurfaceAskExitCodes(t *testing.T) {
	for _, tc := range []struct {
		reply string
		code  int
	}{
		{`{"events":[]}`, exitTimedOut},
		{`{"events":[{"type":"dismissed","surfaceId":"q","actionId":null}]}`, exitDismissed},
		{`{"events":[{"type":"action","surfaceId":"q","actionId":"approve"}]}`, 0},
	} {
		c := &fakeCaller{answers: map[string][]string{"surface.waitEvent": {`{"events":[]}`, tc.reply}}}
		if code, _, _ := runSurfaceTest(t, c, "", "ask", "q", "ok?"); code != tc.code {
			t.Errorf("%s: exit %d, want %d", tc.reply, code, tc.code)
		}
	}
}

// The CLI refuses nothing about identity itself: an --as goes to the daemon as a claim, and the
// daemon's refusal (a caller outside every terminal, or one naming another) is printed and fails.
func TestSurfaceIdentityIsTheDaemonsToRefuse(t *testing.T) {
	c := &fakeCaller{}
	if code, _, _ := runSurfaceTest(t, c, "", "close", "x", "--as", "p9"); code != 0 || c.last("surface.close")["as"] != "p9" {
		t.Fatalf("exit %d", code)
	}
	c = &fakeCaller{answers: map[string][]string{"surface.post": {"ERR:This client is not a BeagleTerm terminal"}}}
	if code, _, errOut := runSurfaceTest(t, c, "", "pin", "x"); code != 1 || !strings.Contains(errOut, "not a BeagleTerm terminal") {
		t.Fatalf("exit %d %q", code, errOut)
	}
}

func TestSurfaceRefusalIsReported(t *testing.T) {
	c := &fakeCaller{answers: map[string][]string{"surface.post": {"ERR:Too many surfaces"}}}
	code, _, errOut := runSurfaceTest(t, c, "", "pin", "x")
	if code != 1 || !strings.Contains(errOut, "Too many surfaces") {
		t.Fatalf("exit %d %q", code, errOut)
	}
}
