package main

import (
	"bytes"
	"context"
	"encoding/base64"
	"errors"
	"fmt"
	"os"
	"os/exec"
	"path/filepath"
	"regexp"
	"sort"
	"strconv"
	"strings"
	"sync"
	"time"
)

// A sketch question's drawing (PNG) and recording (audio) are too big for one surface action (the
// daemon caps an action's values at 16 KB), so the window sends each as numbered `upload` actions of
// at most uploadChunkChars base64 characters before the `answer` that names it. beaglectl collects
// the parts while it waits, checks every bound BEFORE it keeps anything (the declared part count
// against the kind's byte cap, each part's size, the round's total), and when the answer names a
// complete upload it writes the file under this instance's state directory and, for audio, runs a
// transcriber on THIS host. The audio never leaves the machine beaglectl runs on.
//
// The page (interview.html, for clients other than the window) cannot record, and sends a small
// sketch inline as `sketch: {png}`.

const (
	uploadChunkChars     = 12000
	maxSketchBytes       = 1 << 20
	maxAudioBytes        = 2 << 20
	maxRoundUploadBytes  = 8 << 20
	maxUploadsPerRound   = 2 * maxInterviewQuestions
	maxTranscriptChars   = 16000
	maxInterviewFiles    = 200
	defaultTranscribeSec = 300
)

var uploadIDRe = regexp.MustCompile(`^u[0-9a-f]{16}$`)
var base64Re = regexp.MustCompile(`^[A-Za-z0-9+/]*={0,2}$`)

// audioTypes: the recordings a browser makes, and the extension each is saved under.
var audioTypes = map[string]string{"audio/webm": ".webm", "audio/ogg": ".ogg", "audio/mp4": ".m4a", "audio/wav": ".wav"}

type pendingUpload struct {
	kind, mime string
	parts      []string
	got        int
}

type uploadBox struct {
	round   int
	uploads map[string]*pendingUpload
	chars   int
}

// The parts received for each interview (by terminal and id). An MCP server waits across calls, so
// the box outlives one wait; a new round or an answer that used it empties it.
var interviewUploads = struct {
	sync.Mutex
	boxes map[string]*uploadBox
}{boxes: map[string]*uploadBox{}}

func uploadKey(req interviewRequest) string { return selfProcessID(req.Self) + "\x00" + req.ID }

func forgetUploads(key string) {
	interviewUploads.Lock()
	delete(interviewUploads.boxes, key)
	interviewUploads.Unlock()
}

func maxUploadBytes(kind string) int {
	if kind == "sketch" {
		return maxSketchBytes
	}
	return maxAudioBytes
}

func baseMime(m string) string {
	b, _, _ := strings.Cut(strings.ToLower(strings.TrimSpace(m)), ";")
	return strings.TrimSpace(b)
}

// takeUploadPart keeps one part of an upload, refusing anything outside the bounds.
func takeUploadPart(key string, round int, v map[string]any) error {
	id, _ := v["upload"].(string)
	kind, _ := v["kind"].(string)
	mime := baseMime(fmt.Sprint(v["mime"]))
	data, _ := v["data"].(string)
	partF, ok1 := v["part"].(float64)
	partsF, ok2 := v["parts"].(float64)
	if !uploadIDRe.MatchString(id) {
		return errors.New("bad upload id")
	}
	switch kind {
	case "sketch":
		if mime != "image/png" {
			return errors.New("a sketch is a PNG")
		}
	case "audio":
		if audioTypes[mime] == "" {
			return fmt.Errorf("audio type %q is not one this takes", mime)
		}
	default:
		return errors.New("an upload is a sketch or audio")
	}
	// The most parts the kind's byte cap can need: checked before anything is allocated for it.
	maxParts := (maxUploadBytes(kind)*4/3)/uploadChunkChars + 2
	if !ok1 || !ok2 || partsF != float64(int(partsF)) || partF != float64(int(partF)) ||
		partsF < 1 || int(partsF) > maxParts || partF < 0 || partF >= partsF {
		return errors.New("bad part numbers")
	}
	if len(data) == 0 || len(data) > uploadChunkChars || !base64Re.MatchString(data) {
		return errors.New("a part is up to 12000 base64 characters")
	}
	interviewUploads.Lock()
	defer interviewUploads.Unlock()
	box := interviewUploads.boxes[key]
	if box == nil || box.round != round {
		box = &uploadBox{round: round, uploads: map[string]*pendingUpload{}}
		interviewUploads.boxes[key] = box
	}
	u := box.uploads[id]
	if u == nil {
		if len(box.uploads) >= maxUploadsPerRound {
			return errors.New("too many uploads this round")
		}
		u = &pendingUpload{kind: kind, mime: mime, parts: make([]string, int(partsF))}
		box.uploads[id] = u
	}
	if u.kind != kind || u.mime != mime || len(u.parts) != int(partsF) {
		return errors.New("a part that does not match its upload")
	}
	p := int(partF)
	if u.parts[p] != "" {
		return nil // a resend
	}
	if box.chars+len(data) > maxRoundUploadBytes*4/3 {
		return errors.New("the round's uploads are over their limit")
	}
	u.parts[p] = data
	u.got++
	box.chars += len(data)
	return nil
}

// completedUpload decodes an upload whose every part arrived, within its kind's byte cap.
func completedUpload(key string, round int, id, kind string) ([]byte, string, error) {
	interviewUploads.Lock()
	box := interviewUploads.boxes[key]
	var u *pendingUpload
	if box != nil && box.round == round {
		u = box.uploads[id]
	}
	interviewUploads.Unlock()
	if u == nil || u.kind != kind {
		return nil, "", fmt.Errorf("the %s never arrived", kind)
	}
	if u.got != len(u.parts) {
		return nil, "", fmt.Errorf("the %s arrived incomplete (%d of %d parts)", kind, u.got, len(u.parts))
	}
	b, err := base64.StdEncoding.DecodeString(strings.Join(u.parts, ""))
	if err != nil {
		return nil, "", fmt.Errorf("the %s is not valid base64", kind)
	}
	if len(b) > maxUploadBytes(kind) {
		return nil, "", fmt.Errorf("the %s is over %d bytes", kind, maxUploadBytes(kind))
	}
	return b, u.mime, nil
}

func audioLooksLike(b []byte, mime string) bool {
	switch mime {
	case "audio/webm":
		return bytes.HasPrefix(b, []byte{0x1a, 0x45, 0xdf, 0xa3})
	case "audio/ogg":
		return bytes.HasPrefix(b, []byte("OggS"))
	case "audio/wav":
		return bytes.HasPrefix(b, []byte("RIFF"))
	case "audio/mp4":
		return len(b) > 8 && string(b[4:8]) == "ftyp"
	}
	return false
}

// ---- where the files go -----------------------------------------------------------------------

var unsafeNameRe = regexp.MustCompile(`[^A-Za-z0-9_-]`)

// safeName makes an interview or question id one path component: ids allow '.' and ':', which a path
// must not take at face value ("..", a drive letter).
func safeName(s string) string {
	s = unsafeNameRe.ReplaceAllString(s, "_")
	if len(s) > 64 {
		s = s[:64]
	}
	if s == "" {
		s = "x"
	}
	return s
}

func interviewMediaRoot() string {
	return filepath.Join(stateDir(currentPathSettings()), "interviews")
}

// saveMedia writes `b` as dir/name through a temp file in the same directory, owner-only, and
// returns its path; it never leaves a temp file behind.
func saveMedia(root, interviewID, name string, b []byte) (string, error) {
	dir := filepath.Join(root, safeName(interviewID))
	path := filepath.Join(dir, name)
	if rel, err := filepath.Rel(root, path); err != nil || strings.HasPrefix(rel, "..") || filepath.IsAbs(rel) {
		return "", errors.New("the file would land outside the interviews directory")
	}
	if err := os.MkdirAll(dir, 0o700); err != nil {
		return "", err
	}
	tmp, err := os.CreateTemp(dir, ".upload-*")
	if err != nil {
		return "", err
	}
	ok := false
	defer func() {
		if !ok {
			_ = tmp.Close()
			_ = os.Remove(tmp.Name())
		}
	}()
	if _, err := tmp.Write(b); err != nil {
		return "", err
	}
	if err := tmp.Sync(); err != nil {
		return "", err
	}
	if err := tmp.Close(); err != nil {
		return "", err
	}
	if err := os.Chmod(tmp.Name(), 0o600); err != nil {
		return "", err
	}
	if err := os.Rename(tmp.Name(), path); err != nil {
		return "", err
	}
	ok = true
	pruneMedia(root, maxInterviewFiles)
	return path, nil
}

// pruneMedia keeps the newest `keep` files under root (two levels: interview, file); the agent copies
// what it wants to keep. Bounded so a long-lived machine does not collect recordings forever.
func pruneMedia(root string, keep int) {
	type f struct {
		path string
		mod  time.Time
	}
	var files []f
	dirs, err := os.ReadDir(root)
	if err != nil {
		return
	}
	for _, d := range dirs {
		if !d.IsDir() {
			continue
		}
		entries, err := os.ReadDir(filepath.Join(root, d.Name()))
		if err != nil {
			continue
		}
		for _, e := range entries {
			if info, err := e.Info(); err == nil && info.Mode().IsRegular() {
				files = append(files, f{filepath.Join(root, d.Name(), e.Name()), info.ModTime()})
			}
		}
	}
	if len(files) <= keep {
		return
	}
	sort.Slice(files, func(i, j int) bool { return files[i].mod.After(files[j].mod) })
	for _, x := range files[keep:] {
		_ = os.Remove(x.path)
	}
}

// ---- materializing a round's media ------------------------------------------------------------

// materializeMedia saves each sketch question's drawing and recording and transcribes the recording.
// What it returns (per question id) is the only source of paths and transcripts in the answer: a
// page cannot name a file by putting one in its values. `slow` is called once, before the first
// transcription, so the page can say what is taking the time.
func materializeMedia(req interviewRequest, data, values map[string]any, round int, slow func()) map[string]map[string]any {
	given, _ := values["answers"].(map[string]any)
	key := uploadKey(req)
	out := map[string]map[string]any{}
	root := interviewMediaRoot()
	told := false
	for _, x := range questionList(data) {
		q, _ := x.(map[string]any)
		if k, _ := q["kind"].(string); k != "sketch" {
			continue
		}
		qid, _ := q["id"].(string)
		a, _ := given[qid].(map[string]any)
		if a == nil || a["delegated"] == true || a["skipped"] == true {
			continue
		}
		m := map[string]any{}
		var errs []string
		base := fmt.Sprintf("r%d-%s", round, safeName(qid))
		if s, ok := a["sketch"].(map[string]any); ok {
			var b []byte
			var err error
			if inline, ok := s["png"].(string); ok {
				if len(inline) > uploadChunkChars || !base64Re.MatchString(inline) {
					err = errors.New("the inline sketch is too large")
				} else if b, err = base64.StdEncoding.DecodeString(inline); err != nil {
					err = errors.New("the inline sketch is not valid base64")
				}
			} else {
				id, _ := s["upload"].(string)
				b, _, err = completedUpload(key, round, id, "sketch")
			}
			if err == nil && !bytes.HasPrefix(b, pngMagic) {
				err = errors.New("the sketch is not a PNG")
			}
			if err == nil {
				var path string
				if path, err = saveMedia(root, req.ID, base+"-sketch.png", b); err == nil {
					m["sketch"], m["sketchBytes"] = path, len(b)
				}
			}
			if err != nil {
				errs = append(errs, "sketch: "+err.Error())
			}
		}
		if s, ok := a["audio"].(map[string]any); ok {
			id, _ := s["upload"].(string)
			b, mime, err := completedUpload(key, round, id, "audio")
			if err == nil && !audioLooksLike(b, mime) {
				err = fmt.Errorf("the recording is not %s", mime)
			}
			var path string
			if err == nil {
				path, err = saveMedia(root, req.ID, base+"-voice"+audioTypes[mime], b)
			}
			if err != nil {
				errs = append(errs, "audio: "+err.Error())
			} else {
				m["audio"], m["audioBytes"] = path, len(b)
				if secs, ok := s["seconds"].(float64); ok && secs >= 0 {
					m["audioSeconds"] = min(secs, 3600)
				}
				if !told && slow != nil {
					slow()
					told = true
				}
				text, status, note := transcribe(path, os.Getenv, exec.LookPath)
				m["transcription"] = status
				if text != "" {
					m["transcript"] = text
				}
				if note != "" {
					m["transcriptionNote"] = note
				}
			}
		}
		if len(errs) > 0 {
			m["mediaErrors"] = errs
		}
		out[qid] = m
	}
	forgetUploads(key)
	return out
}

func questionList(data map[string]any) []any {
	qs, _ := data["questions"].([]any)
	if qs == nil {
		if typed, ok := data["questions"].([]map[string]any); ok {
			for _, q := range typed {
				qs = append(qs, q)
			}
		}
	}
	return qs
}

// ---- transcription, on this host --------------------------------------------------------------

type transcriber struct {
	name string
	argv []string // {audio}, {wav} and {outdir} are filled in
	wav  bool     // needs the recording as 16 kHz mono WAV first (ffmpeg)
}

const transcribeHelp = "install whisper (pip install openai-whisper) or whisper-ctranslate2 (faster-whisper), " +
	"or whisper.cpp with BEAGLE_WHISPER_MODEL=<model .bin> and ffmpeg, or set BEAGLE_TRANSCRIBE to a command " +
	"that prints the transcript of {audio}"

// findTranscriber picks the command: BEAGLE_TRANSCRIBE if set ("off" switches it off), else a whisper
// on PATH. Returns nil and why when there is none.
func findTranscriber(env func(string) string, lookPath func(string) (string, error)) (*transcriber, string) {
	if cmd := strings.TrimSpace(env("BEAGLE_TRANSCRIBE")); cmd != "" {
		if strings.EqualFold(cmd, "off") || strings.EqualFold(cmd, "none") {
			return nil, "transcription is switched off (BEAGLE_TRANSCRIBE=off)"
		}
		argv, err := splitCommandLine(cmd)
		if err != nil || len(argv) == 0 {
			return nil, "BEAGLE_TRANSCRIBE is not a command line: " + fmt.Sprint(err)
		}
		t := &transcriber{name: argv[0], argv: argv}
		hasInput := false
		for _, a := range argv {
			if strings.Contains(a, "{wav}") {
				t.wav, hasInput = true, true
			}
			if strings.Contains(a, "{audio}") {
				hasInput = true
			}
		}
		if !hasInput {
			t.argv = append(t.argv, "{audio}")
		}
		return t, ""
	}
	model := strings.TrimSpace(env("BEAGLE_WHISPER_MODEL"))
	lang := strings.TrimSpace(env("BEAGLE_WHISPER_LANGUAGE"))
	// whisper.cpp needs a model file and WAV input.
	if model != "" {
		if st, err := os.Stat(model); err == nil && st.Mode().IsRegular() {
			if _, err := lookPath("ffmpeg"); err == nil {
				for _, bin := range []string{"whisper-cli", "whisper-cpp", "whisper.cpp"} {
					if p, err := lookPath(bin); err == nil {
						argv := []string{p, "-m", model, "-f", "{wav}", "-nt", "-np"}
						if lang != "" {
							argv = append(argv, "-l", lang)
						}
						return &transcriber{name: bin, argv: argv, wav: true}, ""
					}
				}
			}
		}
	}
	for _, bin := range []string{"whisper-ctranslate2", "whisper"} {
		if p, err := lookPath(bin); err == nil {
			name := model
			if name == "" || strings.ContainsAny(name, `/\`) {
				name = "base"
			}
			argv := []string{p, "{audio}", "--model", name, "--output_format", "txt", "--output_dir", "{outdir}"}
			if lang != "" {
				argv = append(argv, "--language", lang)
			}
			return &transcriber{name: bin, argv: argv}, ""
		}
	}
	return nil, "no transcriber on this host"
}

// splitCommandLine splits on spaces, honouring "double" and 'single' quotes. No shell runs it.
func splitCommandLine(s string) ([]string, error) {
	var out []string
	var cur strings.Builder
	var quote rune
	in := false
	for _, r := range s {
		switch {
		case quote != 0:
			if r == quote {
				quote = 0
			} else {
				cur.WriteRune(r)
			}
		case r == '"' || r == '\'':
			quote, in = r, true
		case r == ' ' || r == '\t':
			if in {
				out = append(out, cur.String())
				cur.Reset()
				in = false
			}
		default:
			cur.WriteRune(r)
			in = true
		}
	}
	if quote != 0 {
		return nil, errors.New("unclosed quote")
	}
	if in {
		out = append(out, cur.String())
	}
	return out, nil
}

// capWriter keeps the first n bytes written to it and drops the rest.
type capWriter struct {
	buf bytes.Buffer
	n   int
}

func (w *capWriter) Write(p []byte) (int, error) {
	if room := w.n - w.buf.Len(); room > 0 {
		if len(p) > room {
			w.buf.Write(p[:room])
		} else {
			w.buf.Write(p)
		}
	}
	return len(p), nil
}

// transcribe runs the host's transcriber on the saved recording. status is done | unavailable |
// failed; note says why, and always where the audio is when there is no transcript.
func transcribe(audio string, env func(string) string, lookPath func(string) (string, error)) (text, status, note string) {
	t, why := findTranscriber(env, lookPath)
	if t == nil {
		return "", "unavailable", fmt.Sprintf("transcription unavailable (%s) — audio saved at %s; to transcribe, %s", why, audio, transcribeHelp)
	}
	secs := defaultTranscribeSec
	if v, err := strconv.Atoi(strings.TrimSpace(env("BEAGLE_TRANSCRIBE_TIMEOUT"))); err == nil && v > 0 {
		secs = min(v, 1800)
	}
	ctx, cancel := context.WithTimeout(context.Background(), time.Duration(secs)*time.Second)
	defer cancel()
	outdir, err := os.MkdirTemp("", "beagle-transcribe-")
	if err != nil {
		return "", "failed", fmt.Sprintf("transcription failed (no temp directory) — audio saved at %s", audio)
	}
	defer os.RemoveAll(outdir)
	fail := func(why string) (string, string, string) {
		return "", "failed", fmt.Sprintf("transcription with %s failed (%s) — audio saved at %s", t.name, why, audio)
	}
	wav := ""
	if t.wav {
		ff, err := lookPath("ffmpeg")
		if err != nil {
			return fail("it needs ffmpeg to convert the recording to WAV, and there is none on PATH")
		}
		wav = filepath.Join(outdir, "audio.wav")
		conv := exec.CommandContext(ctx, ff, "-nostdin", "-loglevel", "error", "-y", "-i", audio, "-ar", "16000", "-ac", "1", "-c:a", "pcm_s16le", wav)
		if err := conv.Run(); err != nil {
			return fail("ffmpeg could not convert the recording: " + err.Error())
		}
	}
	argv := make([]string, len(t.argv))
	for i, a := range t.argv {
		a = strings.ReplaceAll(a, "{audio}", audio)
		a = strings.ReplaceAll(a, "{wav}", wav)
		argv[i] = strings.ReplaceAll(a, "{outdir}", outdir)
	}
	cmd := exec.CommandContext(ctx, argv[0], argv[1:]...)
	cmd.Dir = outdir
	cmd.WaitDelay = 5 * time.Second
	stdout := &capWriter{n: maxTranscriptChars * 4}
	stderr := &capWriter{n: 2048}
	cmd.Stdout, cmd.Stderr = stdout, stderr
	if err := cmd.Run(); err != nil {
		if ctx.Err() != nil {
			return fail(fmt.Sprintf("no transcript within %d seconds; set BEAGLE_TRANSCRIBE_TIMEOUT", secs))
		}
		last := strings.TrimSpace(stderr.buf.String())
		if len(last) > 300 {
			last = last[len(last)-300:]
		}
		return fail(strings.TrimSpace(err.Error() + " " + last))
	}
	out := strings.TrimSpace(stdout.buf.String())
	// The python whispers write <name>.txt into the output directory and print progress to stdout.
	if files, _ := filepath.Glob(filepath.Join(outdir, "*.txt")); len(files) > 0 {
		if b, err := os.ReadFile(files[0]); err == nil {
			out = strings.TrimSpace(string(b))
		}
	}
	if out == "" {
		return "", "failed", fmt.Sprintf("%s heard no speech — audio saved at %s", t.name, audio)
	}
	return clip(out, maxTranscriptChars), "done", ""
}
