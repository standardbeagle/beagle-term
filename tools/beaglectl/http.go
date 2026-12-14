package main

import (
	"encoding/json"
	"errors"
	"fmt"
	"io"
	"os"
	"strings"
)

// `beaglectl http` — the HTTP client panel, opened on purpose. A curl or wget typed in any terminal
// runs the real program; this is how a request reaches the panel instead:
//
//	beaglectl http -X POST https://api.example/x -H 'A: b' -d '{}'   # curl's arguments
//	beaglectl http curl -sS 'https://api.example/x' -H 'A: b'          # import a pasted curl line
//	beaglectl http wget --header='A: b' https://api.example/x          # … or a wget one
//	beaglectl http --send --json https://api.example/x                 # send it, print the response
//
// Nothing is parsed here. The request's arguments go to THIS host's daemon verbatim (http.request,
// with this terminal's callerToken), which parses them (HttpCommandLine), sends from this host when
// asked, and opens the panel in the window beside this terminal — so it works the same from a local,
// WSL or SSH terminal. Only beaglectl's own flags are taken off the front (and a trailing --send /
// --json, which curl cannot mean there: its --json always takes a value).

// httpOwnFlags are beaglectl's flags; true = takes a value.
var httpOwnFlags = map[string]bool{"--send": false, "--json": false, "--pretty": false, "--open": false,
	"--desktop": true, "--env": true, "--host": true}

type httpCLI struct {
	send, json, pretty, open bool
	desktop, env, host       string
	args                     []string
}

// parseHTTPCLI splits beaglectl's own flags from the request's arguments. Own flags are read from the
// front until the first argument that is not one; `--` ends them explicitly. After that every
// argument is the request's, except --send / --json / --pretty / --open as the very last arguments.
func parseHTTPCLI(argv []string) (httpCLI, error) {
	var c httpCLI
	set := func(name, value string) {
		switch name {
		case "--send":
			c.send = true
		case "--json":
			c.json = true
		case "--pretty":
			c.pretty = true
		case "--open":
			c.open = true
		case "--desktop":
			c.desktop = value
		case "--env":
			c.env = value
		case "--host":
			c.host = value
		}
	}
	i := 0
	for ; i < len(argv); i++ {
		a := argv[i]
		if a == "--" {
			i++
			break
		}
		name, value, hasValue := strings.Cut(a, "=")
		takes, own := httpOwnFlags[name]
		if !own || (hasValue && !takes) {
			break
		}
		if takes && !hasValue {
			if i+1 >= len(argv) {
				return c, fmt.Errorf("%s needs a value", name)
			}
			i++
			value = argv[i]
		}
		if targetFlags[name] && strings.TrimSpace(value) == "" {
			return c, errNoTarget(name)
		}
		set(name, value)
	}
	rest := append([]string(nil), argv[i:]...)
	for len(rest) > 0 {
		last := rest[len(rest)-1]
		if takes, own := httpOwnFlags[last]; !own || takes {
			break
		}
		set(last, "")
		rest = rest[:len(rest)-1]
	}
	if len(rest) == 0 {
		return c, errors.New("give a URL and curl's arguments, or `curl …` / `wget …` to import a command")
	}
	c.args = rest
	if c.host == "" {
		c.host = os.Getenv("BEAGLE_HOST")
	}
	return c, nil
}

// httpParams is the one http.request call the CLI makes.
func (c httpCLI) params() map[string]any {
	p := map[string]any{"args": c.args}
	if c.send {
		p["send"] = true
		// --send --json is for scripts and agents: the answer, and nothing opened. --send alone opens
		// the panel with the response in it; --open forces it either way.
		p["open"] = c.open || !c.json
	}
	if c.desktop != "" {
		p["desktop"] = c.desktop
	}
	if c.env != "" {
		p["environment"] = c.env
	}
	return p
}

type httpReply struct {
	Request  json.RawMessage `json:"request"`
	Response *struct {
		Status        int     `json:"status"`
		StatusText    string  `json:"statusText"`
		ElapsedMs     float64 `json:"elapsedMs"`
		SizeBytes     int64   `json:"sizeBytes"`
		Body          *string `json:"body"`
		BodyTruncated bool    `json:"bodyTruncated"`
		Error         string  `json:"error"`
	} `json:"response"`
	ExitCode *int            `json:"exitCode"`
	Panel    json.RawMessage `json:"panel"`
}

// writeHTTPSummary prints a sent request the way a person reads it: a status line on stderr, the body
// on stdout. Returns the exit status (curl's, so `beaglectl http --send … && …` behaves like curl).
func writeHTTPSummary(raw json.RawMessage, stdout, stderr io.Writer) int {
	var r httpReply
	if err := json.Unmarshal(raw, &r); err != nil || r.Response == nil {
		fmt.Fprintln(stderr, "beaglectl: the daemon's answer carried no response")
		return 1
	}
	resp := r.Response
	if resp.Status == 0 {
		fmt.Fprintf(stderr, "beaglectl: %s\n", resp.Error)
	} else {
		fmt.Fprintf(stderr, "HTTP %d %s (%.0f ms, %d bytes)\n", resp.Status, resp.StatusText, resp.ElapsedMs, resp.SizeBytes)
	}
	if resp.Body != nil {
		fmt.Fprint(stdout, *resp.Body)
		if !strings.HasSuffix(*resp.Body, "\n") {
			fmt.Fprintln(stdout)
		}
	}
	if resp.BodyTruncated {
		fmt.Fprintln(stderr, "beaglectl: the body was cut short (use the panel or curl for all of it)")
	}
	if r.ExitCode != nil {
		return *r.ExitCode
	}
	return 0
}

// describeHTTPError is the daemon's refusal as it said it (the window's reasons included, when the
// panel could not be opened), and names http.request for a daemon too old to know it.
func describeHTTPError(err error) (string, int) {
	var rpcErr *RPCError
	if errors.As(err, &rpcErr) && rpcErr.Code == -32601 {
		return "this host's session server does not know http.request yet; reconnect from the window to update it", 1
	}
	return describeWindowError(err)
}

func httpUsage() string {
	return `Usage: beaglectl http [--send [--json]] [--desktop D] [--env NAME] [--host URI] [--] <curl arguments>
       beaglectl http [flags] curl <pasted curl command…>
       beaglectl http [flags] wget <pasted wget command…>

Opens the HTTP client panel in the window beside this terminal, filled in from curl- or wget-style
arguments, without sending it. The arguments are parsed by this host's session server, and the
request goes out from this host. A curl or wget you type yourself always runs the real program.

  --send          Send it now (from this host) and open the panel with the response
  --send --json   Send it and print {request, response, exitCode} as JSON; nothing is opened
  --open          With --send --json, open the panel too
  --desktop D     The desktop to open it on (default: the one holding this terminal)
  --env NAME      With --send, substitute {{var}} from a saved environment of this host
  --host URI      Ask another host's session server (wsl://… | ssh://…)

beaglectl's flags come first (or last, for --send/--json); everything else is the request's,
verbatim. Use -- before the request if it starts with one of these flag names.`
}

func cmdHTTP(argv []string) {
	if len(argv) == 0 || argv[0] == "help" || argv[0] == "--help" || argv[0] == "-h" {
		fmt.Fprintln(os.Stderr, httpUsage())
		if len(argv) == 0 {
			os.Exit(1)
		}
		return
	}
	c, err := parseHTTPCLI(argv)
	if err != nil {
		fatal(err.Error())
	}
	client, err := connectForOp(c.host)
	if err != nil {
		fatal(err.Error())
	}
	defer client.Close()
	reply, err := client.Call("http.request", c.params())
	if err != nil {
		msg, code := describeHTTPError(err)
		fmt.Fprintf(os.Stderr, "beaglectl: %s\n", msg)
		os.Exit(code)
	}
	switch {
	case c.send && c.json:
		outputJSON(json.RawMessage(reply), c.pretty)
		var r httpReply
		if json.Unmarshal(reply, &r) == nil && r.ExitCode != nil && *r.ExitCode != 0 {
			os.Exit(*r.ExitCode)
		}
	case c.send:
		code := writeHTTPSummary(reply, os.Stdout, os.Stderr)
		var r httpReply
		if json.Unmarshal(reply, &r) == nil && len(r.Panel) > 0 && strings.Contains(string(r.Panel), `"opened":false`) {
			fmt.Fprintln(os.Stderr, "beaglectl: sent, but the panel could not be opened: "+string(r.Panel))
		}
		os.Exit(code)
	default:
		outputJSON(json.RawMessage(reply), c.pretty)
	}
}

// httpMCPTool is http_request: the same call, for agents. With send it answers the response and opens
// nothing unless asked; without it the panel opens beside the agent's terminal, filled in.
func httpMCPTool() mcpTool {
	return mcpTool{
		Name: "http_request",
		Description: "Make an HTTP request through BeagleTerm's HTTP client, from the host your terminal runs on. Give curl- or " +
			"wget-style args (e.g. [\"-X\",\"POST\",\"https://x\",\"-H\",\"A: b\",\"-d\",\"{}\"], or [\"curl\", …] / [\"wget\", …] " +
			"to import a command) or a structured request. With send=true it is sent and the reply is the response " +
			"(status, headers, body, elapsedMs) plus curl's exitCode, and nothing opens unless open=true. Without send it " +
			"opens the HTTP request panel in the window beside your terminal, pre-filled, for the user to edit and send. " +
			"Use {{secret:NAME}} in a header or auth value to send a stored secret without seeing it.",
		InputSchema: schema(map[string]map[string]any{
			"args": {"type": "array", "items": map[string]any{"type": "string"},
				"description": "curl's arguments (no shell: one element per argument), or a curl/wget command as [\"curl\", …]."},
			"method":  str("Structured request instead of args: the method (default GET)."),
			"url":     str("Structured request: the URL, query string included."),
			"headers": map[string]any{"type": "object", "additionalProperties": map[string]any{"type": "string"}, "description": "Structured request: header name to value."},
			"body":    str("Structured request: the body text (sent as JSON when it parses as JSON, else as text)."),
			"send":    flag("Send it now and return the response. Default false: open the panel without sending."),
			"open":    flag("Also open the panel in the window (default: only when not sending)."),
			"environment": str("With send: a saved environment of that host whose {{var}} values are substituted."),
			"desktop":     str("The desktop to open the panel on (default: the one holding your terminal)."),
		}),
		handler: func(s *mcpServer, a map[string]any) (string, error) {
			p, err := httpMCPParams(a)
			if err != nil {
				return "", err
			}
			return s.withClient(a, func(c *Client) (string, error) {
				r, err := c.Call("http.request", p)
				if err != nil {
					msg, _ := describeHTTPError(err)
					return "", errors.New(msg)
				}
				return string(r), nil
			})
		},
	}
}

// httpMCPParams maps the tool's arguments onto http.request: args verbatim, or a structured request
// built only from what was given (the daemon validates it like any other).
func httpMCPParams(a map[string]any) (map[string]any, error) {
	p := map[string]any{}
	if raw, ok := a["args"].([]any); ok && len(raw) > 0 {
		args := make([]string, 0, len(raw))
		for _, v := range raw {
			s, ok := v.(string)
			if !ok {
				return nil, errors.New("args must be strings")
			}
			args = append(args, s)
		}
		p["args"] = args
	} else if url := strArg(a, "url"); url != "" {
		req := map[string]any{"url": url, "method": "GET"}
		if m := strArg(a, "method"); m != "" {
			req["method"] = strings.ToUpper(m)
		}
		if h, ok := a["headers"].(map[string]any); ok {
			var rows []map[string]any
			for k, v := range h {
				if s, ok := v.(string); ok {
					rows = append(rows, map[string]any{"name": k, "value": s, "enabled": true})
				}
			}
			req["headers"] = rows
		}
		if b := strArg(a, "body"); b != "" {
			mode := "raw"
			if json.Valid([]byte(b)) {
				mode = "json"
			}
			req["body"] = map[string]any{"mode": mode, "text": b}
			if req["method"] == "GET" && strArg(a, "method") == "" {
				req["method"] = "POST"
			}
		}
		p["request"] = req
	} else {
		return nil, errors.New("give args (curl or wget arguments) or url")
	}
	if boolArg(a, "send") {
		p["send"] = true
	}
	if v, ok := a["open"].(bool); ok {
		p["open"] = v
	}
	for k, field := range map[string]string{"environment": "environment", "desktop": "desktop"} {
		if v := strArg(a, k); v != "" {
			p[field] = v
		}
	}
	return p, nil
}
