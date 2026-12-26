package main

import (
	"fmt"
	"strings"
)

// A flag that chooses WHERE a command acts (the host, the desktop, the terminal) must name something.
// Left out, it means "here", and the readers below return "" for that. So a flag that was given with no
// value — an unset "$H" in `op start --host "$H" -- cmd` — also read as "here", and cmd ran on this
// computer. One check in front of every verb and every MCP tool refuses it, naming the flag.

// targetFlags are the flags that choose a target, for every verb.
var targetFlags = map[string]bool{
	"--host": true, "--desktop": true, "--process": true, "--instance": true, "--session": true,
	"--machine": true, "--beside": true, "--to": true, "--pid": true,
}

// targetArguments are the same for an MCP tool's arguments.
var targetArguments = []string{"host", "desktop", "process", "processId", "process_id", "instance",
	"session", "machine", "beside", "to", "target", "pid"}

// targetIDs are the arguments that, left out, mean "every one", "the newest" or "the default one". They
// must be strings too: anything else would be read as left out.
var targetIDs = []string{"id", "run_id", "surface_id", "owner", "project",
	"report_to", "panel", "panelId"}

// checkTargetIDs refuses a blank or non-string value among names; null is the same as leaving it out.
func checkTargetIDs(args map[string]any, names []string) error {
	for _, name := range names {
		v, given := args[name]
		if !given || v == nil {
			continue
		}
		s, ok := v.(string)
		if !ok {
			return fmt.Errorf("%s must be a string", name)
		}
		if strings.TrimSpace(s) == "" {
			return errNoTarget(name)
		}
	}
	return nil
}

// verbTargetFlags are flags that choose a target for some verbs only; elsewhere the same word is a switch
// (`hooks install --project`) or text. Each verb's file declares its own (declareTargets).
var verbTargetFlags = map[string][]string{}

// targetWords is how many of a subcommand's leading words name what it acts on. A blank one is an unset
// variable, and is refused here: some verbs read it as "the current one" or "all of them", the rest were
// refused only by the daemon. "" is a verb with no subcommand. Declared like verbTargetFlags.
var targetWords = map[string]map[string]int{}

// declareTargets is called from init beside a verb's definition: what in its arguments names a target.
func declareTargets(verb string, words map[string]int, flags ...string) {
	targetWords[verb] = words
	verbTargetFlags[verb] = append(verbTargetFlags[verb], flags...)
}

// declareTargetIDs adds MCP arguments that are targets for a feature's own tools.
func declareTargetIDs(names ...string) { targetIDs = append(targetIDs, names...) }

// targetSwitches are the flags of those subcommands that take no value, so a word after one is a word.
var targetSwitches = map[string]bool{
	"--json": true, "--pretty": true, "--off": true, "--down": true, "--enter": true, "--process": true,
	"--typed": true, "--interrupt": true, "--no-enter": true, "--no-ping": true, "--when-ready": true, "--now": true,
	"--all": true, "--top": true, "--bottom": true, "--after-change": true, "--styles": true,
	"--clear": true, "--comment": true, "--submit": true, "--append": true, "--reuse": true, "--discard": true,
	"--given-up": true,
}

// checkTargetWords refuses a blank word where a subcommand names what it acts on.
func checkTargetWords(verb string, args []string) error {
	subs, what := targetWords[verb], verb
	if subs == nil {
		return nil
	}
	n, whole := subs[""]
	if !whole {
		if len(args) == 0 {
			return nil
		}
		n, what, args = subs[strings.ReplaceAll(args[0], "-", "_")], verb+" "+args[0], args[1:]
	}
	for i := 0; i < len(args) && n > 0; i++ {
		a := args[i]
		switch {
		case a == "--":
			return nil
		case strings.TrimSpace(a) == "":
			return fmt.Errorf("%s was given a blank name or id, so there is no telling what it should act on", what)
		case !strings.HasPrefix(a, "--"):
			n--
		case !strings.Contains(a, "=") && !targetSwitches[a]:
			i++ // its value
		}
	}
	return nil
}

func errNoTarget(flag string) error {
	return fmt.Errorf("%s was given without a value, so there is no telling what it should act on; give it one, or leave %s out", flag, flag)
}

// checkTargetFlags refuses a target flag with a blank or missing value in a verb's arguments. What follows
// "--" is another program's command line and is not read.
func checkTargetFlags(verb string, args []string) error {
	switch verb {
	case "http":
		return nil // curl's arguments follow without a "--": parseHTTPCLI checks its own flags
	case "askpass", "turn":
		return nil
	}
	if err := checkTargetWords(verb, args); err != nil {
		return err
	}
	for i := 0; i < len(args); i++ {
		if args[i] == "--" {
			return nil
		}
		name, value, joined := strings.Cut(args[i], "=")
		switch {
		case !isTargetFlag(verb, args, name):
			continue
		case joined:
			if strings.TrimSpace(value) == "" {
				return errNoTarget(name)
			}
		case i+1 >= len(args), strings.TrimSpace(args[i+1]) == "", strings.HasPrefix(args[i+1], "--"):
			return errNoTarget(name)
		default:
			i++
		}
	}
	return nil
}

func isTargetFlag(verb string, args []string, name string) bool {
	switch verb {
	case "exec", "var", "send":
		return name == "--session" // the rest is the command's own text
	case "activity":
		if name == "--id" && len(args) > 1 && args[0] == "status" {
			return contains(args[1:], "clear") // no id clears every record; for the rest it is the terminal's own
		}
	case "desktop":
		if name == "--process" && len(args) > 0 && args[0] == "focus" {
			return false // there it takes no value: it says the reference is a process
		}
	}
	return targetFlags[name] || contains(verbTargetFlags[verb], name)
}

// checkTargetArguments is checkTargetFlags for a tools/call: a target argument that is there must be a
// non-blank string. A null is the same as leaving it out.
func checkTargetArguments(args map[string]any) error {
	for _, name := range targetArguments {
		v, given := args[name]
		if !given || v == nil {
			continue
		}
		if s, ok := v.(string); ok && strings.TrimSpace(s) == "" {
			return errNoTarget(name)
		} else if !ok && name == "host" {
			return fmt.Errorf("host must be a string such as wsl://Ubuntu or ssh://user@box")
		}
	}
	return checkTargetIDs(args, targetIDs)
}
