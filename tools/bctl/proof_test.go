package main

import (
	"bytes"
	"encoding/base64"
	"encoding/json"
	"os"
	"path/filepath"
	"strings"
	"testing"
)

const proofAnswer = `{"received":9,"done":true,"proof":{"id":"bl_1a","title":"Faster search","projectName":"app","stage":"missing","missing":["report"],
 "pieces":[{"kind":"video","bytes":2048,"shows":"search in use","commit":"abcdef1234567890","withheld":2}],
 "reasons":[{"kind":"press-release","why":"no new feature"}],"comment":"Say who it is for"}}`

// handedIn runs one command against a daemon that gives these answers in turn.
func handedIn(answers []string, sub string, args ...string) (int, string, *fakeOpCaller) {
	calls := 0
	c := &fakeOpCaller{calls: &calls}
	for _, a := range answers {
		c.answers = append(c.answers, func() (json.RawMessage, error) { return json.RawMessage(a), nil })
	}
	var out, errOut bytes.Buffer
	code := runProof(c, sub, args, false, &out, &errOut)
	return code, out.String() + errOut.String(), c
}

func TestProofAdd_SendsTheFileInPartsAndSaysWhatIsMissing(t *testing.T) {
	video := filepath.Join(t.TempDir(), "demo.mp4")
	if err := os.WriteFile(video, []byte("123456789"), 0o600); err != nil {
		t.Fatal(err)
	}
	code, out, c := handedIn([]string{`{"upload":"pf-1","partBytes":5}`, `{"received":5}`, proofAnswer}, "add", "bl_1a", "video", video, "--shows", "search in use", "--commit", "abcdef1")
	if code != 0 {
		t.Fatalf("exit %d: %s", code, out)
	}
	begin := c.asked[0]
	if begin["id"] != "bl_1a" || begin["kind"] != "video" || begin["name"] != "demo.mp4" || begin["commit"] != "abcdef1" || begin["bytes"] != int64(9) {
		t.Fatalf("asked %v", begin)
	}
	var sent []byte
	for _, part := range c.asked[1:] {
		if part["offset"] != int64(len(sent)) {
			t.Fatalf("the part at %v came after %d bytes", part["offset"], len(sent))
		}
		b, _ := base64.StdEncoding.DecodeString(part["data"].(string))
		sent = append(sent, b...)
	}
	if string(sent) != "123456789" {
		t.Fatalf("sent %q", sent)
	}
	for _, want := range []string{"finished, proof missing", "missing: report", "search in use (2 KiB, at abcdef1234, 2 private names taken out)", "no press-release: no new feature", "the user said: Say who it is for"} {
		if !strings.Contains(out, want) {
			t.Errorf("no %q in:\n%s", want, out)
		}
	}
}

func TestProofAdd_PutsThePicturesIntoAPage(t *testing.T) {
	dir := t.TempDir()
	png := "\x89PNG\r\n\x1a\n0000"
	for name, text := range map[string]string{"report.html": `<img src="a.png"><script src="far.js"></script>`, "a.png": png} {
		if err := os.WriteFile(filepath.Join(dir, name), []byte(text), 0o600); err != nil {
			t.Fatal(err)
		}
	}
	code, out, c := handedIn([]string{`{"upload":"pf-1","partBytes":262144}`, proofAnswer}, "add", "bl_1a", "report", filepath.Join(dir, "report.html"), "--shows", "x")
	if code != 0 || !strings.Contains(out, "far.js") {
		t.Fatalf("exit %d: %s", code, out)
	}
	page, _ := base64.StdEncoding.DecodeString(c.asked[1]["data"].(string))
	if !strings.Contains(string(page), "data:image/png;base64,") {
		t.Fatalf("sent %s", page)
	}
}

func TestProof_AsksNothingWhenTheCommandIsWrong(t *testing.T) {
	for _, args := range [][]string{{"add", "bl_1a", "video", "x.mp4"}, {"add", "bl_1a", "photo", "x.png", "--shows", "x"}, {"add", "bl_1a", "video", t.TempDir(), "--shows", "x"},
		{"skip", "bl_1a", "video"}, {"list", "a", "b"}, {"accept", "bl_1a"}} {
		if code, out, c := handedIn(nil, args[0], args[1:]...); code == 0 || len(c.asked) != 0 {
			t.Errorf("%v: exit %d, asked %v: %s", args, code, c.asked, out)
		}
	}
}

func TestProofSet_AsksForAKindAndSaysWhatCounts(t *testing.T) {
	answer := `{"wishes":{"video":"never","report":"always"},"projects":[{"key":"folder:/app","wishes":{"video":"always"}}],"privateCount":2,"taskMb":300,"hostGb":20,"oldVideos":"90","writer":"agy:neon","reviewer":"codex:astra","usedBytes":2048}`
	code, out, c := handedIn([]string{answer}, "set", "--project", "folder:/app", "video=always")
	project, _ := c.asked[0]["project"].(map[string]any)
	if code != 0 || project["key"] != "folder:/app" || project["wishes"].(map[string]string)["video"] != "always" || c.asked[0]["wishes"] != nil {
		t.Fatalf("exit %d, asked %v: %s", code, c.asked[0], out)
	}
	for _, want := range []string{"asked for: video=never report=always", "folder:/app: video=always", "2 KiB of 20 GB", "deleted after 90 days", "written by agy:neon, reviewed by codex:astra", "taken out of texts: 2"} {
		if !strings.Contains(out, want) {
			t.Errorf("no %q in:\n%s", want, out)
		}
	}
	for _, args := range [][]string{{}, {"film=always"}, {"video"}} {
		if code, _, c := handedIn(nil, "set", args...); code == 0 || len(c.asked) != 0 {
			t.Errorf("%v was asked for", args)
		}
	}
}
