package main

import (
	"encoding/json"
	"errors"
	"fmt"
	"io"
	"strconv"
	"strings"
	"text/tabwriter"
	"time"
)

// bctl branches cleanup|undo|setting: the worktrees and branches this host's session server removes once their work is merged, and
// bringing one back (docs/features/merged-cleanup.md). The daemon owns the rules and does the work (Branches/MergedCleanup.cs); this
// file only asks and prints.

func init() {
	// The daemon refuses a terminal these by its token, so send it when there is one.
	callerTokenMethods = append(callerTokenMethods, "mergedCleanup.undo", "mergedCleanup.setting")
	declareTargets("branches", map[string]int{"merge": 1, "drop": 1, "undo": 1})
}

type mergedCleanupItem struct {
	Repository string `json:"repository"`
	Branch     string `json:"branch"`
	Worktree   string `json:"worktree"`
	Verdict    string `json:"verdict"`
	Why        string `json:"why"`
}

type mergedCleanupRecord struct {
	ID         string `json:"id"`
	Repository string `json:"repository"`
	Branch     string `json:"branch"`
	Worktree   string `json:"worktree"`
	Pushed     bool   `json:"pushed"`
	At         int64  `json:"at"`
	State      string `json:"state"`

	NotPushedBack bool `json:"notPushedBack"`
}

type mergedCleanupList struct {
	Mode      string                `json:"mode"`
	Pinned    bool                  `json:"pinned"`
	Limit     int                   `json:"limit"`
	KeepFiles []string              `json:"keepFiles"`
	Counts    map[string]int        `json:"counts"`
	Items     []mergedCleanupItem   `json:"items"`
	Records   []mergedCleanupRecord `json:"records"`
}

func mergedCleanupRefusalText(err error) string {
	var rpc *RPCError
	if !errors.As(err, &rpc) {
		return err.Error()
	}
	switch {
	case rpc.Reason() == "terminal-refused":
		return rpc.Message + " (run it from the window, or from a shell that is not one of this host's terminals)"
	case rpc.Code == -32601:
		return "this session server is too old to say what it removes after a merge; reconnect from the window to update it"
	}
	return rpc.Message
}

func (r mergedCleanupList) setting() string {
	pinned := ""
	if r.Pinned {
		pinned = ", set by the server's BEAGLE_MERGED_CLEANUP"
	}
	return fmt.Sprintf("removing merged work: %s%s, at most %d in one run", r.Mode, pinned, r.Limit)
}

func (r mergedCleanupRecord) text() string {
	what := []string{r.Branch}
	if r.Worktree != "" {
		what = append(what, r.Worktree)
	}
	if r.Pushed {
		what = append(what, "its copy on the remote")
	}
	of := strings.Join(what, ", ") + " (" + r.Repository + ")"
	switch r.State {
	case "gone":
		return "removed: " + of + "; bctl branches undo " + r.ID
	case "broughtBack":
		if r.NotPushedBack {
			return "brought back: " + of + "; its copy on the remote is not back: bctl branches undo " + r.ID + " tries again"
		}
		return "brought back: " + of
	case "going":
		return "being removed: " + of
	}
	return r.State + ": " + of
}

func (r mergedCleanupList) print(out io.Writer, all bool) {
	fmt.Fprintln(out, r.setting())
	fmt.Fprintf(out, "%d due, %d unproven, %d stay\n", r.Counts["due"], r.Counts["unproven"], r.Counts["stays"])
	w := tabwriter.NewWriter(out, 0, 0, 2, ' ', 0)
	shown, judged := 0, 0
	for _, n := range r.Counts {
		judged += n
	}
	for _, i := range r.Items {
		if !all && i.Verdict == "stays" {
			continue
		}
		if shown == 0 {
			fmt.Fprintln(w, "STATE\tBRANCH\tWHERE\tWHY")
		}
		shown++
		where := i.Worktree
		if where == "" {
			where = i.Repository
		}
		fmt.Fprintf(w, "%s\t%s\t%s\t%s\n", i.Verdict, i.Branch, where, i.Why)
	}
	_ = w.Flush()
	if all && judged > len(r.Items) {
		fmt.Fprintf(out, "%d more\n", judged-len(r.Items))
	}
	for _, d := range r.Records {
		fmt.Fprintf(out, "%s  %s\n", clockText(time.UnixMilli(d.At), time.Now()), d.text())
	}
}

func runMergedCleanup(c caller, verb string, args []string, out, errOut io.Writer) int {
	usage := func(text string) int {
		fmt.Fprintln(errOut, "bctl branches:", text)
		return 2
	}
	allowed := map[string]string{"cleanup": "--all --json", "undo": "--json", "setting": "--limit --keep-file --json"}[verb]
	var words []string
	var asJSON, all bool
	params := map[string]any{}
	keep := []string{}
	for i := 0; i < len(args); i++ {
		a := args[i]
		switch {
		case !strings.HasPrefix(a, "-"):
			words = append(words, a)
		case !contains(strings.Fields(allowed), a):
			return usage("unknown flag " + a)
		case a == "--json":
			asJSON = true
		case a == "--all":
			all = true
		case i+1 >= len(args):
			return usage(a + " needs a value")
		case a == "--limit":
			i++
			n, err := strconv.Atoi(args[i])
			if err != nil || n < 1 {
				return usage("--limit takes a number from 1")
			}
			params["limit"] = n
		default:
			i++
			// None at all brings the built-in ones back.
			if args[i] != "default" {
				keep = append(keep, args[i])
			}
			params["keepFiles"] = keep
		}
	}
	method := "mergedCleanup.list"
	switch {
	case verb == "undo" && len(words) != 1:
		return usage("undo takes the id of one removal, as bctl branches cleanup shows it")
	case verb == "undo":
		method, params["id"] = "mergedCleanup.undo", words[0]
	case verb == "setting" && len(words) > 1, verb == "cleanup" && len(words) > 0:
		return usage("unexpected " + words[len(words)-1])
	case verb == "setting":
		method = "mergedCleanup.setting"
		if len(words) == 1 {
			params["mode"] = words[0]
		}
	}
	raw, err := c.Call(method, params)
	if err != nil {
		fmt.Fprintln(errOut, "bctl branches:", mergedCleanupRefusalText(err))
		return 1
	}
	if asJSON {
		fmt.Fprintln(out, string(raw))
		return 0
	}
	var r struct {
		mergedCleanupList
		Record *mergedCleanupRecord `json:"record"`
	}
	if err := json.Unmarshal(raw, &r); err != nil {
		fmt.Fprintln(errOut, "bctl branches: the answer could not be read:", err)
		return 1
	}
	switch {
	case verb == "cleanup":
		r.print(out, all)
	case verb == "setting":
		fmt.Fprintln(out, r.setting())
		fmt.Fprintln(out, "a folder stays for an ignored file named", strings.Join(r.KeepFiles, " "))
	case r.Record != nil:
		fmt.Fprintln(out, r.Record.text())
	}
	return 0
}
