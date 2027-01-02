package main

import (
	"encoding/json"
	"errors"
	"fmt"
	"os"
	"time"
)

// The backlog MCP tools: the project's queue of agent sessions, as `bctl backlog` (backlog.go).
// The host's session server owns the queue and decides when each item starts.

func backlogMCPTools() []mcpTool {
	project := str("A project key, name or path inside a checkout. Default: the project of your working directory.")
	id := str("The item id (bl_…) backlog_add or backlog_list returned.")
	model := str("The model it runs on, from backlog_source_list's agents. Default: what the agent's CLI is set to.")
	effort := str("The reasoning effort, from the same list. An agy model's name says it already. Default: as the CLI is set.")
	rules := map[string]any{"type": "array", "items": map[string]any{"type": "object"},
		"description": "Tasks with a tag start on another agent: [{tag, agent, model?, effort?}], e.g. {tag: \"neon\", agent: \"agy\", model: \"gemini-4-neon-high\"}. The first that fits counts."}
	return append(backlogReadyMCPTools(), []mcpTool{
		{
			Name: "backlog_add",
			Description: "Queue a new agent session (claude or agy) for a project instead of starting it now; the session " +
				"server starts it in its own terminal when there is room (running cap, machine capacity, not paused). " +
				"Use it to hand off follow-up work the user should not have to start by hand. Returns {item} with its id, " +
				"state and what it waits for.",
			InputSchema: schema(map[string]map[string]any{
				"prompt":   str("The agent's task, up to 16000 characters."),
				"project":  project,
				"cwd":      str("Directory to start it in (absolute on the host). Default: the project's root."),
				"branch":   str("The branch its work starts from and is merged into. Default: the project's, else the repository's default branch."),
				"agent":    {"type": "string", "enum": backlogAgents, "description": "claude | agy. Default: the host picks when it starts: claude, or agy while claude is missing or its account is short. Name one to give a model or an effort."},
				"model":    model,
				"effort":   effort,
				"title":    str("One line the queue shows (up to 120). Default: the prompt's first line."),
				"priority": {"type": "string", "enum": backlogPriorities, "description": "urgent | high | normal (default; medium is the same) | low."},
				"proof":    str("What proof it brings when it is finished, where that is not what its project wants: video=never,report=always. Kinds: video, presentation, report, press-release; each always, when-it-applies or never."),
				"desktop":  str("The desktop (id or name) to put its terminal on when it starts."),
				"settles_branches": map[string]any{"type": "boolean", "description": "It merges or drops every branch left over in the project, " +
					"so it is not held by them. One per project; with an empty prompt it gets the standard one."},
				"estimate": map[string]any{"type": "object", "description": "What it will use: {cores, mem_mb}."},
				"source": map[string]any{"type": "object",
					"description": "Where the work came from: {kind, ref, url}, e.g. {kind: \"github\", ref: \"owner/repo#12\", url}. Default {kind: \"mcp\"}."},
			}, "prompt"),
			handler: func(s *mcpServer, a map[string]any) (string, error) {
				add := backlogAdd{Project: strArg(a, "project"), Cwd: strArg(a, "cwd"), Branch: strArg(a, "branch"), Proof: strArg(a, "proof"), Agent: strArg(a, "agent"),
					Model: strArg(a, "model"), Effort: strArg(a, "effort"),
					Prompt: strArg(a, "prompt"), Title: strArg(a, "title"), Priority: strArg(a, "priority"),
					Desktop: strArg(a, "desktop"), Source: backlogSource{Kind: "mcp"},
					SettlesBranches: boolArg(a, "settles_branches")}
				if est, ok, err := objArg(a, "estimate"); err != nil {
					return "", err
				} else if ok {
					m, _ := est.(map[string]any)
					add.Cores = int(numArg(m, "cores", 0))
					add.MemMb = int(numArg(m, "mem_mb", numArg(m, "memMb", 0)))
				}
				if src, ok, err := objArg(a, "source"); err != nil {
					return "", err
				} else if ok {
					b, _ := json.Marshal(src)
					var in backlogSource
					if err := json.Unmarshal(b, &in); err != nil {
						return "", fmt.Errorf("source must be {kind, ref, url}: %v", err)
					}
					if in.Kind != "" {
						add.Source.Kind = in.Kind
					}
					add.Source.Ref, add.Source.URL = in.Ref, in.URL
				}
				cwd := ""
				if add.Project == "" && add.Cwd == "" {
					cwd, _ = os.Getwd()
				}
				params, err := add.params(cwd)
				if err != nil {
					return "", err
				}
				said, err := backlogCall(s, a, "backlog.add", params)
				if err != nil {
					return "", err
				}
				if err := checkAddKept(json.RawMessage(said), params, func(id string) error {
					_, err := backlogCall(s, a, "backlog.remove", map[string]any{"id": id})
					return err
				}); err != nil {
					return "", err
				}
				return said, nil
			},
		},
		{
			Name: "backlog_assign",
			Description: "Change who does an item that has not started: its agent, model and effort, and with here that this host takes an item " +
				"no host was chosen for. Without here such an item goes by itself to a connected host that has the project and room.",
			InputSchema: schema(map[string]map[string]any{
				"id":     id,
				"agent":  {"type": "string", "enum": append(append([]string{}, backlogAgents...), "any"), "description": "claude | agy | any (the host picks when it starts). Another agent forgets the model and effort."},
				"model":  str("One of the agent's models from backlog_source_list; \"default\" leaves it to its CLI."),
				"effort": str("One of its efforts; \"default\" leaves it to its CLI."),
				"here":   flag("This host takes it."),
			}, "id"),
			handler: func(s *mcpServer, a map[string]any) (string, error) {
				itemID, err := requireStr(a, "id")
				if err != nil {
					return "", err
				}
				var given []string
				for _, name := range []string{"agent", "model", "effort"} {
					if v := strArg(a, name); v != "" {
						given = append(given, "--"+name, v)
					}
				}
				params, _, err := takeAssignment(given)
				if err != nil {
					return "", err
				}
				here := boolArg(a, "here")
				if len(params) == 0 && !here {
					return "", errors.New("name an agent, a model, an effort, or here")
				}
				var r string
				if len(params) > 0 {
					params["id"] = itemID
					if r, err = backlogCall(s, a, "backlog.update", params); err != nil {
						return "", err
					}
					if err := checkAssigned(json.RawMessage(r), params); err != nil {
						return "", err
					}
					if !here {
						return r, nil
					}
				}
				return backlogCall(s, a, "backlog.takeHere", map[string]any{"id": itemID})
			},
		},
		{
			Name: "backlog_list",
			Description: "List the backlog of agent sessions, grouped by project: each item's state (entered, ready, queued on a host without plans, " +
				"starting, running, failed, finished), its plan and why it is not ready (planning), priority, title, what a queued one waits for (waitingText) and the processId a " +
				"started one runs in, with slot for an idle one (finished, waiting without counting, or why it still counts); " +
				"plus whether starting is paused and running/maxRunning. Finished items only with all.",
			InputSchema: schema(map[string]map[string]any{
				"project": str("Only this project (a key, name or path). Default: every project on this host."),
				"all":     flag("Include finished items."),
			}),
			Annotations: readOnly,
			handler: func(s *mcpServer, a map[string]any) (string, error) {
				params := map[string]any{}
				if p := strArg(a, "project"); p != "" {
					params["project"] = p
				}
				r, err := backlogCall(s, a, "backlog.list", params)
				if err != nil || boolArg(a, "all") {
					return r, err
				}
				return string(filterFinished(json.RawMessage(r))), nil
			},
		},
		{
			Name:        "backlog_remove",
			Description: "Take an item out of the backlog. A running agent keeps running; only the record goes.",
			InputSchema: schema(map[string]map[string]any{"id": id}, "id"),
			Annotations: destructive,
			handler:     backlogByID("backlog.remove"),
		},
		{
			Name:        "backlog_reorder",
			Description: "Move a queued item: just above another (before_id, taking that item's priority), or to the top or bottom of its priority (position). The reply's undo (priority, rank and from) is the move that puts it back, refused once somebody else has moved the item. See what it makes later first: backlog_plan, and pass its order.",
			InputSchema: schema(map[string]map[string]any{
				"id":        id,
				"before_id": str("Put it just above this item."),
				"position":  {"type": "string", "enum": []string{"top", "bottom"}, "description": "top | bottom, instead of before_id."},
				"priority":  movePriority,
				"rank":      {"type": "number", "description": "To undo a move: the rank its undo named, with that priority and from."},
				"from":      {"type": "object", "description": "To undo a move: its undo's from, as it is."},
				"order":     str("The order backlog_plan answered with: refused when the queue has changed since."),
			}, "id"),
			handler: func(s *mcpServer, a map[string]any) (string, error) {
				itemID, err := requireStr(a, "id")
				if err != nil {
					return "", err
				}
				params, err := moveArgs(a, itemID)
				if err != nil {
					return "", err
				}
				if order := strArg(a, "order"); order != "" {
					params["order"] = order
				}
				return backlogCall(s, a, "backlog.reorder", params)
			},
		},
		{
			Name: "backlog_plan",
			Description: "When each queued and running backlog item is likely to start and end, as ranges (half by, 8 in 10 by) measured on earlier runs on this host; a missing time says why. " +
				"With move_id and before_id or position: what that move would make earlier and later. Changes nothing.",
			InputSchema: schema(map[string]map[string]any{
				"project":   str("Only this project's items (name, key or path). Default: every project, since they share the places."),
				"move_id":   str("Try moving this item."),
				"before_id": str("Try it just above this item."),
				"position":  {"type": "string", "enum": []string{"top", "bottom"}, "description": "top | bottom, instead of before_id."},
				"priority":  movePriority,
			}),
			Annotations: readOnly,
			handler: func(s *mcpServer, a map[string]any) (string, error) {
				params := map[string]any{}
				if p := strArg(a, "project"); p != "" {
					params["project"] = p
				}
				if moving := strArg(a, "move_id"); moving != "" {
					move, err := moveArgs(a, moving)
					if err != nil {
						return "", err
					}
					params["move"] = move
				} else if strArg(a, "before_id")+strArg(a, "position")+strArg(a, "priority") != "" {
					return "", errors.New("give move_id, the item to try moving")
				}
				raw, err := backlogCall(s, a, "backlog.plan", params)
				if err != nil {
					return "", err
				}
				return withLocalTimes(json.RawMessage(raw), time.Now(), "at", "halfBy", "mostBy"), nil
			},
		},
		{
			Name: "backlog_pause",
			Description: "Stop the backlog starting queued items, for every project or one. Agents already running carry on. " +
				"Use when the user wants the machine left alone for now.",
			InputSchema: schema(map[string]map[string]any{"project": str("Only this project. Default: everything.")}),
			handler:     backlogByProject("backlog.pause"),
		},
		{
			Name:        "backlog_resume",
			Description: "Let the backlog start queued items again, for every project or one, after backlog_pause.",
			InputSchema: schema(map[string]map[string]any{"project": str("Only this project. Default: the global pause.")}),
			handler:     backlogByProject("backlog.resume"),
		},
		{
			Name: "backlog_limit",
			Description: "Set how many agents this host runs at once, for good. With fewer than now none is ended: no new one starts until enough have finished. " +
				"Only when the user asks for it.",
			InputSchema: schema(map[string]map[string]any{"most": {"type": "integer", "minimum": 1, "maximum": backlogMostRunning, "description": "The most agents at once."}}, "most"),
			handler: func(s *mcpServer, a map[string]any) (string, error) {
				return backlogCall(s, a, "backlog.limit", map[string]any{"most": int(numArg(a, "most", 0))})
			},
		},
		{
			Name:        "backlog_retry",
			Description: "Queue a failed or finished item again (its attempts start over).",
			InputSchema: schema(map[string]map[string]any{"id": id}, "id"),
			handler:     backlogByID("backlog.retry"),
		},
		{
			Name:        "backlog_clear",
			Description: "Forget the backlog's finished and failed items, for every project or one. Their terminals and worktrees are left alone.",
			InputSchema: schema(map[string]map[string]any{"project": str("Only this project. Default: every project.")}),
			Annotations: destructive,
			handler:     backlogByProject("backlog.clear"),
		},
		{
			Name: "backlog_source_list",
			Description: "List the backlog's sources: other trackers (worktrack, …) whose ready tasks are imported into a project's " +
				"queue, each with what its last pull found; and the kinds this host has with the settings each takes, and the models and efforts each agent takes.",
			InputSchema: schema(map[string]map[string]any{}),
			Annotations: readOnly,
			handler: func(s *mcpServer, a map[string]any) (string, error) {
				return backlogCall(s, a, "backlog.sources", map[string]any{})
			},
		},
		{
			Name: "backlog_source_add",
			Description: "Import a tracker's ready tasks into a project's backlog, e.g. kind worktrack with settings {workspace, tag}. " +
				"Each imported item claims its task's lease just before it starts, renews it while the agent runs, and " +
				"completes or gives the task back when it ends. Returns {source}.",
			InputSchema: schema(map[string]map[string]any{
				"kind":     str("The adapter (backlog_source_list names them), e.g. worktrack."),
				"project":  project,
				"settings": map[string]any{"type": "object", "description": "The adapter's settings as strings, e.g. {\"workspace\": \"alpha\", \"tag\": \"agent\"}."},
				"agent":    {"type": "string", "enum": backlogAgents, "description": "Which agent its items start: claude (default) | agy."},
				"model":    model,
				"effort":   effort,
				"rules":    rules,
			}, "kind"),
			handler: func(s *mcpServer, a map[string]any) (string, error) {
				kind, err := requireStr(a, "kind")
				if err != nil {
					return "", err
				}
				settings := map[string]string{}
				if raw, ok, err := objArg(a, "settings"); err != nil {
					return "", err
				} else if ok {
					m, _ := raw.(map[string]any)
					for k, v := range m {
						sv, isStr := v.(string)
						if !isStr {
							return "", fmt.Errorf("setting %s must be a string", k)
						}
						settings[k] = sv
					}
				}
				project := strArg(a, "project")
				if project == "" {
					project, _ = os.Getwd()
				}
				params := map[string]any{"kind": kind, "project": project, "settings": settings}
				if err := sourceStartArgs(a, params); err != nil {
					return "", err
				}
				return backlogCall(s, a, "backlog.addSource", params)
			},
		},
		{
			Name: "backlog_source_update",
			Description: "Change what a source's items start (agent, model, effort, tag rules), for those it imports from now on. " +
				"What is left out stays; an empty model or effort is the CLI's own setting, and rules replaces them all. Returns {source}.",
			InputSchema: schema(map[string]map[string]any{
				"id":              str("The source id (src_…) backlog_source_list returned."),
				"agent":           {"type": "string", "enum": backlogAgents, "description": "claude | agy."},
				"model":           model,
				"effort":          effort,
				"rules":           rules,
				"ask_permissions": flag("Have agy ask for permission also in a worktree of its own. Only the user can end that, in the window."),
			}, "id"),
			handler: func(s *mcpServer, a map[string]any) (string, error) {
				id, err := requireStr(a, "id")
				if err != nil {
					return "", err
				}
				params := map[string]any{"id": id}
				if err := sourceStartArgs(a, params); err != nil {
					return "", err
				}
				if boolArg(a, "ask_permissions") {
					params["skipPermissions"] = false
				}
				if len(params) == 1 {
					return "", errors.New("give what to change: agent, model, effort, rules or ask_permissions")
				}
				return backlogCall(s, a, "backlog.updateSource", params)
			},
		},
		{
			Name:        "backlog_source_remove",
			Description: "Stop importing from a source. Its queued items leave the backlog (the tasks stay in their tracker); refused while one of its items runs.",
			InputSchema: schema(map[string]map[string]any{"id": str("The source id (src_…) backlog_source_list returned.")}, "id"),
			Annotations: destructive,
			handler:     backlogByID("backlog.removeSource"),
		},
	}...)
}

// sourceStartArgs puts what a source's items start into params: only what was given, an empty model or effort included.
func sourceStartArgs(a, params map[string]any) error {
	for _, name := range []string{"agent", "model", "effort"} {
		if v, ok := a[name].(string); ok && (v != "" || name != "agent") {
			params[name] = v
		}
	}
	raw, ok := a["rules"]
	if !ok || raw == nil {
		return nil
	}
	list, ok := raw.([]any)
	if !ok {
		return errors.New("rules must be a list of {tag, agent, model?, effort?}")
	}
	params["rules"] = list
	return nil
}

func backlogByID(method string) func(s *mcpServer, a map[string]any) (string, error) {
	return func(s *mcpServer, a map[string]any) (string, error) {
		id, err := requireStr(a, "id")
		if err != nil {
			return "", err
		}
		return backlogCall(s, a, method, map[string]any{"id": id})
	}
}

func backlogByProject(method string) func(s *mcpServer, a map[string]any) (string, error) {
	return func(s *mcpServer, a map[string]any) (string, error) {
		params := map[string]any{}
		if p := strArg(a, "project"); p != "" {
			params["project"] = p
		}
		return backlogCall(s, a, method, params)
	}
}

var movePriority = map[string]any{"type": "string", "enum": backlogPriorities,
	"description": "With position: the priority it takes. Default: the one it has."}

// moveArgs is a move as the daemon takes it, from before_id or position.
func moveArgs(a map[string]any, id string) (map[string]any, error) {
	before, pos, priority := strArg(a, "before_id"), strArg(a, "position"), strArg(a, "priority")
	if rank, ok := a["rank"].(float64); ok {
		from, ok := a["from"].(map[string]any)
		if before != "" || pos != "" || priority == "" || !ok {
			return nil, errors.New("rank goes with priority and from: all three from a move's undo")
		}
		return map[string]any{"id": id, "priority": priority, "rank": rank, "from": from}, nil
	}
	if (before == "") == (pos == "") {
		return nil, errors.New("give before_id or position, one of them")
	}
	if pos != "" && pos != "top" && pos != "bottom" {
		return nil, fmt.Errorf("position %q: top or bottom", pos)
	}
	params := map[string]any{"id": id}
	if before != "" {
		params["beforeId"] = before
	} else {
		params["position"] = pos
	}
	if priority != "" {
		params["priority"] = backlogPriority(priority)
	}
	return params, nil
}

func backlogCall(s *mcpServer, a map[string]any, method string, params map[string]any) (string, error) {
	return s.withClient(a, func(c *Client) (string, error) {
		r, err := c.Call(method, params)
		if err != nil {
			return "", errors.New(backlogRefusalText(err))
		}
		return string(r), nil
	})
}
