package main

import (
	"encoding/json"
	"errors"
	"fmt"
	"io"
	"os"
	"strconv"
	"strings"
	"text/tabwriter"
	"time"
)

// bctl cleanup …: the old transcripts and temporary folders this host's session server cleans up, and putting a transcript
// back (docs/features/disk-cleanup.md). The daemon owns the rules and does the work (Cleanup/DiskCleanup.cs); this file only
// asks and prints.

const cleanupUsage = `bctl cleanup — old transcripts and temporary folders this host's session server cleans up

  bctl cleanup [list] [<path>] [--fresh] [--all] [--json]
        What a pass would do now, and why: due (a pass cleans it up), unproven (whether it may go can't be told, so it
        stays), and with --all or a path also stays and early (not old enough yet). Then what was done. With a path:
        only that, what is in it and what it is in. --fresh looks at the disk again first. Changes nothing.
  bctl cleanup run [--json]
        One pass now, as in auto: cleans up what is due, up to the limit. The user's or the operator's.
  bctl cleanup undo <id|path|thread id> [--json]
        Put a trimmed transcript back as it was, with what was written to it since. Possible while its original is kept
        (12 hours, unless cleanup.kdl says otherwise). A removed folder can't be put back. The user's or the operator's.
  bctl cleanup setting [off|report|auto] [--limit N] [--json]
        Show or change the setting. off: never looks. report (default): writes down what it would do. auto: does it.
        --limit: at most N files and folders in one pass. A change is the user's or the operator's.
The folders, the ages and what is always kept are in cleanup.kdl in the server's data folder.
Every command takes --host.`

func init() {
	// The daemon refuses a terminal these by its token, so send it when there is one.
	callerTokenMethods = append(callerTokenMethods, "cleanup.run", "cleanup.undo", "cleanup.setting")
	declareTargets("cleanup", map[string]int{"undo": 1})
}

type cleanupItem struct {
	Kind    string `json:"kind"`
	Path    string `json:"path"`
	Verdict string `json:"verdict"`
	Why     string `json:"why"`
	Bytes   int64  `json:"bytes"`
}

type cleanupRecord struct {
	ID        string `json:"id"`
	Kind      string `json:"kind"`
	Path      string `json:"path"`
	State     string `json:"state"`
	ChangedAt int64  `json:"changedAt"`
	Why       string `json:"why"`
	Bytes     int64  `json:"bytes"`
	Problem   string `json:"problem"`
}

type cleanupList struct {
	Supported     bool            `json:"supported"`
	GoesOn        bool            `json:"goesOn"`
	Problem       string          `json:"problem"`
	Mode          string          `json:"mode"`
	Pinned        bool            `json:"pinned"`
	Limit         int             `json:"limit"`
	Unread        int             `json:"unread"`
	OriginalHours float64         `json:"originalHours"`
	Counts        map[string]int  `json:"counts"`
	DueBytes      int64           `json:"dueBytes"`
	DueByAge      int             `json:"dueByAge"`
	Items         []cleanupItem   `json:"items"`
	Records       []cleanupRecord `json:"records"`
	Freed         int64           `json:"freed"`
}

func cleanupRefusalText(err error) string {
	var rpc *RPCError
	if !errors.As(err, &rpc) {
		return err.Error()
	}
	switch {
	case rpc.Reason() == "terminal-refused":
		return rpc.Message + " (run it from the window, or from a shell that is not one of this host's terminals)"
	case rpc.Code == -32601:
		return "this session server is too old to clean up its disk; reconnect from the window to update it"
	}
	return rpc.Message
}

// cleanupBytes is a size for a person; less than nothing when an original was put back.
func cleanupBytes(n int64) string {
	switch {
	case n < 0:
		return "-" + cleanupBytes(-n)
	case n < 1<<10:
		return fmt.Sprintf("%d B", n)
	}
	return formatBytes(uint64(n))
}

func runCleanup(c caller, sub string, args []string, asJSON bool, out, errOut io.Writer) int {
	fail := func(format string, a ...any) int {
		return failSaid(errOut, "bctl: ", format, a...)
	}
	// ask calls the daemon, and prints its answer as it came with --json; else show prints it.
	ask := func(method string, params map[string]any, answer any, show func()) int {
		raw, err := c.Call(method, params)
		if err != nil {
			return fail("%s", cleanupRefusalText(err))
		}
		if asJSON {
			fmt.Fprintln(out, string(raw))
			return 0
		}
		if err := json.Unmarshal(raw, answer); err != nil {
			return fail("cleanup: the session server's answer can't be read: %v", err)
		}
		show()
		return 0
	}
	switch sub {
	case "list":
		params := map[string]any{}
		all := hasFlag(args, "--all")
		if hasFlag(args, "--fresh") {
			params["fresh"] = true
		}
		args = dropFlag(dropFlag(args, "--all"), "--fresh")
		if len(args) > 1 || len(args) == 1 && !strings.HasPrefix(args[0], "/") {
			return fail("cleanup list: takes one whole path, --fresh and --all (bctl cleanup --help)")
		}
		if len(args) == 1 {
			params["path"] = args[0]
			all = true
		}
		var r cleanupList
		return ask("cleanup.list", params, &r, func() { printCleanup(out, r, all) })
	case "run":
		if len(args) != 0 {
			return fail("cleanup run: unexpected %q (bctl cleanup --help)", strings.Join(args, " "))
		}
		var r struct {
			Done   []cleanupRecord `json:"done"`
			GoesOn bool            `json:"goesOn"`
		}
		return ask("cleanup.run", map[string]any{}, &r, func() {
			for _, d := range r.Done {
				fmt.Fprintln(out, cleanupRecordText(d))
			}
			if r.GoesOn {
				fmt.Fprintln(out, "still cleaning up; bctl cleanup list shows what was done")
			} else if len(r.Done) == 0 {
				fmt.Fprintln(out, "nothing was due")
			}
		})
	case "undo":
		if len(args) != 1 {
			return fail("cleanup undo: takes the id of one clean-up, the transcript's path or its thread's id")
		}
		var r struct {
			Record *cleanupRecord `json:"record"`
			GoesOn bool           `json:"goesOn"`
		}
		return ask("cleanup.undo", map[string]any{"name": args[0]}, &r, func() {
			if r.Record == nil || r.GoesOn {
				fmt.Fprintln(out, "still being put back; bctl cleanup list shows when it is done")
				return
			}
			fmt.Fprintln(out, cleanupRecordText(*r.Record))
		})
	case "setting":
		params := map[string]any{}
		if v, rest := takeStringFlag(args, "--limit"); v != "" || hasFlag(args, "--limit") {
			args = rest
			n, err := strconv.Atoi(v)
			if err != nil || n < 1 {
				return fail("cleanup setting: --limit takes a number from 1")
			}
			params["limit"] = n
		}
		if len(args) > 1 {
			return fail("cleanup setting: one of off, report, auto")
		}
		if len(args) == 1 {
			params["mode"] = args[0]
		}
		var r cleanupList
		return ask("cleanup.setting", params, &r, func() { fmt.Fprintln(out, cleanupSetting(r)) })
	}
	return fail("cleanup: unknown subcommand %q (bctl cleanup --help)", sub)
}

func cleanupSetting(r cleanupList) string {
	pinned := ""
	if r.Pinned {
		pinned = ", set by the server's BEAGLE_DISK_CLEANUP"
	}
	return fmt.Sprintf("cleaning up the disk: %s%s, at most %d in one pass", r.Mode, pinned, r.Limit)
}

func cleanupRecordText(r cleanupRecord) string {
	problem := ""
	if r.Problem != "" {
		problem = "; " + r.Problem
	}
	size := cleanupBytes(r.Bytes)
	switch r.State {
	case "reported":
		return fmt.Sprintf("would free %s: %s (%s)", size, r.Path, r.Why)
	case "trimmed":
		return fmt.Sprintf("trimmed, %s freed: %s%s; bctl cleanup undo %s", size, r.Path, problem, r.ID)
	case "freed":
		return fmt.Sprintf("freed %s: %s (%s)", size, r.Path, r.Why)
	case "planned":
		return fmt.Sprintf("being cleaned up: %s%s", r.Path, problem)
	case "puttingBack":
		return fmt.Sprintf("being put back: %s%s", r.Path, problem)
	case "putBack":
		return fmt.Sprintf("put back: %s", r.Path)
	case "takenBack":
		return fmt.Sprintf("left alone after all: %s%s", r.Path, problem)
	}
	return fmt.Sprintf("%s: %s%s", r.State, r.Path, problem)
}

func printCleanup(out io.Writer, r cleanupList, all bool) {
	if !r.Supported {
		fmt.Fprintln(out, "nothing is cleaned up here: only the main session server of a Linux host does it (WSL and SSH included)")
		return
	}
	fmt.Fprintf(out, "%s; %s freed so far\n", cleanupSetting(r), cleanupBytes(r.Freed))
	if r.Problem != "" {
		fmt.Fprintln(out, r.Problem)
	}
	if r.GoesOn {
		fmt.Fprintln(out, "still looking at the disk; ask again in a minute")
	} else {
		fmt.Fprintf(out, "%d due (%s), %d unproven, %d stay, %d not old enough\n", r.Counts["due"], cleanupBytes(r.DueBytes), r.Counts["unproven"], r.Counts["stays"], r.Counts["early"])
		if r.DueByAge > 0 {
			fmt.Fprintf(out, "%d of the due ones go by their age alone: what makes them neither removes them nor says whose they are\n", r.DueByAge)
		}
	}
	if r.Unread > 0 {
		fmt.Fprintf(out, "%d more were not looked at this time\n", r.Unread)
	}
	w := tabwriter.NewWriter(out, 0, 0, 2, ' ', 0)
	shown, judged := 0, 0
	for _, n := range r.Counts {
		judged += n
	}
	for _, i := range r.Items {
		if !all && i.Verdict != "due" && i.Verdict != "unproven" {
			continue
		}
		if shown == 0 {
			fmt.Fprintln(w, "STATE\tSIZE\tPATH\tWHY")
		}
		shown++
		fmt.Fprintf(w, "%s\t%s\t%s\t%s\n", i.Verdict, cleanupBytes(i.Bytes), i.Path, i.Why)
	}
	_ = w.Flush()
	if all && judged > len(r.Items) {
		fmt.Fprintf(out, "%d more; name a path to see what is made of it\n", judged-len(r.Items))
	}
	for _, d := range r.Records {
		fmt.Fprintf(out, "%s  %s\n", clockText(time.UnixMilli(d.ChangedAt), time.Now()), cleanupRecordText(d))
	}
}

func cmdCleanup(args []string) {
	if len(args) > 0 && (args[0] == "--help" || args[0] == "-h" || args[0] == "help") {
		fmt.Fprintln(os.Stderr, cleanupUsage)
		return
	}
	sub := "list"
	if len(args) > 0 && !strings.HasPrefix(args[0], "-") && !strings.HasPrefix(args[0], "/") {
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
	os.Exit(runCleanup(c, sub, rest, asJSON, os.Stdout, os.Stderr))
}
