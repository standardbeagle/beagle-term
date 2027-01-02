package main

import (
	"crypto/sha256"
	"encoding/base64"
	"encoding/hex"
	"encoding/json"
	"errors"
	"fmt"
	"io"
	"os"
	"os/exec"
	"path/filepath"
	"slices"
	"strings"
)

// bctl proof …: what a finished backlog item shows for itself (docs/features/proof.md). The item's agent hands it in; the daemon keeps it
// (Proof/ProofService.cs). A file goes there as bytes over the connection the command has, so it may be on another computer.

const proofUsage = `bctl proof — the video, presentation, report and press release facts a finished backlog item shows for itself

  bctl proof add ID KIND FILE --shows "one line" [--commit HASH] [--json]
        Hand in a file. KIND: video (.mp4, .webm), presentation or report (one .html file; pictures beside it are put into it),
        press-release (.md, the facts with their evidence; another model writes the text). It replaces what was handed in of that
        kind. The commit it was made at is the one checked out in this folder unless --commit names another.
  bctl proof skip ID KIND --why "the reason" [--json]
        Say why a kind does not apply or can't be made.
  bctl proof [list] [ID] [--project KEY] [--json]
        What was handed in, what is missing, and whether the user accepted it.
  bctl proof settings [--json]
        What this host asks for, what projects want otherwise, and how much is kept.
  bctl proof set [--project KEY] KIND=WHEN ... [--json]
        Change what is asked for. WHEN: always, when-it-applies or never. With --project these are all the project wants otherwise;
        none: it has the host's. It counts for items that start afterwards. Limits, the rule for old videos and the names that are
        taken out of texts are the user's, in Settings, Finished work.
An item's agent hands in for its own item only. Accepting it or sending it back is the user's, in the window or on the phone.
Every command takes --host.`

var proofKinds = []string{"video", "presentation", "report", "press-release"}

func init() {
	callerTokenMethods = append(callerTokenMethods, "proof.")
	declareTargets("proof", map[string]int{"add": 1, "skip": 1, "list": 1})
}

type proofRecord struct {
	ID      string   `json:"id"`
	Title   string   `json:"title"`
	Project string   `json:"projectName"`
	Stage   string   `json:"stage"`
	Missing []string `json:"missing"`
	Pieces  []struct {
		Kind     string `json:"kind"`
		Bytes    int64  `json:"bytes"`
		Shows    string `json:"shows"`
		Commit   string `json:"commit"`
		Withheld int    `json:"withheld"`
		GoneAt   string `json:"goneAt"`
	} `json:"pieces"`
	Reasons []struct {
		Kind string `json:"kind"`
		Why  string `json:"why"`
	} `json:"reasons"`
	Comment string `json:"comment"`
}

func proofRefusalText(err error) string {
	var rpc *RPCError
	if errors.As(err, &rpc) {
		if rpc.Code == -32601 {
			return "this session server is too old to take proof; reconnect from the window to update it"
		}
		return rpc.Message
	}
	return err.Error()
}

// commitHere is the commit checked out in a folder, or "": what was made outside a repository says none.
func commitHere(dir string) string {
	cmd := exec.Command("git", "rev-parse", "HEAD")
	cmd.Dir = dir
	b, err := cmd.Output()
	if err != nil {
		return ""
	}
	return strings.TrimSpace(string(b))
}

// addProof hands a file in. note: what its page names that will not show.
func addProof(c caller, id, kind, path, shows, commit string) (raw json.RawMessage, note string, err error) {
	if !slices.Contains(proofKinds, kind) {
		return nil, "", fmt.Errorf("the kind is one of %s", strings.Join(proofKinds, ", "))
	}
	var from io.ReaderAt
	var size int64
	if kind == "presentation" || kind == "report" {
		html, missing, err := readPage(os.ReadFile, path)
		if err != nil {
			return nil, "", err
		}
		from, size, note = strings.NewReader(html), int64(len(html)), missingNote(missing)
	} else {
		// A pipe or a device never ends, or waits for good.
		st, err := os.Stat(path)
		if err != nil {
			return nil, "", err
		}
		if !st.Mode().IsRegular() {
			return nil, "", fmt.Errorf("%s is no file", path)
		}
		f, err := os.Open(path)
		if err != nil {
			return nil, "", err
		}
		defer f.Close()
		from, size = f, st.Size()
	}
	sum := sha256.New()
	if _, err := io.Copy(sum, io.NewSectionReader(from, 0, size)); err != nil {
		return nil, "", err
	}
	params := map[string]any{"id": id, "kind": kind, "name": filepath.Base(path), "shows": shows, "bytes": size, "sha256": hex.EncodeToString(sum.Sum(nil))}
	if commit != "" {
		params["commit"] = commit
	}
	if raw, err = c.Call("proof.begin", params); err != nil {
		return nil, "", errors.New(proofRefusalText(err))
	}
	var begun struct {
		Upload    string `json:"upload"`
		PartBytes int    `json:"partBytes"`
	}
	if err := json.Unmarshal(raw, &begun); err != nil || begun.Upload == "" || begun.PartBytes <= 0 {
		return nil, "", errors.New("the session server's answer can't be read")
	}
	part := make([]byte, begun.PartBytes)
	for at := int64(0); at < size; {
		n, err := from.ReadAt(part[:min(int64(len(part)), size-at)], at)
		if n == 0 {
			return nil, "", fmt.Errorf("%s changed while it was read (%v)", path, err)
		}
		if raw, err = c.Call("proof.part", map[string]any{"upload": begun.Upload, "offset": at, "data": base64.StdEncoding.EncodeToString(part[:n])}); err != nil {
			return nil, "", errors.New(proofRefusalText(err))
		}
		at += int64(n)
	}
	return raw, note, nil
}

func proofStage(r proofRecord) string {
	switch r.Stage {
	case "open":
		return "at work"
	case "missing":
		return "finished, proof missing"
	case "handedIn":
		return "handed in"
	case "sentBack":
		return "sent back"
	}
	return r.Stage
}

func printProof(out io.Writer, r proofRecord) {
	fmt.Fprintf(out, "%s  %s  %s (%s)\n", r.ID, proofStage(r), r.Title, r.Project)
	for _, p := range r.Pieces {
		more := ""
		if p.Commit != "" {
			more += ", at " + clip(p.Commit, 10)
		}
		if p.Withheld > 0 {
			more += fmt.Sprintf(", %d private names taken out", p.Withheld)
		}
		if p.GoneAt != "" {
			more += ", deleted by the rule for old videos"
		}
		fmt.Fprintf(out, "  %s: %s (%s%s)\n", p.Kind, p.Shows, formatBytes(uint64(p.Bytes)), more)
	}
	for _, w := range r.Reasons {
		fmt.Fprintf(out, "  no %s: %s\n", w.Kind, w.Why)
	}
	if len(r.Missing) > 0 {
		fmt.Fprintf(out, "  missing: %s\n", strings.Join(r.Missing, ", "))
	}
	if r.Comment != "" {
		fmt.Fprintf(out, "  the user said: %s\n", r.Comment)
	}
}

func runProof(c caller, sub string, args []string, asJSON bool, out, errOut io.Writer) int {
	fail := func(format string, a ...any) int { return failSaid(errOut, "bctl: ", format, a...) }
	show := func(raw json.RawMessage) int {
		if asJSON {
			fmt.Fprintln(out, string(raw))
			return 0
		}
		var r struct {
			Proof  *proofRecord  `json:"proof"`
			Proofs []proofRecord `json:"proofs"`
			More   bool          `json:"more"`
		}
		if err := json.Unmarshal(raw, &r); err != nil {
			return fail("proof: the session server's answer can't be read: %v", err)
		}
		if r.Proof != nil {
			printProof(out, *r.Proof)
			return 0
		}
		for _, p := range r.Proofs {
			printProof(out, p)
		}
		if len(r.Proofs) == 0 {
			fmt.Fprintln(out, "no proof here")
		}
		if r.More {
			fmt.Fprintln(out, "older ones are not shown; name the item or the project")
		}
		return 0
	}
	switch sub {
	case "add":
		shows, rest := takeStringFlag(args, "--shows")
		commit, rest := takeStringFlag(rest, "--commit")
		if len(rest) != 3 || shows == "" {
			return fail(`usage: bctl proof add ID KIND FILE --shows "what it shows, in one line"`)
		}
		if commit == "" {
			commit = commitHere(".")
		}
		raw, note, err := addProof(c, rest[0], rest[1], rest[2], shows, commit)
		if err != nil {
			return fail("%s", err)
		}
		if note != "" {
			fmt.Fprintln(errOut, "bctl: "+note)
		}
		return show(raw)
	case "skip":
		why, rest := takeStringFlag(args, "--why")
		if len(rest) != 2 || why == "" {
			return fail(`usage: bctl proof skip ID KIND --why "the reason"`)
		}
		raw, err := c.Call("proof.skip", map[string]any{"id": rest[0], "kind": rest[1], "why": why})
		if err != nil {
			return fail("%s", proofRefusalText(err))
		}
		return show(raw)
	case "list":
		params := map[string]any{}
		project, rest := takeStringFlag(args, "--project")
		if project != "" {
			params["project"] = project
		}
		if len(rest) > 1 || len(rest) == 1 && strings.HasPrefix(rest[0], "-") {
			return fail("proof list: takes one item's id and --project (bctl proof --help)")
		}
		if len(rest) == 1 {
			params["id"] = rest[0]
		}
		raw, err := c.Call("proof.list", params)
		if err != nil {
			return fail("%s", proofRefusalText(err))
		}
		return show(raw)
	case "settings":
		if len(args) != 0 {
			return fail("usage: bctl proof settings")
		}
		return proofSettings(c, "proof.settings", nil, asJSON, out, errOut)
	case "set":
		project, rest := takeStringFlag(args, "--project")
		wishes := map[string]string{}
		for _, a := range rest {
			kind, when, ok := strings.Cut(a, "=")
			if !ok || !slices.Contains(proofKinds, kind) {
				return fail("%q: give KIND=WHEN, the kind one of %s", a, strings.Join(proofKinds, ", "))
			}
			wishes[kind] = when
		}
		if project == "" && len(wishes) == 0 {
			return fail("usage: bctl proof set [--project KEY] KIND=WHEN ...")
		}
		params := map[string]any{"wishes": wishes}
		if project != "" {
			params = map[string]any{"project": map[string]any{"key": project, "wishes": wishes}}
		}
		return proofSettings(c, "proof.set", params, asJSON, out, errOut)
	}
	return fail("proof: unknown subcommand %q (bctl proof --help)", sub)
}

func proofSettings(c caller, method string, params map[string]any, asJSON bool, out, errOut io.Writer) int {
	raw, err := c.Call(method, params)
	if err != nil {
		return failSaid(errOut, "bctl: ", "%s", proofRefusalText(err))
	}
	if asJSON {
		fmt.Fprintln(out, string(raw))
		return 0
	}
	var s struct {
		Wishes   map[string]string `json:"wishes"`
		Projects []struct {
			Key    string            `json:"key"`
			Wishes map[string]string `json:"wishes"`
		} `json:"projects"`
		PrivateCount int    `json:"privateCount"`
		TaskMb       int    `json:"taskMb"`
		HostGb       int    `json:"hostGb"`
		OldVideos    string `json:"oldVideos"`
		Writer       string `json:"writer"`
		Reviewer     string `json:"reviewer"`
		UsedBytes    uint64 `json:"usedBytes"`
		Problem      string `json:"problem"`
	}
	if err := json.Unmarshal(raw, &s); err != nil {
		return failSaid(errOut, "bctl: ", "proof: the session server's answer can't be read: %v", err)
	}
	words := func(wishes map[string]string) string {
		var all []string
		for _, kind := range proofKinds {
			if when := wishes[kind]; when != "" {
				all = append(all, kind+"="+when)
			}
		}
		return strings.Join(all, " ")
	}
	fmt.Fprintf(out, "asked for: %s\n", words(s.Wishes))
	for _, p := range s.Projects {
		fmt.Fprintf(out, "  %s: %s\n", p.Key, words(p.Wishes))
	}
	old := map[string]string{"keep": "kept", "when-full": "deleted, the oldest first, when it is full"}[s.OldVideos]
	if old == "" {
		old = "deleted after " + s.OldVideos + " days"
	}
	fmt.Fprintf(out, "kept: %s of %d GB, up to %d MB for a task; videos of accepted work are %s\n", formatBytes(s.UsedBytes), s.HostGb, s.TaskMb, old)
	if s.Writer != "" {
		fmt.Fprintf(out, "press releases and summaries: written by %s, reviewed by %s\n", s.Writer, s.Reviewer)
	}
	fmt.Fprintf(out, "names taken out of texts: %d\n", s.PrivateCount)
	if s.Problem != "" {
		fmt.Fprintln(out, s.Problem)
	}
	return 0
}

func cmdProof(args []string) {
	if len(args) > 0 && (args[0] == "--help" || args[0] == "-h" || args[0] == "help") {
		fmt.Fprintln(os.Stderr, proofUsage)
		return
	}
	sub := "list"
	if len(args) > 0 && !strings.HasPrefix(args[0], "-") && !strings.HasPrefix(args[0], "bl_") {
		sub, args = args[0], args[1:]
	}
	host, rest := takeHostFlag(args)
	asJSON := hasFlag(rest, "--json")
	rest = dropFlag(rest, "--json")
	c, err := connectForOp(host)
	if err != nil {
		fatal(err.Error())
	}
	defer c.Close()
	os.Exit(runProof(c, sub, rest, asJSON, os.Stdout, os.Stderr))
}
