package main

// `bctl notice post --option …` / `notice wait` over the open Program Question Protocol: a notice that is only
// a question (title, body, options, key) is asked as a protocol round where the terminal offers one, and its id is
// the round's (q_…), which `notice wait` then waits on through the same protocol.

import (
	"encoding/json"
	"errors"
	"fmt"
	"io"
	"os"
	"strings"
	"time"
)

// questionOnly: the post asks a question and uses nothing the protocol lacks.
func (p noticePost) questionOnly() bool {
	return p.Question != nil && !p.Question.hasPreviews() && p.Question.Files == nil && p.Title != "" && p.Project == "" && p.Severity == "" && p.Category == "" &&
		p.Summary == "" && p.HTML == "" && p.Scope == "" && p.Demand == "" && p.Terminal == "" && p.Owner == "" && len(p.Actions) == 0 && (p.Kind == "" || p.Kind == "action")
}

// noticeRoundParams turns a notice question into question.ask params: one question, id "answer".
func noticeRoundParams(p noticePost, pid int) map[string]any {
	q := p.Question
	kind := "text"
	switch {
	case len(q.Options) > 0 && q.Multiple:
		kind = "multi"
	case len(q.Options) > 0:
		kind = "choice"
	}
	question := map[string]any{"id": askQuestionID, "kind": kind}
	if len(q.Options) > 0 {
		opts := make([]map[string]any, 0, len(q.Options))
		for _, o := range q.Options {
			m := map[string]any{"id": o.ID, "label": o.Label}
			if o.Detail != "" {
				m["detail"] = o.Detail
			}
			opts = append(opts, m)
		}
		question["options"] = opts
		if len(q.Recommended) > 0 {
			question["recommended"] = q.Recommended
		}
		// A round takes options alone unless told otherwise; a notice's question takes the user's words unless told not to.
		if q.FreeText == nil || *q.FreeText {
			question["freeText"] = true
		}
	}
	params := map[string]any{"title": p.Title, "questions": []any{question}, "app": "bctl", "bind": "process", "pid": pid}
	if p.Body != "" {
		params["body"] = p.Body
	}
	if p.Key != "" {
		params["key"] = p.Key
	}
	return params
}

// pqAskNotice asks p as a round. handled is false when the protocol is not available here (the caller posts a
// notice instead); otherwise err is the refusal, or raw/r the round as the terminal reported it.
func pqAskNotice(p noticePost, getenv func(string) string) (raw json.RawMessage, r *pqRound, handled bool, err error) {
	c, err := pqConnect(getenv)
	if err != nil {
		// No endpoint is not a fault (a terminal that is not BeagleTerm); one that is named and fails is said.
		if _, _, named := pqEnv(getenv); named {
			pqFallbackLog(fmt.Sprintf("bctl: program question not used (%v); posting a notice instead", err))
		}
		return nil, nil, false, nil
	}
	defer c.Close()
	if h, err := c.hello(); err != nil || h.Protocols["question"] == nil {
		why := "the terminal offers no question protocol"
		if err != nil {
			why = err.Error()
		}
		pqFallbackLog(fmt.Sprintf("bctl: program question not used (%s); posting a notice instead", why))
		return nil, nil, false, nil
	}
	raw, err = c.call("question.ask", noticeRoundParams(p, askerPid()))
	if err != nil {
		if errors.Is(err, errPQUnavailable) {
			return nil, nil, false, nil
		}
		return nil, nil, true, err
	}
	r, err = decodeRound(raw)
	if err != nil {
		return nil, nil, true, fmt.Errorf("unreadable reply: %v", err)
	}
	return raw, r, true, nil
}

// pqWaitRound waits up to d on round id through the protocol.
func pqWaitRound(id string, d time.Duration, getenv func(string) string) (json.RawMessage, *pqRound, error) {
	c, err := pqConnect(getenv)
	if err != nil {
		return nil, nil, err
	}
	defer c.Close()
	raw, err := c.call("question.wait", map[string]any{"id": id, "timeout": int(d.Seconds())})
	if err != nil {
		return nil, nil, err
	}
	r, err := decodeRound(raw)
	if err != nil {
		return nil, nil, fmt.Errorf("unreadable reply: %v", err)
	}
	return raw, r, nil
}

// isRoundID: a notice id that is a Program Question round's, which is waited on through the protocol.
func isRoundID(id string) bool { return strings.HasPrefix(id, "q_") }

// askNoticeQuestion asks p as a round for `notice post`, printing the id (or the reply with --json).
func askNoticeQuestion(p noticePost, getenv func(string) string, out, errOut io.Writer, asJSON bool) (string, int, bool) {
	raw, r, handled, err := pqAskNotice(p, getenv)
	if !handled {
		return "", 0, false
	}
	if err != nil {
		fmt.Fprintf(errOut, "bctl: notice post: %v\n", err)
		return "", 1, true
	}
	if asJSON {
		fmt.Fprintln(out, string(raw))
	} else {
		fmt.Fprintln(out, r.ID)
	}
	return r.ID, 0, true
}

// waitNoticeQuestion waits on a round and prints its answer as `notice wait` does (printNoticeAnswer). known is false, and nothing
// printed, when the round is not this terminal's (roundUnknown).
func waitNoticeQuestion(id string, d time.Duration, getenv func(string) string, out, errOut io.Writer, asJSON, wantsWords bool) (code int, known bool) {
	raw, r, err := pqWaitRound(id, d, getenv)
	if roundUnknown(err) {
		return 0, false
	}
	if err != nil {
		fmt.Fprintf(errOut, "bctl: notice wait: %v\n", err)
		return 1, true
	}
	if asJSON {
		fmt.Fprintln(out, string(raw))
	}
	switch r.State {
	case "answered":
		if !asJSON && r.Answer != nil {
			a := r.Answer.Questions[askQuestionID]
			printNoticeAnswer(out, errOut, a.Choices, a.Text, wantsWords)
		}
		return 0, true
	case "open":
		if !asJSON {
			fmt.Fprintln(errOut, "bctl: no answer before the timeout"+snoozedWords(r.SnoozedUntil, time.Now()))
		}
		return exitTimedOut, true
	default:
		if !asJSON {
			fmt.Fprintf(errOut, "bctl: the question was %s\n", r.State)
		}
		return noticeExitEnded, true
	}
}

// snoozedWords is what a wait that ran out adds when the user put the question off: the time in their own form, or nothing.
func snoozedWords(until string, now time.Time) string {
	at, err := time.Parse(time.RFC3339, until)
	if err != nil {
		return ""
	}
	return "; the user snoozed it until " + clockText(at, now)
}

// roundUnknown: the protocol knows no such round of this terminal's. It answers the same for another terminal's, on purpose;
// how that one ended is asked of the daemon (notice.waitAction).
func roundUnknown(err error) bool {
	var refused *pqError
	return errors.As(err, &refused) && refused.Reason == "not-found"
}

// roundWaitWire is what notice_wait returns for a round, in notice.waitAction's shape: {actionId, answer: {choices,
// labels, text, via}} once answered, {timedOut: true} while it is open; a round that closed without an answer is an
// error, as a dismissed notice is. labels maps choice ids through options when the caller knows them.
func roundWaitWire(r *pqRound, options []noticeOption) (string, error) {
	switch r.State {
	case "answered":
		a := pqAnswer{Choices: []string{}}
		if r.Answer != nil {
			if got, ok := r.Answer.Questions[askQuestionID]; ok {
				a = got
				if a.Choices == nil {
					a.Choices = []string{}
				}
			}
		}
		labels := make([]string, 0, len(a.Choices))
		for _, c := range a.Choices {
			label := c
			for _, o := range options {
				if o.ID == c {
					label = o.Label
				}
			}
			labels = append(labels, label)
		}
		answer := map[string]any{"noticeId": r.ID, "choices": a.Choices, "labels": labels, "text": a.Text, "via": "question"}
		if len(a.Choices) == 1 {
			answer["choice"] = a.Choices[0]
		}
		out := map[string]any{"actionId": "answer", "answer": answer}
		if r.Answer != nil {
			out["at"] = r.Answer.At
		}
		b, _ := json.Marshal(out)
		return string(b), nil
	case "open":
		out := map[string]any{"timedOut": true}
		if r.SnoozedUntil != "" {
			out["snoozedUntil"] = r.SnoozedUntil
		}
		b, err := json.Marshal(out)
		return string(b), err
	default:
		return "", fmt.Errorf("the question was %s", r.State)
	}
}

// askerPid is the process a posted question lives as long as: the program that ran bctl, past the throwaway
// shells an agent runs each command in (bash -c …), but never past the terminal's own shell (the session leader).
var askerPid = func() int { return askerPidFrom(os.Getppid(), readAskerStat) }

type askerStat struct {
	comm          string
	ppid, session int
}

func askerPidFrom(pid int, stat func(int) (askerStat, bool)) int {
	start := pid
	for i := 0; i < 8; i++ {
		s, ok := stat(pid)
		if !ok {
			return start
		}
		if !isShellName(s.comm) || s.session == pid || s.ppid <= 1 {
			return pid
		}
		pid = s.ppid
	}
	return start
}

func isShellName(comm string) bool {
	switch comm {
	case "sh", "bash", "dash", "zsh", "fish", "ksh", "ash", "busybox":
		return true
	}
	return false
}

// readAskerStat reads /proc/<pid>/stat (Linux; elsewhere nothing, and the parent is used as it is).
func readAskerStat(pid int) (askerStat, bool) {
	b, err := os.ReadFile(fmt.Sprintf("/proc/%d/stat", pid))
	if err != nil {
		return askerStat{}, false
	}
	s := string(b)
	open, close := strings.IndexByte(s, '('), strings.LastIndexByte(s, ')')
	if open < 0 || close < open || close+2 > len(s) {
		return askerStat{}, false
	}
	var st askerStat
	st.comm = s[open+1 : close]
	var state string
	if _, err := fmt.Sscanf(s[close+2:], "%s %d %d %d", &state, &st.ppid, new(int), &st.session); err != nil {
		return askerStat{}, false
	}
	return st, true
}
