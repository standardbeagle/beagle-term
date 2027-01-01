package main

import (
	"encoding/json"
	"errors"
	"fmt"
	"io"
	"os"
	"strings"
	"time"
)

// The branches of a project whose work is not merged (docs/design/backlog/DESIGN.md §11). The host's session server knows
// them and decides what holds new work up; this prints them, and asks to merge one or to drop it.

const branchesUsage = `bctl branches — the work of a project that is not merged

Usage:
  bctl branches [list] [--project P] [--json]
                                    Every branch with work that is not merged: what is on it, its pull
                                    request, and whether somebody works on it. Its work belongs on
                                    main, or on the branch its pull request or its item names; one
                                    whose pull request was merged is finished. One that nobody has
                                    touched for a day is left over: no new item of the project starts
                                    until it is merged or dropped. A branch that only keeps
                                    pictures or videos and shares no commit with main (those a pull
                                    request shows) is not listed and holds nothing up
  bctl branches merge BRANCH [--project P]
                                    Queue an agent, before all others, that merges it
  bctl branches drop BRANCH --reason WHY [--tip COMMIT] [--project P]
                                    Give its work up, on record: the worktree, the branch and its
                                    copy on the remote go at once, and a copy of the commits and
                                    changed files is kept for 90 days, without what git ignores.
                                    --tip: refused if the branch is at another commit

  bctl branches cleanup [--all] [--json]
                                    What this host's session server removes once its work is merged:
                                    worktree, branch and the copy on the remote. Which ones go with
                                    the next run, which can't be told, and what was removed. With
                                    --all also what stays, and why. Changes nothing
  bctl branches undo ID             Bring one of those back: branch, worktree and copy. Possible for
                                    90 days; files git ignored are not in it. The user's or the operator's
  bctl branches setting [off|report|auto] [--limit N] [--keep-file PATTERN]...
                                    Show or change that. off: never looks. report: says what it would
                                    do. auto (default): does it. --limit: at most N branches in one
                                    run. --keep-file: the names of ignored files a folder stays for,
                                    in place of the ones now set; --keep-file default: the built-in
                                    ones. A change is the user's or the operator's

--project: a key, name or path inside a checkout. Default: the project of your working directory.
--host H, on every command: the session server of another host.`

type projectBranch struct {
	Name        string  `json:"name"`
	Tip         string  `json:"tip"`
	Standing    string  `json:"standing"`
	Commits     *int    `json:"commits"`
	Uncommitted *int    `json:"uncommitted"`
	ChangedAt   *int64  `json:"changedAt"`
	By          *string `json:"by"`
	Worktree    *string `json:"worktree"`
	// Target is the branch its commits are counted against; nil: the default one.
	Target      *string `json:"target"`
	RequestTold bool    `json:"requestTold"`
	Request     *struct {
		Number int     `json:"number"`
		State  string  `json:"state"`
		URL    *string `json:"url"`
	} `json:"request"`
}

type projectBranches struct {
	Problem  *string         `json:"problem"`
	Branches []projectBranch `json:"branches"`
	Dropped  []struct {
		Branch string `json:"branch"`
		Reason string `json:"reason"`
		By     string `json:"by"`
		At     int64  `json:"at"`
	} `json:"dropped"`
}

var branchStandings = map[string]string{"leftover": "left over", "proposed": "pull request open", "at-work": "being worked on", "untold": "could not be read"}

// holds says what is on a branch that is not merged.
func (b projectBranch) holds() string {
	var parts []string
	count := func(n *int, one, many string) {
		switch {
		case n == nil:
		case *n == 1:
			parts = append(parts, "1 "+one)
		case *n > 1:
			parts = append(parts, fmt.Sprintf("%d %s", *n, many))
		}
	}
	count(b.Commits, "commit", "commits")
	count(b.Uncommitted, "file not committed", "files not committed")
	if target := deref(b.Target); target != "" {
		parts = append(parts, "not on "+target)
	}
	switch {
	case b.Request != nil:
		parts = append(parts, fmt.Sprintf("#%d %s", b.Request.Number, b.Request.State))
	case !b.RequestTold:
		parts = append(parts, "its pull request could not be read")
	}
	return strings.Join(parts, ", ")
}

func printBranches(out io.Writer, r projectBranches, when func(int64) string) {
	if r.Problem != nil {
		fmt.Fprintln(out, "Not everything could be read:", *r.Problem)
	}
	if len(r.Branches) == 0 && r.Problem == nil {
		fmt.Fprintln(out, "All its work is merged")
	}
	for _, b := range r.Branches {
		standing, ok := branchStandings[b.Standing]
		if !ok {
			standing = b.Standing
		}
		fmt.Fprintf(out, "%s  %s\n    %s\n", b.Name, standing, b.holds())
		last := []string{}
		if b.ChangedAt != nil {
			last = append(last, "last changed "+when(*b.ChangedAt))
		}
		if by := deref(b.By); by != "" {
			last = append(last, "by "+by)
		}
		if tree := deref(b.Worktree); tree != "" {
			last = append(last, "in "+tree)
		}
		if len(last) > 0 {
			fmt.Fprintln(out, "    "+strings.Join(last, " "))
		}
	}
	for _, d := range r.Dropped {
		fmt.Fprintf(out, "%s  dropped %s by %s: %s\n", d.Branch, when(d.At), d.By, d.Reason)
	}
}

func cmdBranches(args []string) {
	if len(args) > 0 && (args[0] == "--help" || args[0] == "-h" || args[0] == "help") {
		fmt.Fprintln(os.Stderr, branchesUsage)
		return
	}
	host, rest := takeHostFlag(args)
	c, err := connectForOp(host)
	if err != nil {
		fatal(err.Error())
	}
	defer c.Close()
	os.Exit(runBranches(c, rest, os.Getwd, os.Stdout, os.Stderr))
}

func runBranches(c caller, args []string, getwd func() (string, error), out, errOut io.Writer) int {
	usage := func(text string) int {
		fmt.Fprintln(errOut, "bctl branches:", text)
		return 2
	}
	verb := "list"
	if len(args) > 0 && !strings.HasPrefix(args[0], "-") {
		verb, args = args[0], args[1:]
	}
	if contains([]string{"cleanup", "undo", "setting"}, verb) {
		return runMergedCleanup(c, verb, args, out, errOut)
	}
	var branch, asJSON string
	values := map[string]string{}
	allowed := map[string]string{"list": "--project --json", "merge": "--project", "drop": "--project --reason --tip"}[verb]
	if allowed == "" {
		return usage("unknown command " + verb)
	}
	for i := 0; i < len(args); i++ {
		a := args[i]
		switch {
		case !strings.HasPrefix(a, "-"):
			if verb == "list" || branch != "" {
				return usage("unexpected " + a)
			}
			branch = a
		case !contains(strings.Fields(allowed), a):
			return usage("unknown flag " + a)
		case a == "--json":
			asJSON = a
		case i+1 >= len(args):
			return usage(a + " needs a value")
		default:
			i++
			values[a] = args[i]
		}
	}
	if verb != "list" && branch == "" {
		return usage(verb + " needs a branch")
	}
	if verb == "drop" && strings.TrimSpace(values["--reason"]) == "" {
		return usage("say why with --reason")
	}
	project := values["--project"]
	if project == "" {
		wd, err := getwd()
		if err != nil {
			fmt.Fprintln(errOut, "bctl branches:", err)
			return 1
		}
		project = wd
	}
	r, err := branchesCall(c, verb, project, branch, values["--tip"], values["--reason"])
	if err != nil {
		fmt.Fprintln(errOut, "bctl branches:", err)
		return 1
	}
	if asJSON != "" {
		fmt.Fprintln(out, string(r))
		return 0
	}
	switch verb {
	case "list":
		var list projectBranches
		if err := json.Unmarshal(r, &list); err != nil {
			fmt.Fprintln(errOut, "bctl branches: the answer could not be read:", err)
			return 1
		}
		printBranches(out, list, func(ms int64) string { return clockText(time.UnixMilli(ms), time.Now()) })
	case "merge":
		var a struct {
			Item    backlogItem `json:"item"`
			Already bool        `json:"already"`
		}
		if err := json.Unmarshal(r, &a); err != nil {
			fmt.Fprintln(errOut, "bctl branches: the answer could not be read:", err)
			return 1
		}
		fmt.Fprintln(out, a.Item.ID)
		if a.Already {
			fmt.Fprintln(errOut, "an item for it is in the backlog already")
		}
	case "drop":
		var a struct {
			Later bool `json:"later"`
		}
		_ = json.Unmarshal(r, &a)
		fmt.Fprintf(out, "%s is dropped; a copy of its commits and changed files is kept for 90 days\n", branch)
		if a.Later {
			fmt.Fprintln(errOut, "the branch itself goes once nobody uses its folder and its remote answers")
		}
	}
	return 0
}

// branchesCall asks the server. A drop names the commit it is about: without one it is what the list says now.
func branchesCall(c caller, verb, project, branch, tip, reason string) (json.RawMessage, error) {
	call := func(method string, params map[string]any) (json.RawMessage, error) {
		params["project"] = project
		r, err := c.Call(method, params)
		if err != nil {
			return nil, errors.New(backlogRefusalText(err))
		}
		return r, nil
	}
	switch verb {
	case "merge":
		return call("backlog.mergeBranch", map[string]any{"branch": branch})
	case "drop":
		if tip == "" {
			r, err := call("backlog.branches", map[string]any{})
			if err != nil {
				return nil, err
			}
			var list projectBranches
			if err := json.Unmarshal(r, &list); err != nil {
				return nil, err
			}
			for _, b := range list.Branches {
				if b.Name == branch {
					tip = b.Tip
				}
			}
			if tip == "" {
				return nil, fmt.Errorf("no branch %s with work that is not merged", branch)
			}
		}
		return call("backlog.dropBranch", map[string]any{"branch": branch, "tip": tip, "reason": reason})
	}
	return call("backlog.branches", map[string]any{})
}
