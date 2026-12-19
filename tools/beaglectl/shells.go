package main

import (
	"encoding/json"
	"errors"
	"fmt"
	"io"
	"os"
	"strings"
	"text/tabwriter"
)

// Windows shells on a WSL host (docs/features/windows-shells.md). The host's daemon finds them, decides which
// may be opened and starts them by name (windows:pwsh); beaglectl only prints its answer.

type shellListing struct {
	Windows *struct {
		Computer string `json:"computer"`
		User     string `json:"user"`
		Message  string `json:"message"`
		Fix      string `json:"fix"`
		Shells   []struct {
			Command   string `json:"command"`
			Title     string `json:"title"`
			Available bool   `json:"available"`
			Message   string `json:"message"`
			Fix       string `json:"fix"`
		} `json:"shells"`
	} `json:"windows"`
}

// cmdShells implements `beaglectl shells [--json] [--host URI]`.
func cmdShells(args []string) {
	if hasFlag(args, "--help") || hasFlag(args, "-h") {
		fmt.Fprintln(os.Stderr, "Usage: beaglectl shells [--json] [--host URI]\n"+
			"Lists the Windows shells this WSL host (or --host's) can open, and why one cannot be.\n"+
			"Start one with:  beaglectl op start -- windows:pwsh")
		return
	}
	host, rest := takeHostFlag(args)
	rest, pretty, _ := parseFlagsAndArgs(rest)
	client, err := connectForOp(host)
	if err != nil {
		fatal(err.Error())
	}
	defer client.Close()
	raw, err := client.Call("shell.list", map[string]any{})
	if err != nil {
		fatal(shellsError(err).Error())
	}
	if hasFlag(rest, "--json") || pretty {
		outputJSON(json.RawMessage(raw), pretty)
		return
	}
	var listing shellListing
	if err := json.Unmarshal(raw, &listing); err != nil {
		fatal("the daemon's shell list could not be read")
	}
	printShells(os.Stdout, listing)
}

func printShells(out io.Writer, l shellListing) {
	if l.Windows == nil {
		fmt.Fprintln(out, "This host is not a WSL distro, so it has no Windows shells.")
		return
	}
	if l.Windows.Message != "" {
		fmt.Fprintln(out, strings.TrimSpace(l.Windows.Message+" "+l.Windows.Fix))
		return
	}
	w := tabwriter.NewWriter(out, 0, 0, 2, ' ', 0)
	fmt.Fprintln(w, "COMMAND\tSHELL\tAVAILABLE")
	for _, s := range l.Windows.Shells {
		state := "yes"
		if !s.Available {
			state = "no: " + strings.TrimSpace(s.Message+" "+s.Fix)
		}
		fmt.Fprintf(w, "%s\t%s\t%s\n", s.Command, s.Title, state)
	}
	w.Flush()
}

// shellsError turns an older daemon's "method not found" into advice; nil stays nil.
func shellsError(err error) error {
	var rpc *RPCError
	if errors.As(err, &rpc) && strings.Contains(rpc.Message, "not found") && strings.Contains(rpc.Message, "shell.") {
		return errors.New("this host's session server does not know Windows shells yet (update BeagleTerm there)")
	}
	return err
}
