package main

import (
	"bytes"
	"strings"
	"sync"
	"testing"
)

// `op start --template` sends only the name and the task: the words after the flags are the task,
// joined, and everything after `--` is task text even when it looks like a flag.
func TestParseStartArgsTemplateTakesTheTask(t *testing.T) {
	o, err := parseStartArgs([]string{"--template", "reviewer", "--name", "rev1", "--cwd", "/r", "Review src/x.rs.", "Read-only."})
	if err != nil {
		t.Fatal(err)
	}
	if o.template != "reviewer" || o.title != "rev1" || o.cwd != "/r" || o.task != "Review src/x.rs. Read-only." || len(o.command) != 0 {
		t.Fatalf("got %+v", o)
	}
	o, err = parseStartArgs([]string{"--template=reviewer", "--", "--check", "$(id)", "\"q\""})
	if err != nil || o.task != `--check $(id) "q"` {
		t.Fatalf("task after --: %q %v", o.task, err)
	}
	if o, err = parseStartArgs([]string{"--template", "reviewer"}); err != nil || o.task != "" {
		t.Fatalf("a template needs no task: %+v %v", o, err)
	}
	if _, err := parseStartArgs([]string{"--template", "reviewer", "--bogus", "x"}); err == nil {
		t.Fatal("an unknown flag before the task must be refused")
	}
	// Without a template a bare word is still an error: the command goes after --.
	if _, err := parseStartArgs([]string{"--name", "x", "make"}); err == nil {
		t.Fatal("a command without -- must be refused")
	}
}

func TestStartSpawnWithATemplateSendsNameAndTaskNotACommand(t *testing.T) {
	var mu sync.Mutex
	var spawn map[string]any
	sock := serveMany(t, func(req map[string]any) []string {
		switch req["method"].(string) {
		case "sm.connect":
			return reply(req, `{"sessionManagerId":"sm1"}`)
		case "process.spawn":
			mu.Lock()
			spawn = req["params"].(map[string]any)
			mu.Unlock()
			return reply(req, `{"processId":"p9","template":"reviewer"}`)
		}
		return reply(req, `{}`)
	})
	c, err := Connect(sock)
	if err != nil {
		t.Fatal(err)
	}
	defer c.Close()
	task := "line one\nsay \"hi\" $(rm -rf /)"
	op, pid, err := startSpawn(c, spawnSpec{template: "reviewer", task: task, title: "rev"})
	if err != nil || op != "op-p9" || pid != "p9" {
		t.Fatalf("%s %s %v", op, pid, err)
	}
	mu.Lock()
	defer mu.Unlock()
	if spawn["template"] != "reviewer" || spawn["task"] != task || spawn["title"] != "rev" {
		t.Fatalf("spawn params %v", spawn)
	}
	if _, has := spawn["command"]; has {
		t.Fatalf("a template spawn must not send a command: %v", spawn)
	}
}

func TestMCPRunCommandAndTemplatesList(t *testing.T) {
	var mu sync.Mutex
	var spawn map[string]any
	sock := serveMany(t, func(req map[string]any) []string {
		switch req["method"].(string) {
		case "sm.connect":
			return reply(req, `{"sessionManagerId":"sm1"}`)
		case "process.spawn":
			mu.Lock()
			spawn = req["params"].(map[string]any)
			mu.Unlock()
			return reply(req, `{"processId":"p5"}`)
		case "template.list":
			return reply(req, `{"directory":"/d","templates":[{"name":"reviewer","description":"Read-only","command":["claude"]}],"problems":[]}`)
		}
		return reply(req, `{}`)
	})
	r := runMCP(t, sock,
		call(1, "run_command", `{"template":"reviewer","task":"Review a b","name":"r1"}`),
		call(2, "templates_list", `{}`),
		call(3, "run_command", `{"template":"reviewer","command":["x"]}`),
		call(4, "run_command", `{}`),
	)
	if text, isErr := toolText(t, r["1"]); isErr || !strings.Contains(text, `"operationId":"op-p5"`) {
		t.Fatalf("run_command: %q %v", text, isErr)
	}
	if text, isErr := toolText(t, r["2"]); isErr || !strings.Contains(text, `"name":"reviewer"`) {
		t.Fatalf("templates_list: %q %v", text, isErr)
	}
	if _, isErr := toolText(t, r["3"]); !isErr {
		t.Fatal("command and template together must be refused")
	}
	if _, isErr := toolText(t, r["4"]); !isErr {
		t.Fatal("neither command nor template must be refused")
	}
	mu.Lock()
	defer mu.Unlock()
	if spawn["template"] != "reviewer" || spawn["task"] != "Review a b" || spawn["title"] != "r1" {
		t.Fatalf("spawn %v", spawn)
	}
}

func TestMCPTerminalSplitWithATemplateOpensAPaneBesideTheCaller(t *testing.T) {
	t.Setenv("TMUX_PANE", "%4")
	var mu sync.Mutex
	var split map[string]any
	sock := serveMany(t, func(req map[string]any) []string {
		if req["method"] == "pane.split" {
			mu.Lock()
			split = req["params"].(map[string]any)
			mu.Unlock()
			return reply(req, `{"paneId":"%5","processId":"p6"}`)
		}
		return reply(req, `{}`)
	})
	r := runMCP(t, sock, call(1, "terminal_split", `{"template":"reviewer","task":"look","down":true}`))
	if text, isErr := toolText(t, r["1"]); isErr || !strings.Contains(text, `"processId":"p6"`) {
		t.Fatalf("terminal_split: %q %v", text, isErr)
	}
	mu.Lock()
	defer mu.Unlock()
	if split["target"] != "%4" || split["caller"] != "%4" || split["template"] != "reviewer" || split["task"] != "look" || split["dir"] != "v" {
		t.Fatalf("pane.split params %v", split)
	}
}

func TestTemplateSplitParamsNeedsAPane(t *testing.T) {
	if _, err := templateSplitParams("", "reviewer", "t", "", "", false); err == nil || !strings.Contains(err.Error(), "op start --template") {
		t.Fatalf("outside a terminal it must point at op start: %v", err)
	}
	p, err := templateSplitParams("%1", "reviewer", "", "", "", false)
	if err != nil || p["dir"] != "h" {
		t.Fatalf("%v %v", p, err)
	}
	if _, has := p["task"]; has {
		t.Fatal("an empty task is not sent")
	}
	if !hasTemplateFlag([]string{"--name", "x", "--template=r"}) || hasTemplateFlag([]string{"--", "--template", "r"}) {
		t.Fatal("hasTemplateFlag reads only our own flags")
	}
}

func TestPrintTemplatesTableAndProblems(t *testing.T) {
	var out, errOut bytes.Buffer
	printTemplates(&out, &errOut, templateListing{
		Directory: "/d",
		Templates: []templateSummary{{Name: "reviewer", Description: "Read-only\nreview", Command: []string{"claude", "{task}"}}},
		Problems:  []templateProblem{{Name: "broken", File: "broken.kdl", Reason: "'command' is required"}},
	})
	if !strings.Contains(out.String(), "NAME") || !strings.Contains(out.String(), "reviewer") ||
		!strings.Contains(out.String(), "Read-only review") || !strings.Contains(out.String(), "claude {task}") {
		t.Fatalf("table:\n%s", out.String())
	}
	if !strings.Contains(errOut.String(), "broken.kdl not usable: 'command' is required") {
		t.Fatalf("problems: %q", errOut.String())
	}
	out.Reset()
	printTemplates(&out, &errOut, templateListing{Directory: "/d"})
	if !strings.Contains(out.String(), "No templates in /d") {
		t.Fatalf("empty: %q", out.String())
	}
}
