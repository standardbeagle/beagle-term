package main

import (
	"encoding/json"
	"os"
	"regexp"
	"strings"
)

// Desktop layouts as files (docs/features/desktop-layouts.md): `bctl desktop layouts|save|open`. The daemon of the
// repository's host does the work. It writes .beagleterm/<name>.layout.kdl, asks the user to trust it, and makes the desktop.

const desktopSaveUsage = "save <desktop> [--name LAYOUT] [--path DIR] [--replace]"

var notInLayoutName = regexp.MustCompile(`[^a-z0-9._-]+`)

// layoutName is a desktop's name as a layout (and so a file) can be called.
func layoutName(desktop string) string {
	name := strings.Trim(notInLayoutName.ReplaceAllString(strings.ToLower(desktop), "-"), "-.")
	if len(name) > 64 {
		name = name[:64]
	}
	if name == "" {
		return "desktop"
	}
	return name
}

// layoutPath is the folder whose repository is meant: --path, else the current directory.
func layoutPath(path string) (string, error) {
	if path != "" {
		return path, nil
	}
	dir, err := os.Getwd()
	if err != nil {
		return "", usagef("no current directory (%v); name the repository with --path", err)
	}
	return dir, nil
}

func desktopLayout(c *Client, sub string, args []string) (json.RawMessage, error) {
	path, args := takeStringFlag(args, "--path")
	name, args := takeStringFlag(args, "--name")
	var pos []string
	for _, a := range args {
		switch {
		case a == "--replace" && sub == "save", a == "--another" && sub == "open":
		case strings.HasPrefix(a, "--"):
			return nil, usagef("desktop %s does not take %s", sub, a)
		default:
			pos = append(pos, a)
		}
	}
	if name != "" && sub != "save" {
		return nil, usagef("--name is for save")
	}

	if sub == "save" {
		if len(pos) != 1 {
			return nil, usagef("usage: bctl desktop %s", desktopSaveUsage)
		}
		r, err := resolveRefs(c, pos[0], "")
		if err != nil {
			return nil, err
		}
		switch d := r.Desktop; {
		case d.ambiguous():
			return nil, ambiguousRef("desktop", pos[0], d)
		case d.one() && !d.Local:
			return nil, usagef("%q is a desktop on %s; save it there, or from its menu in the window", pos[0], ownerLabel(d.Owner, false))
		case !d.one():
			return nil, &desktopNotFound{"desktop", pos[0]}
		}
		if name == "" {
			name = layoutName(r.Desktop.Name)
		}
		params := map[string]any{"desktopId": r.Desktop.ID, "name": name, "replace": hasFlag(args, "--replace")}
		// Without --path the daemon takes the repository the desktop was opened from or works in.
		if path != "" {
			params["path"] = path
		}
		return c.Call("desktop.saveLayout", params)
	}

	path, err := layoutPath(path)
	if err != nil {
		return nil, err
	}
	if sub == "layouts" {
		if len(pos) > 0 {
			return nil, usagef("usage: bctl desktop layouts [--path DIR]")
		}
		return c.Call("desktop.layouts", map[string]any{"path": path})
	}
	if len(pos) != 1 {
		return nil, usagef("usage: bctl desktop open <layout> [--path DIR] [--another] (bctl desktop layouts lists them)")
	}
	return c.Call("desktop.openLayout", map[string]any{"path": path, "name": pos[0], "another": hasFlag(args, "--another")})
}
