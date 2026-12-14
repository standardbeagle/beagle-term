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
// must be strings too: anything else would be read as left out (fleet_release {lease_id: 7} released all).
var targetIDs = []string{"id", "lease_id", "allocation_id", "run_id", "surface_id", "owner", "project",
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
// (`hooks install --project`) or text.
var verbTargetFlags = map[string][]string{
	"shutdown":  {"--id"}, // `cancel --id ""` cancelled whichever plan was in force
	"notice":    {"--id", "--project"},
	"interview": {"--id"},
	"surface":   {"--id", "--owner"},
	"check":     {"--id"},
	"backlog":   {"--project"}, // left out, pause, resume and clear mean every project
	"browser":   {"--panel"},   // left out: the newest panel
	"op":        {"--report-to"},
	"term":      {"--report-to"},
}

// targetWords is how many of a subcommand's leading words name what it acts on. A blank one is an unset
// variable, and is refused here: some of these read it as "the current one" or "all of them", the rest
// were refused only by the daemon. "" is a verb with no subcommand.
var targetWords = map[string]map[string]int{
	"term": {"read": 1, "send": 1, "key": 1, "wait": 1, "watch": 1, "kill": 1, "rename": 1, "split": 1},
	"desktop": {"rename": 1, "close": 1, "attach": 1, "shutdown": 1, "move": 2, "dock": 1, "undock": 1,
		"pin": 1, "focus": 1, "split": 1},
	"op":  {"get": 1, "wait": 1, "cancel": 1},
	"msg": {"send": 1, "reply": 1, "ack": 1, "status": 1, "channel": 2},
	"fleet": {"lease": 1, "renew": 1, "release": 1, "unreserve": 1, "cancel": 1,
		"overuse": 2}, // overuse reply <incident>
	"backlog":   {"remove": 1, "rm": 1, "move": 1, "retry": 1, "source": 2},
	"surface":   {"post": 1, "ask": 1, "wait": 1, "close": 1, "archived": 1},
	"interview": {"ask": 1, "wait": 1, "summary": 1, "close": 1},
	"notice":    {"wait": 1},
	"widget":    {"publish": 1, "remove": 1, "rm": 1},
	"check":     {"get": 1},
	"tag":       {"": 1},
	"browser":   {"open": 1, "navigate": 1, "click": 1},
	"editor":    {"open": 1, "read": 1, "write": 1, "save": 1, "close": 1},
	"viewer":    {"open": 1, "close": 1},
	"panel":     {"open": 1, "read": 1, "refresh": 1, "close": 1},
	"chat":      {"open": 1, "close": 1},
	"overlay":   {"focus": 1},
	"dock":      {"move": 1},
}

// targetSwitches are the flags of those subcommands that take no value, so a word after one is a word.
var targetSwitches = map[string]bool{
	"--json": true, "--pretty": true, "--off": true, "--down": true, "--enter": true, "--process": true,
	"--typed": true, "--interrupt": true, "--no-enter": true, "--no-ping": true, "--when-ready": true,
	"--all": true, "--top": true, "--bottom": true, "--after-change": true, "--styles": true,
	"--clear": true, "--comment": true, "--submit": true, "--append": true, "--reuse": true, "--discard": true,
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
