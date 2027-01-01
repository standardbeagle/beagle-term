package main

import (
	"encoding/json"
	"errors"
	"fmt"
	"io"
	"os"
	"path/filepath"
	"strings"
	"time"
)

// Whose a worktree is, what ends it and what still needs it (docs/features/lifetimes.md): the session server puts that on record before a
// worktree is made. This prints it, and does the same for a worktree bctl makes itself (agent_here.go).

const worktreeUsage = `bctl worktree — whose a worktree is

Usage:
  bctl worktree show [PATH] [--json]
                                    Who a worktree was made for, when it ends, and what still needs it.
                                    One that BeagleTerm did not make has no record, and is never
                                    removed for want of one. Default: the worktree you are in

--host H: the session server of another host; PATH is then a full path there.`

type lifetimeThing struct {
	Kind string `json:"kind"`
	Name string `json:"name"`
}

type lifetimeReply struct {
	Path   string `json:"path"`
	Exists bool   `json:"exists"`
	Record *struct {
		Owner struct {
			Kind string  `json:"kind"`
			ID   *string `json:"id"`
		} `json:"owner"`
		End struct {
			Kind string     `json:"kind"`
			At   *time.Time `json:"at"`
			Why  *string    `json:"why"`
		} `json:"end"`
		Made  time.Time       `json:"made"`
		Needs []lifetimeThing `json:"needs"`
		With  []lifetimeThing `json:"with"`
	} `json:"record"`
	NeededBy []lifetimeThing `json:"neededBy"`
}

var lifetimeOwners = map[string]string{"backlog-item": "the backlog item", "terminal": "the terminal", "session": "the session",
	"server": "the session server", "user": "the user"}

func thingsText(things []lifetimeThing) string {
	var all []string
	for _, t := range things {
		all = append(all, t.Kind+" "+t.Name)
	}
	return strings.Join(all, ", ")
}

func printWorktree(out io.Writer, r lifetimeReply, when func(time.Time) string) {
	gone := ""
	if !r.Exists {
		gone = "  (the folder is not there)"
	}
	fmt.Fprintf(out, "%s%s\n", r.Path, gone)
	if r.Record == nil {
		fmt.Fprintln(out, "  No record: BeagleTerm did not make it, or made it before it kept records")
	} else {
		owner := lifetimeOwners[r.Record.Owner.Kind]
		if owner == "" {
			owner = r.Record.Owner.Kind
		}
		if id := deref(r.Record.Owner.ID); id != "" {
			owner += " " + id
		}
		end := r.Record.End.Kind
		switch end {
		case "merged":
			end = "when its work is merged"
		case "with-owner":
			end = "with its owner"
		case "at-time":
			if r.Record.End.At != nil {
				end = "at " + when(*r.Record.End.At)
			}
		case "outlives":
			end = "outlives its owner: " + deref(r.Record.End.Why)
		}
		fmt.Fprintf(out, "  Made for   %s, %s\n  Ends       %s\n", owner, when(r.Record.Made), end)
		if len(r.Record.With) > 0 {
			fmt.Fprintln(out, "  With it    "+thingsText(r.Record.With))
		}
		if len(r.Record.Needs) > 0 {
			fmt.Fprintln(out, "  Needs      "+thingsText(r.Record.Needs))
		}
	}
	if len(r.NeededBy) > 0 {
		fmt.Fprintln(out, "  Needed by  "+thingsText(r.NeededBy))
	}
}

func cmdWorktree(args []string) {
	if len(args) == 0 || args[0] == "--help" || args[0] == "-h" || args[0] == "help" {
		fmt.Fprintln(os.Stderr, worktreeUsage)
		return
	}
	host, rest := takeHostFlag(args)
	c, err := connectForOp(host)
	if err != nil {
		fatal(err.Error())
	}
	defer c.Close()
	os.Exit(runWorktree(c, host != "", rest, os.Getwd, os.Stdout, os.Stderr))
}

// runWorktree is the command; away: on another host, whose folders this one can't look at.
func runWorktree(c caller, away bool, args []string, getwd func() (string, error), out, errOut io.Writer) int {
	asJSON, args := takeFlag(args, "--json")
	if len(args) == 0 || len(args) > 2 || args[0] != "show" || (len(args) == 2 && strings.HasPrefix(args[1], "-")) {
		fmt.Fprintln(errOut, worktreeUsage)
		return 2
	}
	path := ""
	if len(args) == 2 {
		path = args[1]
	} else if away {
		fmt.Fprintln(errOut, "bctl worktree: name the worktree's full path on that host")
		return 2
	} else if wd, err := getwd(); err == nil {
		path = wd
	}
	if !away {
		path = worktreeRoot(path)
	}
	raw, err := c.Call("lifetime.show", map[string]any{"path": path})
	if err != nil {
		if isMethodMissing(err) {
			err = errors.New("the session server is older than these records; update BeagleTerm on that host")
		}
		fmt.Fprintln(errOut, "bctl worktree:", err)
		return 1
	}
	if asJSON {
		fmt.Fprintln(out, string(raw))
		return 0
	}
	var r lifetimeReply
	if err := json.Unmarshal(raw, &r); err != nil {
		fmt.Fprintln(errOut, "bctl worktree: the answer could not be read:", err)
		return 1
	}
	printWorktree(out, r, func(at time.Time) string { return clockText(at, time.Now()) })
	return 0
}

// worktreeRoot is the top of the worktree path is in, or its full path when git can't tell, as for one that is gone.
func worktreeRoot(path string) string {
	if abs, err := filepath.Abs(path); err == nil {
		path = abs
	}
	if top, err := git(path, "rev-parse", "--show-toplevel"); err == nil && top != "" {
		return filepath.Clean(top)
	}
	return path
}

func isMethodMissing(err error) bool {
	var rpc *RPCError
	return errors.As(err, &rpc) && rpc.Code == -32601
}

// recordWorktree puts a worktree on record that is about to be made for a new branch. On an error it must not be made. A session server
// that is older than the records keeps none of anything.
func recordWorktree(c caller, repository, path, branch string) error {
	_, err := c.Call("lifetime.record", map[string]any{"repository": repository, "path": path, "branch": branch})
	if isMethodMissing(err) {
		return nil
	}
	return err
}

// forgetWorktree takes one off the record that is gone or was not made; what stays by mistake goes with the server's own sweep.
func forgetWorktree(c caller, path string) {
	_, _ = c.Call("lifetime.forget", map[string]any{"path": path})
}

// worktreeNeededBy is what still needs the worktree, except the terminal self. Empty also when an older server can't tell.
func worktreeNeededBy(c caller, path, self string) ([]lifetimeThing, error) {
	raw, err := c.Call("lifetime.show", map[string]any{"path": path})
	if isMethodMissing(err) {
		return nil, nil
	}
	if err != nil {
		return nil, err
	}
	var r lifetimeReply
	if err := json.Unmarshal(raw, &r); err != nil {
		return nil, err
	}
	var others []lifetimeThing
	for _, t := range r.NeededBy {
		if t.Kind != "terminal" || self == "" || t.Name != self {
			others = append(others, t)
		}
	}
	return others, nil
}
