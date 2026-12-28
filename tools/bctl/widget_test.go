package main

import (
	"bytes"
	"encoding/json"
	"errors"
	"strings"
	"testing"
)

const incidentsDoc = `{"kind":"table","columns":[{"key":"msg","label":"Message"}],"rows":[{"id":"i1","status":"error","cells":{"msg":"boom"}}]}`

func runWidgetTest(t *testing.T, c *fakeCaller, stdin string, files map[string]string, args ...string) (int, string, string) {
	t.Helper()
	var out, errOut bytes.Buffer
	readFile := func(p string) ([]byte, error) {
		if s, ok := files[p]; ok {
			return []byte(s), nil
		}
		return nil, errors.New("open " + p + ": no such file")
	}
	code := runWidget(c, args[0], args[1:], func() (string, error) { return stdin, nil }, readFile, &out, &errOut)
	return code, out.String(), errOut.String()
}

func TestWidgetPublishReadsTheDocumentFromStdin_AndPublishesAsTheTerminal(t *testing.T) {
	c := &fakeCaller{}
	code, _, errOut := runWidgetTest(t, c, incidentsDoc, nil, "publish", "agnt.incidents", "--json", "-")
	if code != 0 {
		t.Fatalf("exit %d: %s", code, errOut)
	}
	p := c.last("surface.publish")
	doc, _ := p["document"].(map[string]any)
	if p["name"] != "agnt.incidents" || p["as"] != "" || p["carrier"] != "rpc" || doc["kind"] != "table" {
		t.Fatalf("params %v", p)
	}
}

func TestWidgetPublishTakesTheDocumentInlineOrFromAFile(t *testing.T) {
	c := &fakeCaller{}
	if code, _, e := runWidgetTest(t, c, "", nil, "publish", "w", "--json", `{"kind":"list","items":[{"label":"a"}]}`); code != 0 {
		t.Fatalf("inline: %s", e)
	}
	if doc, _ := c.last("surface.publish")["document"].(map[string]any); doc["kind"] != "list" {
		t.Fatalf("inline doc %v", doc)
	}
	if code, _, e := runWidgetTest(t, c, "", map[string]string{"/work/w.json": incidentsDoc}, "publish", "w", "--file", "/work/w.json"); code != 0 {
		t.Fatalf("file: %s", e)
	}
	if doc, _ := c.last("surface.publish")["document"].(map[string]any); doc["kind"] != "table" {
		t.Fatalf("file doc %v", doc)
	}
}

func TestWidgetPublishRefusesBeforeCallingTheDaemon(t *testing.T) {
	for _, args := range [][]string{
		{"publish", "w"}, // no document
		{"publish", "w", "--json", "{}", "--file", "x.json"}, // both
		{"publish", "--json", "{}"},                          // no name
		{"publish", "w", "--json", "{not json"},              // bad JSON
		{"publish", "w", "--file", "/missing.json"},          // unreadable file
	} {
		c := &fakeCaller{}
		code, _, errOut := runWidgetTest(t, c, "", nil, args...)
		if code != 1 || errOut == "" || len(c.calls) != 0 {
			t.Errorf("%v: exit %d, err %q, calls %d", args, code, errOut, len(c.calls))
		}
	}
}

func TestWidgetPublishPrintsTheDaemonsReason(t *testing.T) {
	c := &fakeCaller{answers: map[string][]string{
		"surface.publish": {`ERR:row 1: status must be one of ok, info, warn, error, muted|{"reason":"bad-document"}`},
	}}
	code, _, errOut := runWidgetTest(t, c, "", nil, "publish", "w", "--json", incidentsDoc)
	if code != 1 || !strings.Contains(errOut, "status must be one of") {
		t.Fatalf("exit %d, %q", code, errOut)
	}
}

func TestWidgetPublishFromAPrompt_SaysWhetherAWindowShowsIt(t *testing.T) {
	c := &fakeCaller{answers: map[string][]string{"surface.publish": {`{"surface":{"id":"tbl"},"window":false}`}}}
	code, out, e := runWidgetTest(t, c, incidentsDoc, nil, "publish", "tbl", "--json", "-", "--prompt")
	if code != 0 || out != `{"state":"published","window":false}`+"\n" || c.last("surface.publish")["carrier"] != "prompt" {
		t.Fatalf("exit %d %q %q", code, out, e)
	}
}

func TestWidgetRemoveClosesYourWidget(t *testing.T) {
	c := &fakeCaller{}
	if code, _, e := runWidgetTest(t, c, "", nil, "remove", "agnt.incidents"); code != 0 {
		t.Fatal(e)
	}
	if p := c.last("surface.close"); p["id"] != "agnt.incidents" || p["as"] != "" || p["ownerProcessId"] != nil {
		t.Fatalf("params %v", p)
	}
}

func TestWidgetListShowsOnlyPublishedWidgets(t *testing.T) {
	c := &fakeCaller{answers: map[string][]string{
		"surface.list": {`{"surfaces":[{"id":"note","published":false},{"id":"agnt.incidents","published":true}]}`},
	}}
	code, out, e := runWidgetTest(t, c, "", nil, "list")
	if code != 0 {
		t.Fatal(e)
	}
	var reply struct {
		Widgets []map[string]any `json:"widgets"`
	}
	if err := json.Unmarshal([]byte(out), &reply); err != nil || len(reply.Widgets) != 1 || reply.Widgets[0]["id"] != "agnt.incidents" {
		t.Fatalf("%q", out)
	}
}

func TestWidgetSubcommandsAreTheOnlyWordsThatLeaveWidgetGet(t *testing.T) {
	for _, w := range []string{"publish", "pick", "remove", "list"} {
		if !widgetSubcommands[w] {
			t.Errorf("%s is not a widget subcommand", w)
		}
	}
	if widgetSubcommands["w-1234"] {
		t.Error("a widget id must still read through widget.get")
	}
}

func TestWidgetMCPToolsAreListed_AndPublishThroughTheDaemon(t *testing.T) {
	names := map[string]bool{}
	for _, tool := range mcpTools() {
		names[tool.Name] = true
	}
	for _, want := range []string{"widget_publish", "widget_remove"} {
		if !names[want] {
			t.Errorf("missing tool %s", want)
		}
	}

	sock, calls := surfaceDaemon(t, "")
	r := runMCP(t, sock, call(1, "widget_publish", `{"name":"agnt.procs","document":"{\"kind\":\"list\",\"items\":[{\"label\":\"dev\"}]}"}`))
	if text, isErr := toolText(t, r["1"]); isErr {
		t.Fatalf("%q", text)
	}
	p := paramsOf(calls(), "surface.publish")
	doc, _ := p["document"].(map[string]any)
	if p["name"] != "agnt.procs" || p["carrier"] != "mcp" || p["as"] != "" || doc["kind"] != "list" {
		t.Fatalf("params %v", p)
	}

	runMCP(t, sock, call(2, "widget_remove", `{"name":"agnt.procs"}`))
	if p := paramsOf(calls(), "surface.close"); p["id"] != "agnt.procs" {
		t.Fatalf("close params %v", p)
	}
}
