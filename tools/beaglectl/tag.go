package main

import (
	"encoding/json"
	"fmt"
	"io"
	"os"
	"strings"
)

const tagUsage = `Usage: beaglectl tag <process-id|%N|self> [tag ...] [--remove <tag>]... [--clear] [--host H] [--json]

Labels a live terminal for the tag: selector (beaglectl events watch --select tag:team:refactor).
With no tags and no --remove/--clear it prints the terminal's tags. A tag is 1-64 letters, digits,
'.', '_', ':' or '-', at most 16 per terminal; it goes when the terminal does. A tag is a label,
never a permission. "self" is this terminal ($BEAGLE_PROCESS_ID).`

// tagConn is the one call tag makes; the tests fake it.
type tagConn interface {
	Call(method string, params any) (json.RawMessage, error)
}

func init() {
	declareTargets("tag", map[string]int{"": 1})
}

func cmdTag(args []string) {
	if len(args) == 0 || args[0] == "--help" || args[0] == "-h" || args[0] == "help" {
		io.WriteString(os.Stderr, tagUsage+"\n")
		if len(args) == 0 {
			os.Exit(1)
		}
		return
	}
	host, rest := takeHostFlag(args)
	c, err := connectForOp(host)
	if err != nil {
		fatal(err.Error())
	}
	defer c.Close()
	os.Exit(runTag(c, rest, os.Stdout, os.Stderr))
}

// runTag is cmdTag once connected, returning the exit status.
func runTag(c tagConn, args []string, out, errOut io.Writer) int {
	asJSON := hasFlag(args, "--json")
	args = dropFlag(args, "--json")
	clear := hasFlag(args, "--clear")
	args = dropFlag(args, "--clear")
	remove, args := takeAllFlag(args, "--remove")
	if len(args) == 0 {
		io.WriteString(errOut, tagUsage+"\n")
		return 1
	}
	target, add := args[0], args[1:]
	for _, a := range add {
		if strings.HasPrefix(a, "--") {
			fmt.Fprintf(errOut, "beaglectl: tag: unknown flag %q\n", a)
			return 1
		}
	}
	if target == "self" {
		if target = os.Getenv("BEAGLE_PROCESS_ID"); target == "" {
			fmt.Fprintln(errOut, "beaglectl: tag self: not inside a BeagleTerm terminal (BEAGLE_PROCESS_ID is not set)")
			return 1
		}
	}
	params := map[string]any{"target": target}
	if !strings.HasPrefix(target, "%") {
		params = map[string]any{"processId": target}
	}
	if len(add) > 0 {
		params["add"] = add
	}
	if len(remove) > 0 {
		params["remove"] = remove
	}
	if clear {
		params["clear"] = true
	}
	raw, err := c.Call("process.tag", params)
	if err != nil {
		fmt.Fprintf(errOut, "beaglectl: tag: %v\n", err)
		return 1
	}
	if asJSON {
		fmt.Fprintln(out, string(raw))
		return 0
	}
	var r struct {
		Tags []string `json:"tags"`
	}
	_ = json.Unmarshal(raw, &r)
	fmt.Fprintln(out, strings.Join(r.Tags, " "))
	return 0
}
