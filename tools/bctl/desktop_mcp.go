package main

import "fmt"

// desktopMCPTools mirror `bctl desktop`: the same verbs, the same reference rules, the same
// forwarding through the window for a desktop another host owns (desktopRun does all of it).
func desktopMCPTools() []mcpTool {
	host := str("Whose daemon to ask: wsl://distro or ssh://user@host. Omit for this host's.")
	desktop := str("A desktop: its id, its name (case-insensitive) or an id prefix of 4+ characters. Another host's desktop works while the BeagleTerm window is open.")
	process := str("A terminal on a desktop: the processId terminal_list prints, its desktop process id, its name, or an id prefix.")
	run := func(sub string, build func(a map[string]any) ([]string, error)) func(s *mcpServer, a map[string]any) (string, error) {
		return func(s *mcpServer, a map[string]any) (string, error) {
			args, err := build(a)
			if err != nil {
				return "", err
			}
			return s.withClient(a, func(c *Client) (string, error) {
				r, err := desktopRun(c, sub, args)
				if err != nil {
					return "", desktopErr(err)
				}
				return string(r), nil
			})
		}
	}
	need := func(keys ...string) func(a map[string]any) ([]string, error) {
		return func(a map[string]any) ([]string, error) {
			var out []string
			for _, k := range keys {
				v, err := requireStr(a, k)
				if err != nil {
					return nil, err
				}
				out = append(out, v)
			}
			return out, nil
		}
	}
	withSize := func(keys ...string) func(a map[string]any) ([]string, error) {
		return func(a map[string]any) ([]string, error) {
			out, err := need(keys...)(a)
			if err != nil {
				return nil, err
			}
			if n := numArg(a, "size", 0); n > 0 {
				out = append(out, "--size", fmt.Sprint(int(n)))
			}
			return out, nil
		}
	}

	return []mcpTool{
		{
			Name:        "desktop_list",
			Description: "List the desktops (the BeagleTerm window's tabs) this host's daemon owns, with their terminals, plus 'elsewhere': desktops other hosts own, as the open window reported them.",
			InputSchema: schema(map[string]map[string]any{"host": host}),
			Annotations: readOnly,
			handler:     run("list", func(map[string]any) ([]string, error) { return nil, nil }),
		},
		{
			Name:        "desktop_new",
			Description: "Make a new desktop on this host. It appears as a tab in every open BeagleTerm window (without stealing focus).",
			InputSchema: schema(map[string]map[string]any{"name": str("The desktop's name."), "host": host}, "name"),
			handler:     run("new", need("name")),
		},
		{
			Name:        "desktop_rename",
			Description: "Rename a desktop.",
			InputSchema: schema(map[string]map[string]any{"desktop": desktop, "name": str("The new name."), "host": host}, "desktop", "name"),
			handler:     run("rename", need("desktop", "name")),
		},
		{
			Name:        "desktop_close",
			Description: "Close a desktop's tab. Its terminals keep running; desktop_attach brings it back.",
			InputSchema: schema(map[string]map[string]any{"desktop": desktop, "host": host}, "desktop"),
			handler:     run("close", need("desktop")),
		},
		{
			Name:        "desktop_attach",
			Description: "Show a closed desktop as a tab again, with everything it held.",
			InputSchema: schema(map[string]map[string]any{"desktop": desktop, "host": host}, "desktop"),
			handler:     run("attach", need("desktop")),
		},
		{
			Name:        "desktop_shutdown",
			Description: "End a desktop and everything running in it. Only a desktop this host owns; terminals it has on other hosts are ended through the open window.",
			InputSchema: schema(map[string]map[string]any{"desktop": desktop, "host": host}, "desktop"),
			Annotations: destructive,
			handler:     run("shutdown", need("desktop")),
		},
		{
			Name:        "desktop_move",
			Description: "Move a terminal to another desktop. Across hosts' desktops it goes through the open window.",
			InputSchema: schema(map[string]map[string]any{"process": process, "desktop": desktop, "host": host}, "process", "desktop"),
			handler:     run("move", need("process", "desktop")),
		},
		{
			Name:        "desktop_dock",
			Description: "Put a terminal in its desktop's dock (docked), or back as a pane with undock=true. column picks the dock column: preview columns show each terminal's live screen, compact columns a small icon with badges - put what needs watching in a preview column and what can wait in a compact one.",
			InputSchema: schema(map[string]map[string]any{"process": process, "undock": flag("Put it back as a pane instead."),
				"size":   num("Optional pinned size, 1-100."),
				"column": str("Optional dock column: its id, its 1-based position, or a type (preview or compact: the first column of that type). desktop_list shows each desktop's dockColumns."),
				"host":   host}, "process"),
			handler: func(s *mcpServer, a map[string]any) (string, error) {
				sub := "dock"
				if boolArg(a, "undock") {
					sub = "undock"
				}
				col := strArg(a, "column")
				return run(sub, func(a map[string]any) ([]string, error) {
					out, err := withSize("process")(a)
					if err == nil && col != "" && sub == "dock" {
						out = append(out, "--column", col)
					}
					return out, err
				})(s, a)
			},
		},
		{
			Name:        "desktop_pin",
			Description: "Keep a terminal's size fixed when the desktop is resized, or stop with off=true.",
			InputSchema: schema(map[string]map[string]any{"process": process, "off": flag("Unpin instead."),
				"size": num("Optional size, 1-100."), "host": host}, "process"),
			handler: run("pin", func(a map[string]any) ([]string, error) {
				out, err := withSize("process")(a)
				if err == nil && boolArg(a, "off") {
					out = append(out, "--off")
				}
				return out, err
			}),
		},
		{
			Name:        "desktop_focus",
			Description: "Bring a desktop or terminal forward in the BeagleTerm window. The tab switches only if the window already has focus; otherwise the tab is marked for attention. Needs the window open.",
			InputSchema: schema(map[string]map[string]any{"target": str("A desktop or a terminal (same reference rules)."), "host": host}, "target"),
			handler:     run("focus", need("target")),
		},
		{
			Name:        "desktop_split",
			Description: "Show a terminal beside another (default: the foreground one) in the BeagleTerm window, or close the split with off=true. Needs the window open.",
			InputSchema: schema(map[string]map[string]any{"process": process, "beside": str("The terminal to split beside."),
				"down": flag("Split below instead of to the right."), "off": flag("Close the split."), "host": host}, "process"),
			handler: run("split", func(a map[string]any) ([]string, error) {
				out, err := need("process")(a)
				if err != nil {
					return nil, err
				}
				if b := strArg(a, "beside"); b != "" {
					out = append(out, "--beside", b)
				}
				if boolArg(a, "down") {
					out = append(out, "--down")
				}
				if boolArg(a, "off") {
					out = append(out, "--off")
				}
				return out, nil
			}),
		},
		{
			Name:        "desktop_layouts",
			Description: "List the desktop layouts a repository ships (.beagleterm/*.layout.kdl): what each would show and start, whether the user trusts them, and the desktop each is open as.",
			InputSchema: schema(map[string]map[string]any{"path": str("A folder of the repository. Omit for the current directory."), "host": host}),
			Annotations: readOnly,
			handler:     run("layouts", layoutArgs(nil, "path")),
		},
		{
			Name:        "desktop_save_layout",
			Description: "Save a desktop's arrangement (panels, places, folders, hosts, commands) to .beagleterm/<name>.layout.kdl in its repository. Chats, environment values and commands that look like they hold a secret are left out; 'notes' in the reply says what was. The user is asked to trust the changed config again.",
			InputSchema: schema(map[string]map[string]any{"desktop": desktop, "name": str("The layout's name: letters, digits, - _ . Omit to use the desktop's."),
				"path": str("A folder of the repository to save to. Omit for the one the desktop works in."), "replace": flag("Write over a layout of that name."), "host": host}, "desktop"),
			handler: run("save", layoutArgs(need("desktop"), "name", "path", "replace")),
		},
		{
			Name:        "desktop_open_layout",
			Description: "Make a desktop from a layout of a repository. Nothing opens before the user trusted the file in the window, and its commands wait for the user's Start unless the file says wait=false. A layout that is open already is shown, not doubled.",
			InputSchema: schema(map[string]map[string]any{"layout": str("The layout's name (desktop_layouts lists them)."), "path": str("A folder of the repository. Omit for the current directory."),
				"another": flag("Open another copy although one is open."), "host": host}, "layout"),
			handler: run("open", layoutArgs(need("layout"), "path", "another")),
		},
	}
}

// layoutArgs adds the optional flags of `bctl desktop layouts|save|open` that were given to what first built.
func layoutArgs(first func(map[string]any) ([]string, error), flags ...string) func(map[string]any) ([]string, error) {
	return func(a map[string]any) ([]string, error) {
		var out []string
		if first != nil {
			var err error
			if out, err = first(a); err != nil {
				return nil, err
			}
		}
		for _, f := range flags {
			if v := strArg(a, f); v != "" {
				out = append(out, "--"+f+"="+v)
			} else if boolArg(a, f) {
				out = append(out, "--"+f)
			}
		}
		return out, nil
	}
}

// desktopErr adds the owner a refusal named, so an agent is told where the desktop lives, and the
// records a shutdown could not end (describeDesktopError).
func desktopErr(err error) error {
	if rpcErr, ok := err.(*RPCError); ok {
		if msg := describeDesktopError(rpcErr); msg != rpcErr.Message {
			return fmt.Errorf("%s", msg)
		}
	}
	return err
}
