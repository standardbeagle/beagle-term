package main

// program-ask: the standard helper of the Program Question Protocol (docs/protocols/program-question.md,
// "The program-ask helper"). The command line and the exit statuses are the SPEC's, not beaglectl's, so a script
// written against it works in any terminal that ships a conforming helper. The packages ship it as a copy of
// beaglectl named program-ask (as tmux-shim/tmux is), and `beaglectl ask` is the same thing under beaglectl's name.

import (
	"encoding/json"
	"errors"
	"fmt"
	"io"
	"os"
	"path/filepath"
	"strconv"
	"strings"
)

const (
	askAnswered    = 0
	askDismissed   = 1
	askExpired     = 2
	askOtherClosed = 3
	askTimedOut    = 4
	askUsage       = 64 // EX_USAGE: a usage error, or the terminal refused the request
	askUnavailable = 69 // EX_UNAVAILABLE: no protocol here — fall back
)

const programAskUsage = `usage: program-ask [--app NAME] --title TEXT [--body TEXT | --body-file PATH]
                   [--choice | --multi | --text | --confirm]
                   [--option ID=LABEL[:DETAIL]]... [--recommend ID]... [--free-text]
                   [--default ID-OR-TEXT] [--expires SECONDS] [--key KEY] [--thread ID]
                   [--timeout SECONDS]
       program-ask --json [--timeout SECONDS] < params.json

Asks the user through the terminal (the Program Question Protocol) and prints the answer:
the chosen option ids one per line, then an empty line and the user's own words if any
(--text prints only the words).

Exit status: 0 answered, 1 dismissed, 2 expired (with --default, the default was printed),
3 withdrawn or the asker is gone, 4 --timeout ran out, 64 usage error or refused,
69 the protocol is not available here (fall back to asking on the terminal).`

// isProgramAskName reports whether this binary was started as program-ask (the packages' copy).
func isProgramAskName(arg0 string) bool {
	base := strings.ToLower(filepath.Base(strings.ReplaceAll(arg0, `\`, "/")))
	return strings.TrimSuffix(base, ".exe") == "program-ask"
}

func cmdAsk(args []string) {
	os.Exit(programAskMain(args, os.Getenv, os.Stdin, os.ReadFile, os.Stdout, os.Stderr))
}

// askQuestionID is the id of the one question a flag-form round asks.
const askQuestionID = "answer"

func programAskMain(args []string, getenv func(string) string, stdin io.Reader, readFile func(string) ([]byte, error),
	out, errOut io.Writer) int {
	usage := func(format string, a ...any) int {
		fmt.Fprintf(errOut, "program-ask: "+format+"\n", a...)
		return askUsage
	}
	if hasFlag(args, "--help") || hasFlag(args, "-h") {
		fmt.Fprintln(out, programAskUsage)
		return 0
	}
	timeoutArg, args := takeStringFlag(args, "--timeout")
	var timeout *int
	if timeoutArg != "" {
		n, err := strconv.Atoi(timeoutArg)
		if err != nil || n < 0 {
			return usage("--timeout: whole seconds, 0 or more")
		}
		timeout = &n
	}

	var params map[string]any
	var kind string
	var defaultArg string
	jsonMode := hasFlag(args, "--json")
	if jsonMode {
		args = dropFlag(args, "--json")
		if len(args) > 0 {
			return usage("--json reads the round from standard input; unexpected %q", args[0])
		}
		raw, err := io.ReadAll(io.LimitReader(stdin, 1<<20))
		if err != nil {
			return usage("reading standard input: %v", err)
		}
		if err := json.Unmarshal(raw, &params); err != nil || params == nil {
			return usage("standard input is not a JSON object of question.ask params")
		}
		delete(params, "token")
	} else {
		var err error
		params, kind, defaultArg, err = askFlagParams(args, readFile)
		if err != nil {
			return usage("%v", err)
		}
	}
	// The helper holds its connection for the whole wait: if the script is killed, the round ends with it.
	delete(params, "bind")
	delete(params, "pid")
	if timeout != nil {
		params["wait"] = *timeout
	} else {
		params["wait"] = true
	}

	c, err := pqConnect(getenv)
	if err != nil {
		fmt.Fprintf(errOut, "program-ask: %v\n", err)
		return askUnavailable
	}
	defer c.Close()
	if h, err := c.hello(); err != nil || h.Protocols["question"] == nil {
		fmt.Fprintf(errOut, "program-ask: %v\n", errPQUnavailable)
		return askUnavailable
	}
	raw, err := c.call("question.ask", params)
	if err != nil {
		if errors.Is(err, errPQUnavailable) {
			fmt.Fprintf(errOut, "program-ask: %v\n", err)
			return askUnavailable
		}
		var pe *pqError
		if errors.As(err, &pe) {
			return usage("the terminal refused the question: %s", pe.Message)
		}
		fmt.Fprintf(errOut, "program-ask: %v\n", err)
		return askUnavailable
	}
	round, err := decodeRound(raw)
	if err != nil {
		fmt.Fprintf(errOut, "program-ask: unreadable reply: %v\n", err)
		return askUnavailable
	}
	if jsonMode {
		fmt.Fprintln(out, string(raw))
	}
	switch round.State {
	case "answered":
		if !jsonMode {
			printAskAnswer(out, kind, round)
		}
		return askAnswered
	case "open":
		// The wait ran out; closing the connection (deferred) ends the round.
		fmt.Fprintln(errOut, "program-ask: no answer before the timeout")
		return askTimedOut
	case "dismissed":
		return askDismissed
	case "expired":
		if !jsonMode && defaultArg != "" {
			if kind == "multi" {
				fmt.Fprintln(out, strings.Join(splitIDs(defaultArg), "\n"))
			} else {
				fmt.Fprintln(out, defaultArg)
			}
		}
		return askExpired
	default:
		return askOtherClosed
	}
}

// askFlagParams builds a one-question round from the flag form.
func askFlagParams(args []string, readFile func(string) ([]byte, error)) (map[string]any, string, string, error) {
	app, args := takeStringFlag(args, "--app")
	title, args := takeStringFlag(args, "--title")
	body, args := takeStringFlag(args, "--body")
	bodyFile, args := takeStringFlag(args, "--body-file")
	def, args := takeStringFlag(args, "--default")
	expires, args := takeStringFlag(args, "--expires")
	key, args := takeStringFlag(args, "--key")
	thread, args := takeStringFlag(args, "--thread")
	options, args := takeAllFlag(args, "--option")
	recommended, args := takeAllFlag(args, "--recommend")
	kinds := []string{}
	for _, k := range []string{"choice", "multi", "text", "confirm"} {
		if hasFlag(args, "--"+k) {
			kinds = append(kinds, k)
			args = dropFlag(args, "--"+k)
		}
	}
	freeText := hasFlag(args, "--free-text")
	args = dropFlag(args, "--free-text")
	if len(args) > 0 {
		return nil, "", "", fmt.Errorf("unexpected %q (program-ask --help)", args[0])
	}
	if title == "" {
		return nil, "", "", errors.New("--title is required")
	}
	if body != "" && bodyFile != "" {
		return nil, "", "", errors.New("give --body or --body-file, not both")
	}
	if bodyFile != "" {
		b, err := readBounded(readFile, bodyFile, 16*1024)
		if err != nil {
			return nil, "", "", fmt.Errorf("--body-file: %v", err)
		}
		body = string(b)
	}
	if len(kinds) > 1 {
		return nil, "", "", errors.New("give one of --choice, --multi, --text, --confirm")
	}
	kind := "text"
	if len(options) > 0 {
		kind = "choice"
	}
	if len(kinds) == 1 {
		kind = kinds[0]
	}
	q := map[string]any{"id": askQuestionID, "kind": kind}
	var opts []map[string]any
	for _, o := range options {
		parsed, err := parseNoticeOption(o)
		if err != nil {
			return nil, "", "", err
		}
		m := map[string]any{"id": parsed.ID, "label": parsed.Label}
		if parsed.Detail != "" {
			m["detail"] = parsed.Detail
		}
		opts = append(opts, m)
	}
	switch kind {
	case "text":
		if len(opts) > 0 || len(recommended) > 0 {
			return nil, "", "", errors.New("--text takes no --option or --recommend")
		}
	case "choice", "multi":
		if len(opts) < 2 {
			return nil, "", "", fmt.Errorf("--%s needs two --option or more", kind)
		}
	}
	if len(opts) > 0 {
		q["options"] = opts
	}
	if len(recommended) > 0 {
		q["recommended"] = recommended
	}
	if freeText {
		if kind != "choice" && kind != "multi" {
			return nil, "", "", errors.New("--free-text goes with --choice or --multi")
		}
		q["freeText"] = true
	}
	params := map[string]any{"title": title, "questions": []any{q}}
	if app != "" {
		params["app"] = app
	}
	if body != "" {
		params["body"] = body
	}
	if key != "" {
		params["key"] = key
	}
	if thread != "" {
		params["thread"] = thread
	}
	if expires != "" {
		n, err := strconv.Atoi(expires)
		if err != nil || n < 1 {
			return nil, "", "", errors.New("--expires: whole seconds, 1 or more")
		}
		params["expires"] = n
	}
	if def != "" {
		if expires == "" {
			return nil, "", "", errors.New("--default needs --expires: it is what you will use if the user does not answer in time")
		}
		if kind == "text" {
			q["default"] = def
		} else {
			q["default"] = splitIDs(def)
		}
	}
	return params, kind, def, nil
}

func splitIDs(s string) []string {
	var ids []string
	for _, p := range strings.Split(s, ",") {
		if p = strings.TrimSpace(p); p != "" {
			ids = append(ids, p)
		}
	}
	return ids
}

// printAskAnswer prints the flag form's answer: ids one per line, then an empty line and the text; --text prints
// only the text.
func printAskAnswer(out io.Writer, kind string, r *pqRound) {
	if r.Answer == nil {
		return
	}
	a, ok := r.Answer.Questions[askQuestionID]
	if !ok {
		return
	}
	text := ""
	if a.Text != nil {
		text = *a.Text
	}
	if kind == "text" {
		fmt.Fprintln(out, text)
		return
	}
	for _, id := range a.Choices {
		fmt.Fprintln(out, id)
	}
	if text != "" {
		fmt.Fprintln(out)
		fmt.Fprintln(out, text)
	}
}
