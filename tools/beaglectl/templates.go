package main

import (
	"encoding/json"
	"errors"
	"fmt"
	"io"
	"os"
	"path/filepath"
	"strings"
	"text/tabwriter"
)

// Agent templates (docs/guides/agent-templates.md): a named command line plus a role, kept as
// <name>.kdl files on the host whose daemon runs them. The daemon reads, validates and expands them
// (template.list, process.spawn {template, task}, pane.split {template, task}); beaglectl only passes
// the name and the task, so the CLI, the MCP tools and the window can never disagree on what a
// template starts.

type templateListing struct {
	Directory string            `json:"directory"`
	Templates []templateSummary `json:"templates"`
	Problems  []templateProblem `json:"problems"`
}

type templateSummary struct {
	Name        string   `json:"name"`
	Description string   `json:"description"`
	Command     []string `json:"command"`
	Role        string   `json:"role,omitempty"`
	Cwd         string   `json:"cwd,omitempty"`
	Env         []string `json:"env,omitempty"`
	NamePrefix  string   `json:"namePrefix,omitempty"`
}

type templateProblem struct {
	Name   string `json:"name"`
	File   string `json:"file"`
	Reason string `json:"reason"`
}

// cmdTemplates implements `beaglectl templates [--json] [--host URI]`: the templates this host's
// daemon would start, as a table (or the daemon's JSON), and every file it could not use on stderr.
func cmdTemplates(args []string) {
	if hasFlag(args, "--help") || hasFlag(args, "-h") {
		fmt.Fprintln(os.Stderr, "Usage: beaglectl templates [--json] [--host URI]\n"+
			"Lists the agent templates on this host (or --host's): name, description, command.\n"+
			"Start one with:  beaglectl op start --template <name> [--name x] \"<task>\"\n"+
			"            or:  beaglectl term split --template <name> \"<task>\"  (a pane beside this terminal)")
		return
	}
	host, rest := takeHostFlag(args)
	rest, pretty, _ := parseFlagsAndArgs(rest)
	asJSON := hasFlag(rest, "--json")

	client, err := connectForOp(host)
	if err != nil {
		fatal(err.Error())
	}
	defer client.Close()
	raw, err := client.Call("template.list", map[string]any{})
	if err != nil {
		fatal(templateError(err).Error())
	}
	if asJSON || pretty {
		outputJSON(json.RawMessage(raw), pretty)
		return
	}
	var listing templateListing
	if err := json.Unmarshal(raw, &listing); err != nil {
		fatal("the daemon's template list could not be read")
	}
	printTemplates(os.Stdout, os.Stderr, listing)
}

// printTemplates writes the table to out and the problems to errOut.
func printTemplates(out, errOut io.Writer, l templateListing) {
	if len(l.Templates) == 0 {
		fmt.Fprintf(out, "No templates in %s (one <name>.kdl per template; see docs/guides/agent-templates.md)\n", l.Directory)
	} else {
		w := tabwriter.NewWriter(out, 0, 0, 2, ' ', 0)
		fmt.Fprintln(w, "NAME\tDESCRIPTION\tCOMMAND")
		for _, t := range l.Templates {
			fmt.Fprintf(w, "%s\t%s\t%s\n", t.Name, oneLine(t.Description, 60), oneLine(strings.Join(t.Command, " "), 80))
		}
		w.Flush()
	}
	for _, p := range l.Problems {
		name := p.File
		if name == "" {
			name = p.Name
		}
		fmt.Fprintf(errOut, "beaglectl: template %s not usable: %s\n", name, p.Reason)
	}
}

func oneLine(s string, max int) string {
	s = strings.Join(strings.Fields(s), " ")
	if r := []rune(s); len(r) > max {
		return string(r[:max-1]) + "…"
	}
	return s
}

// templateError turns a refusal from an older daemon (no template support) into advice.
func templateError(err error) error {
	var rpc *RPCError
	if errors.As(err, &rpc) && strings.Contains(rpc.Message, "not found") && strings.Contains(rpc.Message, "template.") {
		return errors.New("this host's session server does not know agent templates yet (update BeagleTerm there)")
	}
	return err
}

func templateErrorOrNil(err error) error {
	if err == nil {
		return nil
	}
	return templateError(err)
}

// templateSplitParams builds pane.split for a template: a new pane beside the caller's own (TMUX_PANE),
// running the template with task. dir is "h" (side by side) unless down.
func templateSplitParams(pane, template, task, title, cwd string, down bool) (map[string]any, error) {
	if pane == "" {
		return nil, errors.New("term split --template opens a pane beside this terminal, so it must run inside a " +
			"BeagleTerm terminal (TMUX_PANE is not set); use  beaglectl op start --template  instead")
	}
	if template == "" {
		return nil, errors.New("--template needs a name (beaglectl templates lists them)")
	}
	dir := "h"
	if down {
		dir = "v"
	}
	p := map[string]any{"target": pane, "caller": pane, "template": template, "dir": dir}
	if task != "" {
		p["task"] = task
	}
	if title != "" {
		p["title"] = title
	}
	if cwd != "" {
		p["cwd"] = cwd
	}
	return p, nil
}

// cmdTermSplitTemplate implements `beaglectl term split --template <name> [--name x] [--cwd d] [--down] "<task>"`.
// It goes to the daemon this terminal runs under (its pane lives there), never to --host.
func cmdTermSplitTemplate(args []string) {
	var literal []string
	for i, a := range args {
		if a == "--" {
			literal = append([]string{}, args[i+1:]...)
			args = args[:i]
			break
		}
	}
	template, args := takeStringFlag(args, "--template")
	title, args := takeStringFlag(args, "--name")
	cwd, args := takeStringFlag(args, "--cwd")
	down := hasFlag(args, "--down")
	args = dropFlag(args, "--down")
	args, pretty, _ := parseFlagsAndArgs(args)
	for _, a := range args {
		if strings.HasPrefix(a, "--") {
			fatal(fmt.Sprintf("term split: unknown flag %q (put a task that starts with -- after --)", a))
		}
	}
	if cwd != "" {
		if abs, err := filepath.Abs(cwd); err == nil {
			cwd = abs
		}
	}
	params, err := templateSplitParams(os.Getenv("TMUX_PANE"), template, strings.Join(append(args, literal...), " "), title, cwd, down)
	if err != nil {
		fatal(err.Error())
	}
	client, err := connectForOp("")
	if err != nil {
		fatal(err.Error())
	}
	defer client.Close()
	raw, err := client.Call("pane.split", params)
	if err != nil {
		fatal(templateError(err).Error())
	}
	outputJSON(json.RawMessage(raw), pretty)
}

// hasTemplateFlag reports --template among a command's own flags (before any `--`).
func hasTemplateFlag(args []string) bool {
	for _, a := range args {
		if a == "--" {
			return false
		}
		if a == "--template" || strings.HasPrefix(a, "--template=") {
			return true
		}
	}
	return false
}
