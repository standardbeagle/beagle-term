package main

import (
	"fmt"
	"os"
	"path/filepath"
	"regexp"
	"runtime"
	"strings"
)

// beaglectl web start --at-login | web autostart off|status: start the web host add-on when the user logs in,
// with the arguments it was started with. Opt-in, per user, no elevation, and the add-on stays optional:
//
//   - Windows: a value in HKCU\Software\Microsoft\Windows\CurrentVersion\Run. The uninstaller removes it
//     (WebAutostart.RemoveAll, Velopack's before-uninstall hook). It runs `BeagleTerm.exe --serve <args>` when the
//     app is beside beaglectl: the app is a GUI-subsystem exe that claims a hidden console before it starts the
//     add-on, so nothing flashes on screen at log-in, which the add-on (a console app) started directly would do.
//   - Linux: an XDG autostart entry, ~/.config/autostart/<name>.desktop.
//   - macOS: a LaunchAgent, ~/Library/LaunchAgents/<label>.plist (RunAtLoad).
//
// One entry per instance (webAutostartName); the instance itself rides on the command line (--instance).

const webAutostartBase = "BeagleTermWeb"

// webAutostartName is the entry's name: BeagleTermWeb, or BeagleTermWeb-<instance> for a named instance.
// Mirrors WebAutostart.NameFor (src/BeagleTerm/App/RemoteAccess/WebAutostart.cs).
func webAutostartName(instance string) string {
	if name := normalizeInstance(instance); name != "default" {
		return webAutostartBase + "-" + name
	}
	return webAutostartBase
}

// autostartStore is where a log-in entry lives on this OS.
type autostartStore interface {
	// Get is the entry's command as stored (for status), and whether there is one.
	Get(name string) (string, bool, error)
	Set(name string, argv []string) error
	// Delete reports whether there was an entry to remove.
	Delete(name string) (bool, error)
	// Where names the entry for a person: the registry value or the file.
	Where(name string) string
}

// webAutostartArgv is what the entry runs. On Windows, `BeagleTerm.exe --serve <launch>` when the app is beside
// beaglectl and BEAGLE_WEB does not name the add-on elsewhere (see the file comment); otherwise the add-on itself.
func webAutostartArgv(goos, selfDir string, env func(string) string, target webTarget, launch []string, exists func(string) bool) []string {
	if goos == "windows" && env("BEAGLE_WEB") == "" {
		if gui := filepath.Join(selfDir, "BeagleTerm.exe"); exists(gui) {
			return append([]string{gui, "--serve"}, launch...)
		}
	}
	argv := append([]string{target.file}, target.args...)
	return append(argv, launch...)
}

// windowsCommandLine joins argv the way CommandLineToArgvW splits it back.
func windowsCommandLine(argv []string) string {
	parts := make([]string, len(argv))
	for i, a := range argv {
		parts[i] = windowsQuoteArg(a)
	}
	return strings.Join(parts, " ")
}

func windowsQuoteArg(s string) string {
	if s == "" {
		return `""`
	}
	if !strings.ContainsAny(s, " \t\"") {
		return s
	}
	var b strings.Builder
	b.WriteByte('"')
	slashes := 0
	for i := 0; i < len(s); i++ {
		c := s[i]
		switch c {
		case '\\':
			slashes++
		case '"':
			// The backslashes before a quote are doubled, and the quote itself escaped.
			b.WriteString(strings.Repeat(`\`, slashes+1))
			slashes = 0
		default:
			slashes = 0
		}
		b.WriteByte(c)
	}
	// Backslashes before the closing quote are doubled so it stays a closing quote.
	b.WriteString(strings.Repeat(`\`, slashes))
	b.WriteByte('"')
	return b.String()
}

// desktopExec is argv as a Desktop Entry Exec value: an argument with a reserved character is double-quoted,
// and inside the quotes ", `, $ and \ are backslash-escaped — then the string-value escape doubles every
// backslash (the spec's "\\\\" for one literal backslash). % is a field code, so a literal one is %%.
func desktopExec(argv []string) string {
	parts := make([]string, len(argv))
	for i, a := range argv {
		a = strings.ReplaceAll(a, "%", "%%")
		if a != "" && !strings.ContainsAny(a, " \t\n\"'\\><~|&;$*?#()`") {
			parts[i] = a
			continue
		}
		var b strings.Builder
		b.WriteByte('"')
		for _, r := range a {
			switch r {
			case '"', '`', '$':
				b.WriteString(`\\`)
			case '\\':
				b.WriteString(`\\\`)
			}
			b.WriteRune(r)
		}
		b.WriteByte('"')
		parts[i] = b.String()
	}
	return strings.Join(parts, " ")
}

func xmlEscape(s string) string {
	return strings.NewReplacer("&", "&amp;", "<", "&lt;", ">", "&gt;", `"`, "&quot;", "'", "&apos;").Replace(s)
}

// fileAutostartStore keeps entries as files: XDG autostart .desktop files, or macOS LaunchAgent plists.
type fileAutostartStore struct {
	dir  string
	goos string
}

func newFileAutostartStore(goos, home, xdgConfigHome string) fileAutostartStore {
	if goos == "darwin" {
		return fileAutostartStore{dir: filepath.Join(home, "Library", "LaunchAgents"), goos: goos}
	}
	if xdgConfigHome == "" {
		xdgConfigHome = filepath.Join(home, ".config")
	}
	return fileAutostartStore{dir: filepath.Join(xdgConfigHome, "autostart"), goos: goos}
}

func (s fileAutostartStore) path(name string) string {
	if s.goos == "darwin" {
		return filepath.Join(s.dir, "com.beagleterm."+strings.ToLower(name)+".plist")
	}
	return filepath.Join(s.dir, name+".desktop")
}

func (s fileAutostartStore) Where(name string) string { return s.path(name) }

func (s fileAutostartStore) render(name string, argv []string) string {
	if s.goos == "darwin" {
		var b strings.Builder
		b.WriteString(`<?xml version="1.0" encoding="UTF-8"?>` + "\n")
		b.WriteString(`<!DOCTYPE plist PUBLIC "-//Apple//DTD PLIST 1.0//EN" "http://www.apple.com/DTDs/PropertyList-1.0.dtd">` + "\n")
		b.WriteString("<plist version=\"1.0\">\n<dict>\n")
		b.WriteString("\t<key>Label</key>\n\t<string>com.beagleterm." + xmlEscape(strings.ToLower(name)) + "</string>\n")
		b.WriteString("\t<key>ProgramArguments</key>\n\t<array>\n")
		for _, a := range argv {
			b.WriteString("\t\t<string>" + xmlEscape(a) + "</string>\n")
		}
		b.WriteString("\t</array>\n\t<key>RunAtLoad</key>\n\t<true/>\n</dict>\n</plist>\n")
		return b.String()
	}
	return "[Desktop Entry]\n" +
		"Type=Application\n" +
		"Name=BeagleTerm web host\n" +
		"Comment=Relays your paired devices to BeagleTerm (beaglectl web start --at-login; remove with beaglectl web autostart off)\n" +
		"Exec=" + desktopExec(argv) + "\n" +
		"NoDisplay=true\n" +
		"X-GNOME-Autostart-enabled=true\n"
}

var (
	desktopExecLine = regexp.MustCompile(`(?m)^Exec=(.*)$`)
	plistString     = regexp.MustCompile(`<string>([^<]*)</string>`)
)

func (s fileAutostartStore) Get(name string) (string, bool, error) {
	data, err := os.ReadFile(s.path(name))
	if os.IsNotExist(err) {
		return "", false, nil
	}
	if err != nil {
		return "", false, err
	}
	if s.goos == "darwin" {
		body := string(data)
		if i := strings.Index(body, "<key>ProgramArguments</key>"); i >= 0 {
			var args []string
			for _, m := range plistString.FindAllStringSubmatch(body[i:], -1) {
				args = append(args, m[1])
			}
			return strings.Join(args, " "), true, nil
		}
		return "", true, nil
	}
	if m := desktopExecLine.FindStringSubmatch(string(data)); m != nil {
		return m[1], true, nil
	}
	return "", true, nil
}

func (s fileAutostartStore) Set(name string, argv []string) error {
	if err := os.MkdirAll(s.dir, 0o755); err != nil {
		return err
	}
	// Written whole and renamed into place, so a reader (the session manager at log-in) never sees half.
	path := s.path(name)
	tmp := path + ".tmp"
	if err := os.WriteFile(tmp, []byte(s.render(name, argv)), 0o644); err != nil {
		return err
	}
	if err := os.Rename(tmp, path); err != nil {
		_ = os.Remove(tmp)
		return err
	}
	return nil
}

func (s fileAutostartStore) Delete(name string) (bool, error) {
	err := os.Remove(s.path(name))
	if os.IsNotExist(err) {
		return false, nil
	}
	return err == nil, err
}

// registerWebAutostart writes this instance's log-in entry for the add-on with the given arguments.
func registerWebAutostart(target webTarget, selfDir string, launch []string) {
	store := defaultAutostartStore()
	name := webAutostartName(os.Getenv("BEAGLETERM_INSTANCE"))
	argv := webAutostartArgv(runtime.GOOS, selfDir, os.Getenv, target, launch, fileExists)
	if err := store.Set(name, argv); err != nil {
		fatal("could not register the web host to start at log-in (" + store.Where(name) + "): " + err.Error())
	}
	fmt.Printf("starts at log-in  %s\n", store.Where(name))
}

func cmdWebAutostart(args []string) {
	store := defaultAutostartStore()
	name := webAutostartName(os.Getenv("BEAGLETERM_INSTANCE"))
	sub := "status"
	if len(args) > 0 {
		sub = args[0]
	}
	switch sub {
	case "off":
		removed, err := store.Delete(name)
		if err != nil {
			fatal("could not remove " + store.Where(name) + ": " + err.Error())
		}
		if removed {
			fmt.Printf("removed  %s\n", store.Where(name))
		} else {
			fmt.Println("no log-in entry")
		}
	case "status":
		command, ok, err := store.Get(name)
		if err != nil {
			fatal("could not read " + store.Where(name) + ": " + err.Error())
		}
		if len(args) > 1 && args[1] == "--json" {
			out := map[string]any{"enabled": ok, "where": store.Where(name)}
			if ok {
				out["command"] = command
			}
			outputJSON(out, false)
			return
		}
		if ok {
			fmt.Printf("on  %s\n    %s\n", store.Where(name), command)
		} else {
			fmt.Println("off  (beaglectl web start --at-login ... turns it on)")
		}
	case "on":
		fatal("use beaglectl web start --at-login [--port N] [--allow-host <name:port>]...: it records the arguments the add-on was started with")
	default:
		fatal(webUsage)
	}
}
