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
	case "shutdown":
		if name == "--id" { // `cancel --id ""` cancelled whichever plan was in force
			return true
		}
	case "desktop":
		if name == "--process" && len(args) > 0 && args[0] == "focus" {
			return false // there it takes no value: it says the reference is a process
		}
	}
	return targetFlags[name]
}

// checkTargetArguments is checkTargetFlags for a tools/call: a target argument that is there must be a
// non-blank string. A null is the same as leaving it out.
func checkTargetArguments(tool string, args map[string]any) error {
	names := targetArguments
	if tool == "shutdown_cancel" {
		names = append([]string{"id"}, names...)
	}
	for _, name := range names {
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
	return nil
}
