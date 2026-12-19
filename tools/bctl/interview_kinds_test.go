package main

import (
	"encoding/base64"
	"encoding/json"
	"fmt"
	"os"
	"path/filepath"
	"runtime"
	"strings"
	"testing"
)

const chartQuestions = `[
  {"id":"life","title":"Is this the job lifecycle?","kind":"statechart",
   "states":["Queued",{"id":"run","label":"Running","detail":"holds a worker"},{"id":"done","label":"Done","final":true}],
   "arrows":[{"from":"Queued","to":"run","label":"picked up"},{"from":"run","to":"done","label":"finished","breaks":"open log handles"},
             {"from":"run","to":"Queued","label":"worker lost","mayBreak":true}]},
  {"id":"walk","title":"Which store?","kind":"tree",
   "tree":{"title":"Do you query old events?","branches":[
     {"id":"yes","label":"Yes","recommended":true,"next":{"id":"how","title":"By what?","branches":[
        {"id":"time","label":"By time","outcome":"SQLite with a time index","recommended":true},{"id":"text","label":"Full text","outcome":"SQLite FTS"}]}},
     {"id":"no","label":"No","outcome":"JSONL"}]}},
  {"id":"load","title":"Does this load look right?","kind":"chart",
   "chart":{"type":"line","categories":["Mon","Tue","Wed","Thu"],"series":[{"id":"cpu","label":"CPU %","values":[10,12,null,90]},{"name":"Mem","values":[1,2,3,4]}]}},
  {"id":"draw","title":"Sketch the screen","kind":"sketch"}]`

func TestInterviewQuestions_StructuredKinds_AreCheckedNow(t *testing.T) {
	qs, err := normalizeQuestions(mustJSON(t, chartQuestions))
	if err != nil {
		t.Fatal(err)
	}
	sc := qs[0]
	arrows := sc["arrows"].([]any)
	if a := arrows[0].(map[string]any); a["from"] != "s1" || a["to"] != "run" || a["id"] != "a1" {
		t.Fatalf("an arrow may name a state by label: %v", a)
	}
	if a := arrows[2].(map[string]any); a["mayBreak"] != true || a["to"] != "s1" {
		t.Fatalf("mayBreak true stays: %v", a)
	}
	if _, has := sc["options"]; has {
		t.Fatal("a statechart has no options")
	}
	tree := qs[1]
	if fmt.Sprint(tree["recommended"]) != "[yes time]" {
		t.Fatalf("the recommended branches are the recommended path: %v", tree["recommended"])
	}
	if root := tree["tree"].(map[string]any); root["recommended"] != "yes" || root["id"] != "n1" {
		t.Fatalf("root: %v", root)
	}
	ch := qs[2]["chart"].(map[string]any)
	if s := ch["series"].([]any)[1].(map[string]any); s["id"] != "s2" || s["label"] != "Mem" {
		t.Fatalf("a series' name is its label: %v", s)
	}
	if qs[3]["kind"] != "sketch" {
		t.Fatal(qs[3])
	}

	for bad, want := range map[string]string{
		`[{"title":"x","kind":"statechart","states":["A"],"arrows":[]}]`:                                              "2 to 16 states",
		`[{"title":"x","kind":"statechart","states":["A","B"],"arrows":[]}]`:                                          "1 to 20 arrows",
		`[{"title":"x","kind":"statechart","states":["A","B"],"arrows":[{"from":"A","to":"C"}]}]`:                     "not one of the states",
		`[{"title":"x","kind":"statechart","states":["A","B"],"arrows":[{"from":"A","to":"B"}],"recommended":"yes"}]`: "no recommendation",
		`[{"title":"x","kind":"tree"}]`:                                                                                                     "needs tree",
		`[{"title":"x","kind":"tree","tree":{"title":"t","branches":["only"]}}]`:                                                            "2 to 8 branches",
		`[{"title":"x","kind":"tree","tree":{"title":"t","branches":["a","b"]},"recommended":["b9"]}]`:                                      "path of branch ids",
		`[{"title":"x","kind":"tree","tree":{"title":"t","branches":[{"label":"a","recommended":true},{"label":"b","recommended":true}]}}]`: "two branches",
		`[{"title":"x","kind":"tree","tree":{"title":"t","recommended":"zz","branches":["a","b"]}}]`:                                        "not one of its branches",
		`[{"title":"x","kind":"tree","tree":{"title":"t","recommended":true,"branches":["a","b"]}}]`:                                        "one of its branch ids",
		`[{"title":"x","kind":"chart","chart":{"categories":["a"],"series":[{"label":"s","values":[1,2]}]}}]`:                               "one value per category",
		`[{"title":"x","kind":"chart","chart":{"type":"pie","categories":["a"],"series":[{"label":"s","values":[1]}]}}]`:                    "bar or line",
		`[{"title":"x","kind":"chart","chart":{"categories":["a"],"series":[{"label":"s","values":[null]}]}}]`:                              "at least one value",
		`[{"title":"x","kind":"sketch","voice":"yes"}]`:                                                                                     "true or false",
	} {
		if _, err := normalizeQuestions(mustJSON(t, bad)); err == nil || !strings.Contains(err.Error(), want) {
			t.Errorf("%s: want an error about %q, got %v", bad, want, err)
		}
	}
	// 21 arrows is a bigger lifecycle than one question.
	var arrowsJSON []string
	for i := 0; i < maxChartArrows+1; i++ {
		arrowsJSON = append(arrowsJSON, `{"from":"A","to":"B"}`)
	}
	if _, err := normalizeQuestions(mustJSON(t, `[{"title":"x","kind":"statechart","states":["A","B"],"arrows":[`+strings.Join(arrowsJSON, ",")+`]}]`)); err == nil {
		t.Error("more than 20 arrows must be refused")
	}
	// A tree deeper than six questions is refused.
	deep := `{"title":"leaf","branches":["a","b"]}`
	for i := 0; i < maxTreeDepth; i++ {
		deep = `{"title":"t","branches":[{"label":"a","next":` + deep + `},"b"]}`
	}
	if _, err := normalizeQuestions(mustJSON(t, `[{"title":"x","kind":"tree","tree":`+deep+`}]`)); err == nil || !strings.Contains(err.Error(), "deeper") {
		t.Errorf("a deep tree: %v", err)
	}
}

func TestInterview_StatechartTreeAndChartAnswers_ComeBackLabelled(t *testing.T) {
	t.Setenv("BEAGLE_PROCESS_ID", "p1")
	c := &fakeCaller{answers: map[string][]string{
		"surface.list": {`{"surfaces":[]}`},
		"surface.waitEvent": {`{"events":[]}`, answerEvent(1, `{
		  "life":{"confirmed":true,"corrections":[
		    {"op":"rename","target":"state","id":"run","to":"Working"},
		    {"op":"wrong","target":"arrow","id":"a3","note":"a lost worker fails the job"},
		    {"op":"add","from":"run","to":"s1","label":"paused"},
		    {"op":"remove","target":"arrow","id":"zz"},
		    {"op":"explode","target":"state","id":"run"}]},
		  "walk":{"path":["yes","time"]},
		  "load":{"verdict":"off","annotations":[
		    {"series":"cpu","from":3,"tag":"wrong","note":"that was the backup"},
		    {"series":"s2","from":1,"to":3,"tag":"why"},
		    {"series":"cpu","from":9,"tag":"why"},
		    {"series":"nope","from":0,"tag":"why"}]},
		  "draw":{"skipped":true}}`)},
	}}
	res, err := runInterview(c, interviewRequest{Questions: mustJSON(t, chartQuestions)})
	if err != nil {
		t.Fatal(err)
	}
	a := res["answers"].([]any)
	life := a[0].(map[string]any)
	corr := life["corrections"].([]any)
	if life["confirmed"] != false || len(corr) != 3 {
		t.Fatalf("corrections that name nothing are dropped, and a correction is not a confirmation: %v", life)
	}
	if c0 := corr[0].(map[string]any); c0["what"] != "state Running" || c0["to"] != "Working" {
		t.Fatalf("rename: %v", c0)
	}
	if c1 := corr[1].(map[string]any); c1["what"] != "arrow Running → Queued (worker lost)" || c1["note"] != "a lost worker fails the job" {
		t.Fatalf("wrong: %v", c1)
	}
	walk := a[1].(map[string]any)
	if walk["complete"] != true || walk["outcome"] != "SQLite with a time index" || walk["acceptedRecommendation"] != true {
		t.Fatalf("tree: %v", walk)
	}
	load := a[2].(map[string]any)
	ann := load["annotations"].([]any)
	if load["verdict"] != "off" || len(ann) != 2 {
		t.Fatalf("chart: %v", load)
	}
	if a1 := ann[1].(map[string]any); a1["at"] != "Tue–Thu" || a1["seriesLabel"] != "Mem" {
		t.Fatalf("a range: %v", a1)
	}
	text := res["text"].(string)
	for _, want := range []string{
		`corrected: rename state Running to "Working"; arrow Running → Queued (worker lost) is wrong: a lost worker fails the job; add arrow Running → Queued (paused)`,
		"Do you query old events? → Yes; By what? → By time ⇒ SQLite with a time index (recommended)",
		"something's off; CPU % at Thu: this is wrong — that was the backup; Mem at Tue–Thu: why?",
	} {
		if !strings.Contains(text, want) {
			t.Errorf("decision lines lack %q:\n%s", want, text)
		}
	}
}

func TestInterview_ATreeWalkedPartWay_IsNotComplete(t *testing.T) {
	qs, _ := normalizeQuestions(mustJSON(t, chartQuestions))
	res := map[string]any{}
	said, accepted := resolveTree(qs[1], map[string]any{"path": []any{"yes"}}, res)
	if res["complete"] != false || accepted || !strings.Contains(said, "stopped before the end") {
		t.Fatalf("%v %v %q", res, accepted, said)
	}
	if said, _ := resolveTree(qs[1], map[string]any{"path": []any{"bogus"}}, map[string]any{}); said != "" {
		t.Fatalf("a path naming no branch is no answer: %q", said)
	}
}

// ---- sketch: uploads, files, transcription ------------------------------------------------------

func uploadEvents(t *testing.T, round int, id, kind, mime string, b []byte, chunk int) []string {
	t.Helper()
	enc := base64.StdEncoding.EncodeToString(b)
	var parts []string
	for i := 0; i < len(enc); i += chunk {
		parts = append(parts, enc[i:min(i+chunk, len(enc))])
	}
	var out []string
	for i, p := range parts {
		v, _ := json.Marshal(map[string]any{"round": round, "sid": "s", "upload": id, "kind": kind, "mime": mime,
			"part": i, "parts": len(parts), "data": p})
		out = append(out, `{"type":"action","actionId":"upload","values":`+string(v)+`}`)
	}
	return out
}

func sketchSetup(t *testing.T) string {
	t.Helper()
	state := t.TempDir()
	t.Setenv("BEAGLE_PROCESS_ID", "p1")
	t.Setenv("BEAGLE_STATE_DIR", state)
	t.Setenv("BEAGLETERM_INSTANCE", "")
	forgetUploads("p1\x00" + defaultInterviewID)
	return state
}

func TestInterview_ASketchAndARecording_AreSavedAndTranscribedOnThisHost(t *testing.T) {
	if runtime.GOOS == "windows" {
		t.Skip("the fake transcriber is a shell script")
	}
	state := sketchSetup(t)
	bin := t.TempDir()
	script := filepath.Join(bin, "fake-whisper")
	if err := os.WriteFile(script, []byte("#!/bin/sh\nhead -c 4 \"$1\" >/dev/null && echo \"  make the header sticky  \"\n"), 0o755); err != nil {
		t.Fatal(err)
	}
	t.Setenv("BEAGLE_TRANSCRIBE", script+" {audio}")

	png := append(append([]byte{}, pngMagic...), []byte(strings.Repeat("p", 30000))...)
	webm := append([]byte{0x1a, 0x45, 0xdf, 0xa3}, []byte(strings.Repeat("w", 20000))...)
	events := append(uploadEvents(t, 1, "u0123456789abcdef", "sketch", "image/png", png, uploadChunkChars),
		uploadEvents(t, 1, "ufedcba9876543210", "audio", "audio/webm;codecs=opus", webm, uploadChunkChars)...)
	ans := answerEvent(1, `{"draw":{"sketch":{"upload":"u0123456789abcdef"},"audio":{"upload":"ufedcba9876543210","seconds":4.2},`+
		`"text":"also: bigger font","sketchPath":"/etc/passwd"}}`)
	events = append(events, strings.TrimSuffix(strings.TrimPrefix(ans, `{"events":[`), `]}`))
	c := &fakeCaller{answers: map[string][]string{
		"surface.list":      {`{"surfaces":[]}`},
		"surface.waitEvent": {`{"events":[]}`, `{"events":[` + strings.Join(events, ",") + `]}`},
	}}
	res, err := runInterview(c, interviewRequest{Questions: mustJSON(t, `[{"id":"draw","title":"Sketch the screen","kind":"sketch"}]`)})
	if err != nil {
		t.Fatal(err)
	}
	a := res["answers"].([]any)[0].(map[string]any)
	sketch, _ := a["sketch"].(string)
	audio, _ := a["audio"].(string)
	if !strings.HasPrefix(sketch, filepath.Join(state, "interviews", "interview")) || !strings.HasSuffix(sketch, "r1-draw-sketch.png") {
		t.Fatalf("the sketch is saved under the state directory: %v", a)
	}
	if b, err := os.ReadFile(sketch); err != nil || len(b) != len(png) {
		t.Fatalf("sketch file: %d bytes, %v", len(b), err)
	}
	if !strings.HasSuffix(audio, "r1-draw-voice.webm") || a["audioSeconds"] != 4.2 {
		t.Fatalf("audio: %v", a)
	}
	if st, _ := os.Stat(audio); runtime.GOOS != "windows" && st.Mode().Perm() != 0o600 {
		t.Fatalf("the recording is the owner's alone: %v", st.Mode())
	}
	if a["transcript"] != "make the header sticky" || a["transcription"] != "done" || a["text"] != "also: bigger font" {
		t.Fatalf("transcript: %v", a)
	}
	if _, has := a["sketchPath"]; has {
		t.Fatal("a path in the page's values is never the answer's")
	}
	if !strings.Contains(res["text"].(string), `said: "make the header sticky"`) {
		t.Fatalf("decision line: %q", res["text"])
	}
	// The page was told what was taking the time before the transcriber ran.
	saw := false
	for _, call := range c.calls {
		if d, _ := call.params["data"].(map[string]any); call.method == "surface.update" && strings.Contains(fmt.Sprint(d["statusText"]), "transcribing") {
			saw = true
		}
	}
	if !saw {
		t.Error("no 'transcribing' status was shown")
	}
	entries, _ := os.ReadDir(filepath.Dir(sketch))
	for _, e := range entries {
		if strings.HasPrefix(e.Name(), ".upload-") {
			t.Fatalf("a temp file was left behind: %s", e.Name())
		}
	}
}

func TestInterview_NoTranscriber_SaysWhereTheAudioIs(t *testing.T) {
	sketchSetup(t)
	t.Setenv("BEAGLE_TRANSCRIBE", "")
	t.Setenv("PATH", t.TempDir())
	webm := append([]byte{0x1a, 0x45, 0xdf, 0xa3}, 1, 2, 3)
	inline := base64.StdEncoding.EncodeToString(append(append([]byte{}, pngMagic...), 9, 9))
	events := uploadEvents(t, 1, "u00000000000000aa", "audio", "audio/webm", webm, 8)
	ans := answerEvent(1, `{"draw":{"sketch":{"png":"`+inline+`"},"audio":{"upload":"u00000000000000aa"}}}`)
	events = append(events, strings.TrimSuffix(strings.TrimPrefix(ans, `{"events":[`), `]}`))
	c := &fakeCaller{answers: map[string][]string{
		"surface.list":      {`{"surfaces":[]}`},
		"surface.waitEvent": {`{"events":[]}`, `{"events":[` + strings.Join(events, ",") + `]}`},
	}}
	res, err := runInterview(c, interviewRequest{Questions: mustJSON(t, `[{"id":"draw","title":"Sketch","kind":"sketch"}]`)})
	if err != nil {
		t.Fatal(err)
	}
	a := res["answers"].([]any)[0].(map[string]any)
	audio, _ := a["audio"].(string)
	note, _ := a["transcriptionNote"].(string)
	if a["transcription"] != "unavailable" || audio == "" || !strings.Contains(note, "transcription unavailable") ||
		!strings.Contains(note, "audio saved at "+audio) || !strings.Contains(note, "BEAGLE_TRANSCRIBE") {
		t.Fatalf("no transcriber: %v", a)
	}
	if s, _ := a["sketch"].(string); s == "" {
		t.Fatalf("an inline sketch (the page's) is saved too: %v", a)
	}
}

func TestInterviewUploads_AreBoundedBeforeAnythingIsKept(t *testing.T) {
	key := "bounds\x00x"
	defer forgetUploads(key)
	part := func(over map[string]any) map[string]any {
		v := map[string]any{"upload": "u0000000000000001", "kind": "audio", "mime": "audio/webm", "part": 0.0, "parts": 2.0, "data": "AAAA"}
		for k, x := range over {
			v[k] = x
		}
		return v
	}
	for name, v := range map[string]map[string]any{
		"too many parts for the cap": part(map[string]any{"parts": 1e6}),
		"a part past the end":        part(map[string]any{"part": 2.0}),
		"a part too large":           part(map[string]any{"data": strings.Repeat("A", uploadChunkChars+4)}),
		"not base64":                 part(map[string]any{"data": "<script>"}),
		"a bad id":                   part(map[string]any{"upload": "../etc"}),
		"an unknown audio type":      part(map[string]any{"mime": "text/html"}),
		"a sketch that is no PNG":    part(map[string]any{"kind": "sketch", "mime": "image/svg+xml"}),
	} {
		if err := takeUploadPart(key, 1, v); err == nil {
			t.Errorf("%s: accepted", name)
		}
	}
	interviewUploads.Lock()
	kept := interviewUploads.boxes[key]
	interviewUploads.Unlock()
	if kept != nil {
		t.Fatal("a refused part must allocate nothing")
	}
	if err := takeUploadPart(key, 1, part(nil)); err != nil {
		t.Fatal(err)
	}
	if _, _, err := completedUpload(key, 1, "u0000000000000001", "audio"); err == nil || !strings.Contains(err.Error(), "1 of 2") {
		t.Fatalf("an incomplete upload says so: %v", err)
	}
	if _, _, err := completedUpload(key, 2, "u0000000000000001", "audio"); err == nil {
		t.Fatal("another round's parts are not this round's")
	}
}

func TestSafeNameAndCommandLines(t *testing.T) {
	for in, want := range map[string]string{"..": "__", "c:x": "c_x", "a/b\\c": "a_b_c", "": "x", "ok-1_2": "ok-1_2"} {
		if got := safeName(in); got != want {
			t.Errorf("safeName(%q) = %q, want %q", in, got, want)
		}
	}
	argv, err := splitCommandLine(`whisper-cli -m "/models/my model.bin" -f '{wav}'`)
	if err != nil || fmt.Sprint(argv) != "[whisper-cli -m /models/my model.bin -f {wav}]" || len(argv) != 5 {
		t.Fatalf("%q %v", argv, err)
	}
	if _, err := splitCommandLine(`whisper "x`); err == nil {
		t.Fatal("an unclosed quote is an error")
	}
	look := func(have ...string) func(string) (string, error) {
		return func(b string) (string, error) {
			for _, h := range have {
				if h == b {
					return "/usr/bin/" + b, nil
				}
			}
			return "", os.ErrNotExist
		}
	}
	env := func(m map[string]string) func(string) string { return func(k string) string { return m[k] } }
	if tr, _ := findTranscriber(env(nil), look("whisper")); tr == nil || tr.name != "whisper" || !strings.Contains(strings.Join(tr.argv, " "), "--model base") {
		t.Fatalf("openai whisper on PATH: %+v", tr)
	}
	if tr, why := findTranscriber(env(map[string]string{"BEAGLE_TRANSCRIBE": "off"}), look("whisper")); tr != nil || !strings.Contains(why, "off") {
		t.Fatalf("off: %+v %s", tr, why)
	}
	if tr, _ := findTranscriber(env(map[string]string{"BEAGLE_TRANSCRIBE": "my-stt --fast"}), look()); tr == nil || tr.argv[len(tr.argv)-1] != "{audio}" {
		t.Fatalf("a command with no {audio} gets the path last: %+v", tr)
	}
	model := filepath.Join(t.TempDir(), "ggml-base.bin")
	_ = os.WriteFile(model, []byte("x"), 0o600)
	if tr, _ := findTranscriber(env(map[string]string{"BEAGLE_WHISPER_MODEL": model}), look("whisper-cli", "ffmpeg", "whisper")); tr == nil || tr.name != "whisper-cli" || !tr.wav {
		t.Fatalf("whisper.cpp with a model file and ffmpeg: %+v", tr)
	}
	if tr, why := findTranscriber(env(nil), look()); tr != nil || why == "" {
		t.Fatalf("nothing installed: %+v", tr)
	}
}

func TestPruneMedia_KeepsTheNewest(t *testing.T) {
	root := t.TempDir()
	for i := 0; i < 5; i++ {
		if _, err := saveMedia(root, "iv", fmt.Sprintf("f%d.png", i), []byte("x")); err != nil {
			t.Fatal(err)
		}
	}
	pruneMedia(root, 3)
	entries, _ := os.ReadDir(filepath.Join(root, "iv"))
	if len(entries) != 3 {
		t.Fatalf("kept %d", len(entries))
	}
	if _, err := saveMedia(root, "../escape", "a.png", []byte("x")); err != nil {
		t.Fatal(err) // safeName makes it a plain directory name
	}
	if _, err := os.Stat(filepath.Join(root, "___escape", "a.png")); err != nil {
		t.Fatal("an id with .. is one directory inside the root")
	}
}

func TestInterview_ATreeNodeMayNameItsRecommendedBranch(t *testing.T) {
	qs, err := normalizeQuestions(mustJSON(t, `[{"id":"store","title":"Store","kind":"tree",
	  "tree":{"title":"Query old events?","recommended":"yes","branches":[
	    {"id":"yes","label":"Yes","next":{"title":"By what?","recommended":"text","branches":[{"id":"time","label":"Time","outcome":"SQLite"},{"id":"text","label":"Text","outcome":"FTS"}]}},
	    {"id":"no","label":"No","outcome":"JSONL"}]}}]`))
	if err != nil {
		t.Fatal(err)
	}
	if fmt.Sprint(qs[0]["recommended"]) != "[yes text]" {
		t.Fatalf("a node's recommended branch is on the recommended path: %v", qs[0]["recommended"])
	}
	root := qs[0]["tree"].(map[string]any)
	if root["recommended"] != "yes" {
		t.Fatalf("root keeps its recommendation: %v", root)
	}
	for _, b := range root["branches"].([]any) {
		if _, has := b.(map[string]any)["recommended"]; has {
			t.Fatalf("branches carry no recommended flag once normalized: %v", b)
		}
	}
}
