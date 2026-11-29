package main

import (
	"encoding/base64"
	"encoding/json"
	"os"
	"path/filepath"
	"strings"
	"sync"
	"testing"
	"time"
)

// A tiny but real PNG (1x1), as the window would send.
var onePixelPNG = append(append([]byte{}, pngMagic...), 0, 0, 0, 13, 'I', 'H', 'D', 'R', 0, 0, 0, 1, 0, 0, 0, 1, 8, 2, 0, 0, 0)

func shotReply(png []byte) string {
	b, _ := json.Marshal(map[string]any{"png": base64.StdEncoding.EncodeToString(png), "width": 1, "height": 1, "desktop": "desk-9"})
	return string(b)
}

func TestScreenshotVerb_IsAWindowVerb_WithItsFlags(t *testing.T) {
	v := findWindowVerb("window", "screenshot")
	if v == nil || !v.ro {
		t.Fatalf("window screenshot must be a read-only window verb: %+v", v)
	}
	out, rest := takeOutFlag([]string{"--max-width", "800", "--out", "a.png", "--desktop=work"})
	if out != "a.png" || strings.Join(rest, " ") != "--max-width 800 --desktop=work" {
		t.Fatalf("out=%q rest=%v", out, rest)
	}
	if out, _ := takeOutFlag([]string{"--out=b.png"}); out != "b.png" {
		t.Fatalf("--out= form: %q", out)
	}
	raw, _, err := parseWindowCLI(v, rest, t.TempDir(), nil)
	if err != nil {
		t.Fatal(err)
	}
	args, err := windowArgs(v, raw, "")
	if err != nil {
		t.Fatal(err)
	}
	if args["maxWidth"] != float64(800) || args["desktop"] != "work" {
		t.Fatalf("args = %v", args)
	}
	if _, _, err := parseWindowCLI(v, []string{"--line", "3"}, "", nil); err == nil {
		t.Fatal("a field screenshot does not take must be refused")
	}
}

func TestWriteScreenshot_WritesThePNG_AndSaysWhereAndHowBig(t *testing.T) {
	dir := t.TempDir()
	out := filepath.Join(dir, "ui.png")
	line, err := writeScreenshot(json.RawMessage(shotReply(onePixelPNG)), out, time.Now())
	if err != nil {
		t.Fatal(err)
	}
	got, err := os.ReadFile(out)
	if err != nil || string(got) != string(onePixelPNG) {
		t.Fatalf("file = %v, %v", got, err)
	}
	if !strings.HasPrefix(line, out) || !strings.Contains(line, "1x1") {
		t.Fatalf("line = %q", line)
	}
	if st, _ := os.Stat(out); st.Mode().Perm()&0o077 != 0 && os.PathSeparator == '/' {
		t.Fatalf("a screenshot is the user's only, got %v", st.Mode().Perm())
	}

	// No --out: ./beagleterm-<time>.png in the working directory.
	wd, _ := os.Getwd()
	t.Cleanup(func() { os.Chdir(wd) })
	os.Chdir(dir)
	line, err = writeScreenshot(json.RawMessage(shotReply(onePixelPNG)), "", time.Date(2026, 11, 29, 8, 30, 5, 0, time.UTC))
	if err != nil || !strings.Contains(line, "beagleterm-20261129-083005.png") {
		t.Fatalf("default name: %q, %v", line, err)
	}

	// Anything that is not a PNG is refused, and nothing is written.
	for _, bad := range []string{`{}`, `{"png":"not base64!"}`, `{"png":"` + base64.StdEncoding.EncodeToString([]byte("GIF89a")) + `"}`} {
		if _, err := writeScreenshot(json.RawMessage(bad), filepath.Join(dir, "bad.png"), time.Now()); err == nil {
			t.Errorf("%s: want a refusal", bad)
		}
	}
	if _, err := os.Stat(filepath.Join(dir, "bad.png")); err == nil {
		t.Fatal("a refused answer must not leave a file")
	}
}

// The MCP ui tool answers a screenshot with an image block the agent can see.
func TestMCP_UIScreenshotIsAnImageBlock(t *testing.T) {
	var mu sync.Mutex
	var params map[string]any
	sock := serveMany(t, func(req map[string]any) []string {
		mu.Lock()
		params = req["params"].(map[string]any)
		mu.Unlock()
		return reply(req, shotReply(onePixelPNG))
	})
	r := runMCP(t, sock, uiCall(1, `{"domain":"window","cmd":"screenshot","args":{"maxWidth":900}}`))
	res := r["1"]["result"].(map[string]any)
	if res["isError"] == true {
		t.Fatalf("screenshot failed: %v", res)
	}
	content := res["content"].([]any)
	if len(content) != 2 {
		t.Fatalf("want a caption and an image, got %v", content)
	}
	img := content[1].(map[string]any)
	if img["type"] != "image" || img["mimeType"] != "image/png" || img["data"] != base64.StdEncoding.EncodeToString(onePixelPNG) {
		t.Fatalf("image block = %v", img)
	}
	if text := content[0].(map[string]any)["text"].(string); !strings.Contains(text, "1x1") || !strings.Contains(text, "desk-9") {
		t.Fatalf("caption = %q", text)
	}
	mu.Lock()
	defer mu.Unlock()
	if params["domain"] != "window" || params["cmd"] != "screenshot" || params["args"].(map[string]any)["maxWidth"] != float64(900) {
		t.Fatalf("daemon params = %v", params)
	}

	// Other ui calls are still one text block.
	sock2 := serveMany(t, func(req map[string]any) []string { return reply(req, `{"ok":true}`) })
	r = runMCP(t, sock2, uiCall(2, `{"domain":"dock","cmd":"hide"}`))
	if text, isErr := toolText(t, r["2"]); isErr || text != `{"ok":true}` {
		t.Fatalf("dock hide: %q", text)
	}
}
