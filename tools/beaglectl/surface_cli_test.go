package main

import (
	"bytes"
	"encoding/json"
	"errors"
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
		return nil, errors.New(strings.TrimPrefix(a, "ERR:"))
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

func runSurfaceTest(t *testing.T, c *fakeCaller, env map[string]string, stdin string, args ...string) (int, string, string) {
	t.Helper()
	var out, errOut bytes.Buffer
	code := runSurface(c, args[0], args[1:], false, false, func(k string) string { return env[k] },
		func() (string, error) { return stdin, nil }, &out, &errOut)
	return code, out.String(), errOut.String()
}

var inTerminal = map[string]string{"BEAGLE_PROCESS_ID": "p1"}

func TestSurfacePinReadsStdinAndPinsAsTheTerminal(t *testing.T) {
	c := &fakeCaller{}
	code, _, errOut := runSurfaceTest(t, c, inTerminal, "**green**", "pin", "-", "--title", "CI")
	if code != 0 {
		t.Fatalf("exit %d: %s", code, errOut)
	}
	p := c.last("surface.post")
	data, _ := p["data"].(map[string]any)
	if p["as"] != "p1" || p["placement"] != "pinned" || p["id"] != "note" || data["markdown"] != "**green**" || p["title"] != "CI" {
		t.Fatalf("params %v", p)
	}
}

func TestSurfacePostRefusesDataThatIsNotJSON(t *testing.T) {
	c := &fakeCaller{}
	code, _, errOut := runSurfaceTest(t, c, inTerminal, "", "post", "t", "--kind", "table", "--data", "{rows")
	if code != 1 || !strings.Contains(errOut, "must be JSON") || len(c.calls) != 0 {
		t.Fatalf("exit %d %q calls=%d", code, errOut, len(c.calls))
	}
}

func TestSurfaceAskWithChoicesAndAComment_PrintsTheAnswerAndTheComment(t *testing.T) {
	c := &fakeCaller{answers: map[string][]string{
		"surface.waitEvent": {`{"events":[]}`, `{"events":[{"type":"action","surfaceId":"q","actionId":"b","values":{"comment":"because"}}]}`},
	}}
	code, out, errOut := runSurfaceTest(t, c, inTerminal, "", "ask", "q", "Which?", "--choice", "a=Alpha", "--choice", "b=Beta", "--comment", "--wait", "30")
	if code != 0 || out != "b\nbecause\n" {
		t.Fatalf("exit %d out %q err %q", code, out, errOut)
	}
	post := c.last("surface.post")
	actions, _ := post["actions"].([]any)
	if post["kind"] != "form" || len(actions) != 2 {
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
		if code, _, _ := runSurfaceTest(t, c, inTerminal, "", "ask", "q", "ok?"); code != tc.code {
			t.Errorf("%s: exit %d, want %d", tc.reply, code, tc.code)
		}
	}
}

func TestSurfaceCommandsOutsideATerminalNeedAs(t *testing.T) {
	c := &fakeCaller{}
	if code, _, errOut := runSurfaceTest(t, c, map[string]string{}, "", "pin", "x"); code != 1 || !strings.Contains(errOut, "--as") {
		t.Fatalf("exit %d %q", code, errOut)
	}
	if code, _, _ := runSurfaceTest(t, c, map[string]string{}, "", "close", "x", "--as", "p9"); code != 0 || c.last("surface.close")["as"] != "p9" {
		t.Fatalf("exit %d", code)
	}
}

func TestSurfaceRefusalIsReported(t *testing.T) {
	c := &fakeCaller{answers: map[string][]string{"surface.post": {"ERR:Too many surfaces"}}}
	code, _, errOut := runSurfaceTest(t, c, inTerminal, "", "pin", "x")
	if code != 1 || !strings.Contains(errOut, "Too many surfaces") {
		t.Fatalf("exit %d %q", code, errOut)
	}
}
