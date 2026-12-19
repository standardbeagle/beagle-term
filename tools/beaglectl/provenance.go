package main

import (
	"encoding/json"
	"fmt"
	"io"
	"os"
	"strconv"
	"strings"
)

// provenance: where a process came from (docs/features/provenance.md). The daemon decides — the run's
// labels, else its inherited environment, else the ssh connection it arrived on traced back to the
// client's terminal — and this prints its answer.

const provenanceUsage = `usage: beaglectl provenance <host> <pid | run-id> [--json]

Says which BeagleTerm terminal started a process: its project, agent, pane and desktop, how that was
found (label | ancestry | ssh-socket | unknown) and each step of the way, including ssh hops.

  <host>     the machine the process runs on: a machine name (as BeagleTerm lists it), or . for this one
  <pid>      its process id on that host
  <run-id>   or a tman run id (a unique prefix of 6 or more characters will do)

Examples:
  beaglectl provenance buildhost3 8fa04d6258edba86
  beaglectl provenance . 41234 --json`

type provenanceAnswer struct {
	Method      string `json:"method"`
	OriginHost  string `json:"originHost"`
	ProcessID   string `json:"processId"`
	PaneAddress string `json:"paneAddress"`
	Name        string `json:"name"`
	Agent       string `json:"agent"`
	HostKey     string `json:"hostKey"`
	Note        string `json:"note"`
	Project     *struct {
		Key  string `json:"key"`
		Name string `json:"name"`
	} `json:"project"`
	Desktop *struct {
		ID   string `json:"id"`
		Name string `json:"name"`
	} `json:"desktop"`
	Chain []struct {
		Host   string `json:"host"`
		Pid    *int   `json:"pid"`
		Comm   string `json:"comm"`
		Via    string `json:"via"`
		Detail string `json:"detail"`
	} `json:"chain"`
}

// provenanceParams turns <host> <pid|run-id> into provenance.of's params.
func provenanceParams(host, target string) (map[string]any, error) {
	p := map[string]any{}
	if host != "" && host != "." {
		p["host"] = host
	}
	if target == "" {
		return nil, fmt.Errorf("name a pid or a run id")
	}
	if n, err := strconv.Atoi(target); err == nil && n > 0 {
		p["pid"] = n
	} else {
		p["run"] = target
	}
	return p, nil
}

// formatProvenance is the human answer.
func formatProvenance(w io.Writer, raw json.RawMessage) {
	var a provenanceAnswer
	if err := json.Unmarshal(raw, &a); err != nil {
		fmt.Fprintln(w, string(raw))
		return
	}
	if a.ProcessID == "" {
		fmt.Fprintf(w, "started by: unknown")
		if a.Note != "" {
			fmt.Fprintf(w, " (%s)", a.Note)
		}
		fmt.Fprintln(w)
	} else {
		parts := []string{}
		if a.Project != nil && a.Project.Name != "" {
			parts = append(parts, a.Project.Name)
		}
		if a.Agent != "" {
			parts = append(parts, a.Agent)
		}
		who := strings.Join(parts, " · ")
		if a.PaneAddress != "" {
			who = strings.TrimSpace(who + " " + a.PaneAddress)
		}
		if who == "" {
			who = a.Name
		}
		if who == "" {
			who = a.ProcessID
		}
		fmt.Fprintf(w, "started by: %s\n", who)
		fmt.Fprintf(w, "terminal:   %s on %s", a.ProcessID, a.OriginHost)
		if a.Name != "" {
			fmt.Fprintf(w, " (%s)", a.Name)
		}
		fmt.Fprintln(w)
		if a.Desktop != nil && a.Desktop.Name != "" {
			fmt.Fprintf(w, "desktop:    %s\n", a.Desktop.Name)
		}
		if a.HostKey != "" {
			fmt.Fprintf(w, "message it: beaglectl msg send %s/%s \"…\"\n", a.HostKey, a.ProcessID)
		}
		if a.Note != "" {
			fmt.Fprintf(w, "note:       %s\n", a.Note)
		}
	}
	fmt.Fprintf(w, "method:     %s\n", a.Method)
	for _, c := range a.Chain {
		pid := "-"
		if c.Pid != nil {
			pid = strconv.Itoa(*c.Pid)
		}
		line := fmt.Sprintf("  %s pid %s", c.Host, pid)
		if c.Comm != "" {
			line += " (" + c.Comm + ")"
		}
		line += "  " + c.Via
		if c.Detail != "" {
			line += " " + c.Detail
		}
		fmt.Fprintln(w, line)
	}
}

func cmdProvenance(args []string) {
	asJSON := false
	rest := []string{}
	for _, a := range args {
		switch a {
		case "--json":
			asJSON = true
		case "-h", "--help", "help":
			io.WriteString(os.Stdout, provenanceUsage+"\n")
			return
		default:
			rest = append(rest, a)
		}
	}
	if len(rest) != 2 {
		io.WriteString(os.Stderr, provenanceUsage+"\n")
		os.Exit(1)
	}
	p, err := provenanceParams(rest[0], rest[1])
	if err != nil {
		fatal(err.Error())
	}
	c, err := ConnectDaemon()
	if err != nil {
		fatal(err.Error())
	}
	defer c.Close()
	r, err := c.Call("provenance.of", p)
	if err != nil {
		fatal(err.Error())
	}
	if asJSON {
		os.Stdout.Write(r)
		fmt.Println()
		return
	}
	formatProvenance(os.Stdout, r)
}

// provenanceMCPTools is provenance_of.
func provenanceMCPTools() []mcpTool {
	return []mcpTool{{
		Name: "provenance_of",
		Description: "Which BeagleTerm terminal started a process or tman run: its project, agent, pane, desktop and host key " +
			"(message it at <hostKey>/<processId>), how that was found (label | ancestry | ssh-socket | unknown) and the chain " +
			"of hosts and processes, ssh hops included. Use it to find whose run is using a machine.",
		InputSchema: map[string]any{"type": "object", "properties": map[string]any{
			"host":   str("The machine the process runs on (as BeagleTerm lists it); omit for this daemon's own host."),
			"pid":    num("Its process id on that host."),
			"run_id": str("Or a tman run id (a unique prefix of 6+ characters will do)."),
		}},
		Annotations: readOnly,
		handler: func(s *mcpServer, a map[string]any) (string, error) {
			target := strArg(a, "run_id")
			if n := numArg(a, "pid", 0); n > 0 {
				target = strconv.Itoa(int(n))
			}
			p, err := provenanceParams(strArg(a, "host"), target)
			if err != nil {
				return "", err
			}
			return s.withClient(map[string]any{}, func(c *Client) (string, error) {
				r, err := c.Call("provenance.of", p)
				return string(r), err
			})
		},
	}}
}
