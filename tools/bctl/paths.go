package main

// The Go mirror of BeagleTerm.Core's PathSettings and SocketPathBuilder: where BeagleTerm keeps
// things, and the address of its session server. The C# is the source of the rules; this copy
// exists because bctl is a separate Go binary that must find the same daemon. Both are held
// to tests/fixtures/paths-vectors.json (paths_test.go here, PathSettingsTests there), so a change
// to one that the other lacks goes red. Change both, and the vectors, together.

import (
	"context"
	"crypto/sha256"
	"encoding/hex"
	"fmt"
	"os"
	"os/exec"
	"os/user"
	"path/filepath"
	"regexp"
	"runtime"
	"slices"
	"strconv"
	"strings"
	"time"
)

const (
	pathsFileVariable  = "BEAGLE_PATHS_FILE"
	pathsFileName      = "paths.conf"
	maxSocketPathBytes = 100
	pathOff            = "off"
)

type pathSettingInfo struct {
	Key, Variable, Description string
	Exact                      bool // the variable names the exact location even for a named instance
}

var pathSettingInfos = []pathSettingInfo{
	{"runtime", "BEAGLE_RUNTIME_DIR", "sockets, pid files and keys (keep it short: a socket path is limited to 100 bytes)", false},
	{"data", "BEAGLE_DATA_DIR", "sessions database and per-instance data", false},
	{"state", "BEAGLE_STATE_DIR", "control socket discovery file", false},
	{"logs", "BEAGLE_LOG_DIR", "window debug logs and the session server's log", false},
	{"crash", "BEAGLE_CRASH_DIR", "crash reports", false},
	{"transcripts", "BEAGLE_TRANSCRIPT_DIR", "session transcripts kept across restarts (\"off\" disables them)", true},
	{"history", "BEAGLE_HISTORY_FILE", "command history file", true},
	{"plugins", "BEAGLE_PLUGINS_DIR", "plugins and plugins.kdl", false},
	{"screens", "BEAGLE_SCREENS_DIR", "encrypted last lines of each terminal, in a screens folder", false},
}

type configuredPath struct{ Value, Source string }

type pathSettings struct {
	File     string
	values   map[string]configuredPath
	Problems []string
}

func (s pathSettings) get(key string) (configuredPath, bool) {
	v, ok := s.values[key]
	return v, ok
}

func homeDir() string {
	if h, err := os.UserHomeDir(); err == nil && h != "" {
		return h
	}
	if runtime.GOOS == "windows" {
		return os.Getenv("USERPROFILE")
	}
	return os.Getenv("HOME")
}

// currentPathSettings reads this process's environment and settings file.
func currentPathSettings() pathSettings {
	home := homeDir()
	file := os.Getenv(pathsFileVariable)
	if strings.TrimSpace(file) == "" {
		file = filepath.Join(home, ".config", "beagleterm", pathsFileName)
	}
	var text *string
	if data, err := os.ReadFile(file); err == nil {
		s := string(data)
		text = &s
	}
	return resolvePathSettings(os.Getenv, file, text, home)
}

// resolvePathSettings is PathSettings.Resolve: the file's lines, then non-blank variables over them.
func resolvePathSettings(env func(string) string, file string, text *string, home string) pathSettings {
	s := pathSettings{File: file, values: map[string]configuredPath{}}
	if text != nil {
		for i, raw := range strings.Split(strings.ReplaceAll(*text, "\r\n", "\n"), "\n") {
			line := strings.TrimSpace(raw)
			if line == "" || line[0] == '#' {
				continue
			}
			where := fmt.Sprintf("%s:%d", file, i+1)
			eq := strings.IndexByte(line, '=')
			if eq < 0 {
				s.Problems = append(s.Problems, where+": expected key = value")
				continue
			}
			key := strings.TrimSpace(line[:eq])
			info, ok := pathSettingFor(key)
			if !ok {
				s.Problems = append(s.Problems, fmt.Sprintf("%s: unknown key '%s'", where, key))
				continue
			}
			value, problem := normalizePathValue(line[eq+1:], home, info.Key)
			if problem != "" {
				s.Problems = append(s.Problems, where+": "+problem)
				continue
			}
			if value == "" {
				delete(s.values, info.Key)
			} else {
				s.values[info.Key] = configuredPath{value, where}
			}
		}
	}
	for _, info := range pathSettingInfos {
		raw := env(info.Variable)
		if strings.TrimSpace(raw) == "" {
			continue
		}
		value, problem := normalizePathValue(raw, home, info.Key)
		if problem != "" {
			s.Problems = append(s.Problems, info.Variable+": "+problem)
			continue
		}
		if value != "" {
			s.values[info.Key] = configuredPath{value, info.Variable}
		}
	}
	return s
}

func pathSettingFor(key string) (pathSettingInfo, bool) {
	for _, info := range pathSettingInfos {
		if info.Key == key {
			return info, true
		}
	}
	return pathSettingInfo{}, false
}

// normalizePathValue trims, unquotes and expands ~. "" means unset; a relative path is a problem.
func normalizePathValue(raw, home, key string) (string, string) {
	v := strings.TrimSpace(raw)
	if len(v) >= 2 && v[0] == '"' && v[len(v)-1] == '"' {
		v = strings.TrimSpace(v[1 : len(v)-1])
	}
	if v == "" {
		return "", ""
	}
	if key == "transcripts" && strings.EqualFold(v, pathOff) {
		return pathOff, ""
	}
	if v == "~" {
		v = home
	} else if strings.HasPrefix(v, "~/") || strings.HasPrefix(v, `~\`) {
		v = strings.TrimRight(home, `/\`) + v[1:]
	}
	if !isRooted(v) {
		return "", fmt.Sprintf("'%s' is not an absolute path", v)
	}
	return v, ""
}

// isRooted is .NET's Path.IsPathRooted on both platforms' spellings, so the vectors answer the same
// on Windows: a leading separator, or a drive letter.
func isRooted(p string) bool {
	if strings.HasPrefix(p, "/") || strings.HasPrefix(p, `\`) {
		return true
	}
	if runtime.GOOS == "windows" && len(p) >= 2 && p[1] == ':' {
		c := p[0] | 0x20
		return c >= 'a' && c <= 'z'
	}
	return false
}

// ---- sockets (SocketPathBuilder) ----

type socketInputs struct {
	RuntimeRoot, XdgRuntimeDir, TempDir, UserTag, Instance string // XdgRuntimeDir only when it exists
}

func currentSocketInputs(s pathSettings) socketInputs {
	in := socketInputs{TempDir: os.TempDir(), UserTag: userTag(), Instance: os.Getenv("BEAGLETERM_INSTANCE")}
	if rt, ok := s.get("runtime"); ok {
		in.RuntimeRoot = rt.Value
	}
	if xdg := os.Getenv("XDG_RUNTIME_DIR"); xdg != "" {
		if st, err := os.Stat(xdg); err == nil && st.IsDir() {
			in.XdgRuntimeDir = xdg
		}
	}
	return in
}

// userTag is the daemon's SocketPathBuilder.UserTag: what id -un prints.
func userTag() string {
	if runtime.GOOS == "windows" {
		account := ""
		if u, err := user.Current(); err == nil {
			account = u.Username
		}
		return userTagFrom(os.Getenv, account, -1)
	}
	uid := os.Geteuid()
	return userTagFrom(os.Getenv, unixAccount(uid), uid)
}

// unixAccount is the account's name, or "" when the uid has none. A release build has no cgo, and Go's
// own lookup then reads /etc/passwd only, and user.Current falls back to $USER: a directory account
// (LDAP, SSSD) is in neither, so id, which asks the system as the daemon does, is asked last.
func unixAccount(uid int) string {
	if u, err := user.LookupId(strconv.Itoa(uid)); err == nil && u.Username != "" {
		return u.Username
	}
	ctx, cancel := context.WithTimeout(context.Background(), 2*time.Second)
	defer cancel()
	out, err := exec.CommandContext(ctx, "id", "-un").Output()
	if err != nil {
		return "" // no such account: id prints the number and fails
	}
	return strings.TrimSpace(string(out))
}

// userTagFrom is the user part of a fallback socket directory. On Unix (unixUID >= 0) the account's name
// whole, else the uid's number, as the host prologue's id -un prints it; on Windows the name without its
// DOMAIN\, else USERNAME. An exported UID used to come first, and then the daemon and the prologue named
// different directories. Held to tests/fixtures/paths-vectors.json ("userTags").
func userTagFrom(getenv func(string) string, account string, unixUID int) string {
	if unixUID >= 0 {
		if account == "" {
			return strconv.Itoa(unixUID)
		}
		return account
	}
	if account == "" {
		account = getenv("USERNAME")
	}
	return account[strings.LastIndex(account, `\`)+1:]
}

var plainName = regexp.MustCompile(`^[A-Za-z0-9._-]{1,64}$`)

// legacyUIDDirs is SocketPathBuilder.LegacyUidDirectories: where a daemon of a build that named its
// directory after an exported UID may still be serving. Only looked in, after this build's own.
func legacyUIDDirs(in socketInputs, exportedUID string) []string {
	if !plainName.MatchString(exportedUID) || strings.Trim(exportedUID, ".") == "" {
		return nil
	}
	own := socketCandidateDirs(in)
	in.UserTag = exportedUID
	var dirs []string
	for _, d := range socketCandidateDirs(in) {
		if !slices.Contains(own, d) {
			dirs = append(dirs, d)
		}
	}
	return dirs
}

func shortDigest(v string) string {
	sum := sha256.Sum256([]byte(v))
	return hex.EncodeToString(sum[:8])
}

func instanceSuffix(instance string) string {
	if name := normalizeInstance(instance); name != "default" {
		return "-" + name
	}
	return ""
}

func compactInstanceSuffix(instance string) string {
	if name := normalizeInstance(instance); name != "default" {
		return "-" + shortDigest(name)[:8]
	}
	return ""
}

func socketBaseDir(in socketInputs, compact bool) string {
	suffix := instanceSuffix(in.Instance)
	if compact {
		suffix = compactInstanceSuffix(in.Instance)
	}
	if in.RuntimeRoot != "" {
		if suffix == "" {
			return in.RuntimeRoot
		}
		return filepath.Join(in.RuntimeRoot, suffix[1:])
	}
	if in.XdgRuntimeDir != "" {
		return filepath.Join(in.XdgRuntimeDir, "beagle-term"+suffix)
	}
	return filepath.Join(in.TempDir, "beagle-term-"+in.UserTag+suffix)
}

// socketCandidateDirs is SocketPathBuilder.CandidateDirectories, in the order Build tries them.
func socketCandidateDirs(in socketInputs) []string {
	dirs := []string{socketBaseDir(in, false)}
	if instanceSuffix(in.Instance) != "" {
		dirs = append(dirs, socketBaseDir(in, true))
	}
	if in.RuntimeRoot == "" {
		parent := in.XdgRuntimeDir
		if parent == "" {
			parent = in.TempDir
		}
		dirs = append(dirs, filepath.Join(parent, "bt-"+shortDigest(in.UserTag + instanceSuffix(in.Instance))[:8]))
	}
	return dirs
}

// buildSocketPath is SocketPathBuilder.Build.
func buildSocketPath(name string, in socketInputs) (string, error) {
	natural := filepath.Join(socketBaseDir(in, false), name+".sock")
	if len(natural) <= maxSocketPathBytes {
		return natural, nil
	}
	for _, dir := range socketCandidateDirs(in) {
		if p := filepath.Join(dir, shortDigest(name)+".sock"); len(p) <= maxSocketPathBytes {
			return p, nil
		}
	}
	return "", fmt.Errorf("socket directory '%s' is too long to hold a Unix domain socket path (limit %d bytes); set BEAGLE_RUNTIME_DIR or 'runtime' in %s to a short directory",
		socketBaseDir(in, false), maxSocketPathBytes, pathsFileName)
}

// stateDir is BeagleTermPaths.StateDirectoryFor: where this instance's control.json lives.
func stateDir(s pathSettings) string {
	return instanceDirectory(stateRoot(s, os.Getenv("XDG_STATE_HOME"), homeDir()), os.Getenv("BEAGLETERM_INSTANCE"))
}

// stateRoot is BeagleTermPaths.StateRoot: the state directory before the instance is applied.
func stateRoot(s pathSettings, xdgStateHome, home string) string {
	if v, ok := s.get("state"); ok {
		return v.Value
	}
	if xdgStateHome == "" {
		xdgStateHome = filepath.Join(home, ".local", "state")
	}
	return filepath.Join(xdgStateHome, "beagle-term")
}

// instanceDirectory is BeagleTermPaths.InstanceDirectory: root for the default instance,
// root/instances/<name> for a named one. Held to the shared vectors ("instances").
func instanceDirectory(root, instance string) string {
	if name := normalizeInstance(instance); name != "default" {
		return filepath.Join(root, "instances", name)
	}
	return root
}

// serverDirNameFor is BeagleTermPaths.ServerDirNameFor: the daemon's directory under a host's home
// (install directory, version markers, server.log). Held to the shared vectors ("instances").
func serverDirNameFor(instance string) string {
	if name := normalizeInstance(instance); name != "default" {
		return ".beagle-term-" + name
	}
	return ".beagle-term"
}

// cmdPaths prints bctl's view of the locations: what it will look for, and why.
func cmdPaths(args []string) {
	s := currentPathSettings()
	in := currentSocketInputs(s)
	src := func(key string) string {
		if v, ok := s.get(key); ok {
			return v.Source
		}
		return "default"
	}
	fileState := "absent"
	if _, err := os.Stat(s.File); err == nil {
		fileState = "present"
	}
	fmt.Printf("%-14s %s  [%s]\n", "settings file", s.File, fileState)
	fmt.Printf("%-14s %s\n", "instance", normalizeInstance(in.Instance))
	if sock, err := buildSocketPath("session-server", in); err == nil {
		fmt.Printf("%-14s %s  [%s]\n", "runtime", filepath.Dir(sock), src("runtime"))
	} else {
		fmt.Printf("%-14s %v\n", "runtime", err)
	}
	fmt.Printf("%-14s %s  [%s]\n", "state", stateDir(s), src("state"))
	for _, p := range s.Problems {
		fmt.Printf("%-14s %s\n", "ignored", p)
	}
	if ep, err := DiscoverDaemon(); err == nil {
		fmt.Printf("%-14s %s\n", "daemon", ep.SocketPath)
	} else {
		fmt.Printf("%-14s %v\n", "daemon", err)
	}
	fmt.Println()
	fmt.Println("Settings (environment variable, or key in the settings file):")
	for _, info := range pathSettingInfos {
		fmt.Printf("  %-22s %-12s %s\n", info.Variable, info.Key, info.Description)
	}
}
