package main

import (
	"os"
	"path/filepath"
	"strings"
	"testing"
)

func startCaller(found string, answers ...string) *sequenceCaller {
	// Every form first reads what an earlier one left behind, then waits for its own answer.
	var events []string
	for _, a := range answers {
		events = append(events, noEvents, a)
	}
	return &sequenceCaller{replies: map[string][]string{
		"start.found":       {found},
		"surface.post":      {`{}`},
		"surface.waitEvent": events,
		"action.result":     {`{"runId":"r1","run":{}}`},
	}}
}

func TestStartAgentOffersWhatIsInstalledAndOpensItInTheChosenFolder(t *testing.T) {
	folder, _ := filepath.EvalSymlinks(t.TempDir())
	c := startCaller(foundAgents("claude", "aider"), formAnswer("start", map[string]any{"agent": "aider", "folder": folder, "open": "A new desktop"}))
	h, _, errOut := newAgentHereT(t, c, map[string]string{})
	if code := h.startAgent(""); code != 0 {
		t.Fatalf("exit %d: %s", code, errOut)
	}
	md, fields := formOf(t, callsOf(c.calls, "surface.post")[0])
	if got := paramsJSON(t, map[string]any{"o": fields["agent"]["options"]}); got != `{"o":["claude","aider"]}` {
		t.Fatalf("offers %s", got)
	}
	// A computer's menu names no folder: home, not the directory the command happens to run in.
	if fields["agent"]["value"] != "claude" || fields["folder"]["value"] != h.home || fields["branch"] != nil {
		t.Fatalf("fields %v", fields)
	}
	if !strings.Contains(md, "- **The claude** (`claude`): ") || !strings.Contains(md, "- **The aider** (`aider`): ") || strings.Contains(md, "PowerShell") {
		t.Fatalf("list:\n%s", md)
	}
	res := callsOf(c.calls, "action.result")
	if len(res) != 1 {
		t.Fatalf("%d results", len(res))
	}
	open := res[0].Params["open"].(map[string]any)
	if got := paramsJSON(t, open); got != paramsJSON(t, map[string]any{"argv": []string{"aider"}, "cwd": folder, "placement": "desktop", "title": "aider · " + filepath.Base(folder)}) {
		t.Fatalf("opened %s", got)
	}
}

func TestStartAgentBeginsInTheFolderItWasChosenFrom(t *testing.T) {
	folder, _ := filepath.EvalSymlinks(t.TempDir())
	c := startCaller(foundAgents("codex"), formAnswer("cancel", nil))
	h, _, _ := newAgentHereT(t, c, map[string]string{"BEAGLE_ACTION_PATH": folder})
	if code := h.startAgent(""); code != 0 {
		t.Fatalf("cancel exits %d", code)
	}
	if _, fields := formOf(t, callsOf(c.calls, "surface.post")[0]); fields["folder"]["value"] != folder {
		t.Fatalf("folder %v", fields["folder"])
	}
	if len(callsOf(c.calls, "action.result")) != 0 {
		t.Fatal("a cancel starts nothing")
	}
}

// What cannot be done is said in the form, which keeps what was typed; nothing is started until it can.
func TestStartAgentAsksAgainForAFolderThatIsNotThereAndAPromptItCannotHandOver(t *testing.T) {
	folder, _ := filepath.EvalSymlinks(t.TempDir())
	file := filepath.Join(folder, "notes.txt")
	if err := os.WriteFile(file, nil, 0o600); err != nil {
		t.Fatal(err)
	}
	c := startCaller(foundAgents("codex", "aider"),
		formAnswer("start", map[string]any{"agent": "codex", "folder": file, "prompt": "tidy"}),
		formAnswer("start", map[string]any{"agent": "codex", "folder": "src/app", "prompt": "tidy"}),
		formAnswer("start", map[string]any{"agent": "aider", "folder": folder, "prompt": "tidy"}),
		formAnswer("start", map[string]any{"agent": "codex", "folder": folder, "prompt": "tidy"}))
	h, _, _ := newAgentHereT(t, c, map[string]string{})
	if code := h.startAgent(""); code != 0 {
		t.Fatalf("exit %d", code)
	}
	posts := callsOf(c.calls, "surface.post")
	if len(posts) != 4 {
		t.Fatalf("%d forms", len(posts))
	}
	for i, want := range []string{file, "src/app", "The aider"} {
		md, fields := formOf(t, posts[i+1])
		first, _, _ := strings.Cut(md, "\n")
		if !strings.HasPrefix(first, "**") || !strings.Contains(first, want) || fields["prompt"]["value"] != "tidy" {
			t.Errorf("form %d: %q, prompt %v", i+1, first, fields["prompt"]["value"])
		}
	}
	res := callsOf(c.calls, "action.result")
	if len(res) != 1 || !strings.Contains(paramsJSON(t, res[0].Params), `"argv":["codex","tidy"]`) {
		t.Fatalf("results %v", res)
	}
}

func TestStartAgentKnowsTheHomeFolder(t *testing.T) {
	h, _, _ := newAgentHereT(t, &sequenceCaller{}, nil)
	if err := os.Mkdir(filepath.Join(h.home, "src"), 0o700); err != nil {
		t.Fatal(err)
	}
	for typed, want := range map[string]string{"~": h.home, "~/src": filepath.Join(h.home, "src"), "~/none": "", "~other": "", "": ""} {
		if got := h.startFolder(typed); got != want {
			t.Errorf("startFolder(%q) = %q, want %q", typed, got, want)
		}
	}
}

// "Could not look" is not "there are none".
func TestStartAgentTellsNoneFromNotKnown(t *testing.T) {
	for name, c := range map[string]struct {
		found, says string
		code        int
	}{
		"none":     {foundAgents(), textNoneFound, 0},
		"failed":   {`{"runId":"s1","sources":[{"id":"agents","state":"failed"}]}`, textLookFailed, 1},
		"timedOut": {`{"runId":"s1","sources":[{"id":"agents","state":"timedOut"}]}`, textLookFailed, 1},
		"refused":  {`ERR:no`, textLookFailed, 1},
	} {
		d := startCaller(c.found)
		h, _, _ := newAgentHereT(t, d, map[string]string{})
		code := h.startAgent("")
		res := callsOf(d.calls, "action.result")
		if code != c.code || len(res) != 1 || res[0].Params["toast"] != c.says || len(callsOf(d.calls, "surface.post")) != 0 {
			t.Errorf("%s: exit %d, %v", name, code, res)
		}
	}
}

func TestStartAgentWaitsUntilTheAgentsHaveBeenLookedFor(t *testing.T) {
	c := startCaller("")
	c.replies["start.found"] = []string{`{"runId":"s1","revision":1,"sources":[{"id":"agents","state":"pending"}],"entries":[]}`, foundAgents("codex")}
	h, _, _ := newAgentHereT(t, c, map[string]string{})
	agents, err := h.installedAgents()
	if err != nil || len(agents) != 1 || agents[0] != (installedAgent{"codex", "The codex"}) {
		t.Fatalf("%v, %v", agents, err)
	}
	calls := callsOf(c.calls, "start.found")
	if len(calls) != 2 || paramsJSON(t, calls[1].Params) != `{"after":1,"runId":"s1"}` {
		t.Fatalf("calls %v", calls)
	}
}

// The command that adds exact state is offered where it works, until it is in place.
func TestStartAgentOffersTheHooksWhereTheyWorkAndAreMissing(t *testing.T) {
	h, _, _ := newAgentHereT(t, &sequenceCaller{}, nil)
	if _, more := h.seen("codex"); more != "bctl hooks install codex" {
		t.Fatalf("codex: %q", more)
	}
	for _, a := range []string{"claude", "aider", "opencode"} {
		if _, more := h.seen(a); more != "" {
			t.Errorf("%s: %q", a, more)
		}
	}
	for _, cli := range []string{"codex", "gemini"} {
		var out strings.Builder
		if err := installHooks(cli, h.home, false, false, h.now(), &out); err != nil {
			t.Fatal(err)
		}
		if _, more := h.seen(cli); more != "" {
			t.Errorf("%s has its hooks: %q", cli, more)
		}
	}
	w, _, _ := newAgentHereT(t, &sequenceCaller{}, nil)
	w.goos = "windows"
	if _, more := w.seen("codex"); more != "" {
		t.Errorf("the hooks do not run on Windows: %q", more)
	}
}

func TestStartAgentNamesOneCommandForTheToolsOfAllOthers(t *testing.T) {
	h, _, _ := newAgentHereT(t, &sequenceCaller{}, nil)
	md := h.startText([]installedAgent{{"claude", "C"}, {"codex", "X"}, {"aider", "A"}, {"opencode", "O"}}, "")
	if !strings.Contains(md, "`bctl agents setup --agent codex,opencode`") {
		t.Errorf("tools:\n%s", md)
	}
	if md = h.startText([]installedAgent{{"claude", "C"}, {"aider", "A"}}, ""); strings.Contains(md, "agents setup") {
		t.Errorf("nothing to set up, yet:\n%s", md)
	}
}

func TestNewAgentHereOffersOnlyWhatIsInstalled(t *testing.T) {
	for _, c := range []struct {
		found, options string
		note           bool
	}{
		{foundAgents("claude", "codex", "aider"), `["claude","codex","shell"]`, false},
		{foundAgents("opencode"), `["opencode","shell"]`, false},
		{foundAgents("aider"), `["shell"]`, true},
		{foundAgents(), `["shell"]`, true},
		{`ERR:no`, `["claude","codex","agy","opencode","shell"]`, false}, // not known: nothing is left out
	} {
		_, clone := newClone(t, "app")
		d := startCaller(c.found, formAnswer("cancel", nil))
		h, _, _ := newAgentHereT(t, d, map[string]string{"BEAGLE_ACTION_PATH": clone})
		if code := h.newAgent("", ""); code != 0 {
			t.Fatalf("exit %d", code)
		}
		md, fields := formOf(t, callsOf(d.calls, "surface.post")[0])
		options := fields["agent"]["options"].([]any)
		if got := paramsJSON(t, map[string]any{"o": options}); got != `{"o":`+c.options+`}` || fields["agent"]["value"] != options[0] {
			t.Errorf("%s: offers %s, first %v", c.found, got, fields["agent"]["value"])
		}
		if strings.Contains(md, textNoneHere) != c.note {
			t.Errorf("%s: note %v\n%s", c.found, !c.note, md)
		}
	}
}
