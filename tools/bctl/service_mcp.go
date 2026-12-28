package main

import (
	"encoding/json"
	"errors"
	"fmt"
	"strings"
)

// The service MCP tools: the long-running programs a host's session server keeps running, as `bctl service` (service.go).

func serviceMCPTools() []mcpTool {
	return []mcpTool{
		{
			Name: "service_list",
			Description: "The services of a host: long-running programs its session server keeps running by a restart rule. Each with its state " +
				"(running, backoff = waiting to restart, crash-loop, ended, stopped by the user, missing, unsure ...), processId, last error and output, next try, and recycling (how it stands, the last one, a leak).",
			InputSchema: schema(nil),
			Annotations: readOnly,
			handler: func(s *mcpServer, a map[string]any) (string, error) {
				return serviceTool(s, a, "list", map[string]any{})
			},
		},
		{
			Name: "service_add",
			Description: "Declare a long-running program (an agent that loops, a dev server, a feed) a service: it starts now, and again after a crash, " +
				"a server restart or a reboot, never twice at once. The user is asked first. On this host only. Not for builds or tests (run_command).",
			InputSchema: schema(map[string]map[string]any{
				"name": str("1-40 letters, digits, '.', '_' or '-'."),
				"command": {"type": "array", "items": map[string]any{"type": "string"},
					"description": "Program and arguments. Not a shell line, and never a credential in it."},
				"cwd": str("Its folder: a full path, or one under ~. Default: yours."),
				"restart": {"type": "string", "enum": restartRules,
					"description": "always (default) | on-failure (not after exit code 0) | never (one run each time it is started; for what must not run twice)."},
				"secrets": {"type": "array", "items": map[string]any{"type": "string"},
					"description": "Names of keys from Settings > Secrets to set in its environment (secret_list)."},
				"about":   str("What it does, in a few words, for the user."),
				"outside": flag("Something else restarts it: it is only shown, nothing is started, and the user is not asked. Then service_control attach."),
				"recycle": {"type": "object", "additionalProperties": map[string]any{"type": "string"}, "description": "When tman ends it and starts it anew before it does harm, " +
					"on a host whose tman can (recycling.state says needs-tman when not). Any of after \"24h\", mem \"1g\", growth \"50%\", stall \"10m\", health \"<shell line>\" " +
					"with healthEvery \"30s\" and healthFails \"3\"; window \"02:00-05:00\" and wait \"1h\" for after and growth."},
				"replace": flag("Replace the service of that name. A copy that runs goes on as it was until service_control restart."),
			}, "name", "command"),
			handler: func(s *mcpServer, a map[string]any) (string, error) {
				name, err := requireStr(a, "name")
				if err != nil {
					return "", err
				}
				command, err := allStrings(a, "command")
				if err != nil {
					return "", err
				}
				if len(command) == 0 {
					return "", errors.New("command is required")
				}
				secrets, err := allStrings(a, "secrets")
				if err != nil {
					return "", err
				}
				params := map[string]any{"name": name, "command": command[0], "args": append([]string{}, command[1:]...)}
				for _, k := range []string{"cwd", "restart", "about"} {
					if v := strArg(a, k); v != "" {
						params[k] = v
					}
				}
				if rule := strArg(a, "restart"); rule != "" && !isRestartRule(rule) {
					return "", fmt.Errorf("restart is always, on-failure or never")
				}
				if len(secrets) > 0 {
					params["secrets"] = secrets
				}
				if rules, given := a["recycle"]; given && rules != nil {
					if _, ok := rules.(map[string]any); !ok {
						return "", errors.New("recycle must be an object")
					}
					params["recycle"] = rules
				}
				if boolArg(a, "outside") {
					params["supervisedBy"] = "outside"
				}
				if boolArg(a, "replace") {
					params["replace"] = true
				}
				if err := placeService(params); err != nil {
					return "", err
				}
				return serviceTool(s, a, "add", params)
			},
		},
		{
			Name: "service_control",
			Description: "Stop, start, restart or remove a service, or attach the terminal it runs in when something else restarts it. A stop stays a stop " +
				"until it is started again, also after a server restart. The user is asked, except for a restart and an attach. On this host only.",
			InputSchema: schema(map[string]map[string]any{
				"name":     str("The service's name (service_list)."),
				"action":   {"type": "string", "enum": serviceActions, "description": "stop | start (also after a crash loop) | restart | remove | attach."},
				"terminal": str("With attach: the terminal (%N, process id or name), yours or one you started. Default: yours."),
			}, "name", "action"),
			Annotations: destructive,
			handler: func(s *mcpServer, a map[string]any) (string, error) {
				name, err := requireStr(a, "name")
				if err != nil {
					return "", err
				}
				action := strArg(a, "action")
				known := false
				for _, k := range serviceActions {
					known = known || k == action
				}
				if !known {
					return "", errors.New("action is stop, start, restart, remove or attach")
				}
				params := map[string]any{"name": name}
				if v, given := a["terminal"]; given && v != nil {
					t, _ := v.(string)
					if strings.TrimSpace(t) == "" { // left out it means the caller's own, which this is not
						return "", errors.New("terminal must name a terminal")
					}
					if action != "attach" {
						return "", errors.New("terminal goes with attach only")
					}
					params["terminal"] = t
				}
				return serviceTool(s, a, action, params)
			},
		},
	}
}

// allStrings is a list argument whose every element must be a string: a service is saved and started again for good, so
// nothing of what was asked for may be left out of it.
func allStrings(a map[string]any, k string) ([]string, error) {
	list := strListArg(a, k)
	if v, given := a[k]; given && v != nil {
		if all, ok := v.([]any); !ok || len(all) != len(list) {
			return nil, fmt.Errorf("%s must be a list of strings", k)
		}
	}
	return list, nil
}

var serviceActions = []string{"stop", "start", "restart", "remove", "attach"}

func serviceTool(s *mcpServer, a map[string]any, sub string, params map[string]any) (string, error) {
	if err := checkServiceHost(sub, strArg(a, "host")); err != nil {
		return "", err
	}
	return s.withClient(a, func(c *Client) (string, error) {
		r, err := c.Call("service."+sub, params)
		if err != nil {
			return "", serviceRefusal(err)
		}
		var changed struct {
			Service serviceEntry `json:"service"`
		}
		_ = json.Unmarshal(r, &changed)
		if note := recycleIgnored(sub, params, changed.Service); note != "" {
			return string(r) + "\n" + note, nil
		}
		return string(r), nil
	})
}
