package main

import (
	"io"
	"os"
	"os/exec"
	"path/filepath"
	"regexp"
	"runtime"
	"strings"
)

// findReal is the next program of that name on PATH that is no agent shim: not this one, and not another BeagleTerm's, whose
// terminal this one may have been started from. Two that each found the other would start each other for ever.
func findReal(name, path, pathext string) string {
	for _, dir := range filepath.SplitList(path) {
		if dir == "" {
			continue
		}
		for _, file := range candidates(filepath.Join(dir, name), pathext) {
			if isProgram(file) && !isShim(file) {
				return file
			}
		}
	}
	return ""
}

// candidates are the files a name on PATH may mean: on Windows, each extension PATHEXT names, in its order.
func candidates(base, pathext string) []string {
	if runtime.GOOS != "windows" {
		return []string{base}
	}
	if pathext == "" {
		pathext = ".COM;.EXE;.BAT;.CMD"
	}
	var files []string
	for _, ext := range strings.Split(pathext, ";") {
		switch strings.ToLower(ext) {
		case ".com", ".exe", ".bat", ".cmd": // what can be started with arguments and streams of its own
			files = append(files, base+strings.ToLower(ext))
		}
	}
	return files
}

func isShim(file string) bool {
	if resolved, err := filepath.EvalSymlinks(file); err == nil {
		file = resolved
	}
	return strings.EqualFold(filepath.Base(filepath.Dir(filepath.Dir(file))), shimDirName)
}

func isFile(path string) bool {
	info, err := os.Stat(path)
	return err == nil && info.Mode().IsRegular()
}

func isProgram(path string) bool {
	info, err := os.Stat(path)
	return err == nil && info.Mode().IsRegular() && (runtime.GOOS == "windows" || info.Mode()&0o111 != 0)
}

// nodeCall is the line of the .cmd file npm and pnpm write for a command, which hands its arguments to a script:
//
//	... "%_prog%"  "%dp0%\node_modules\@openai\codex\bin\codex.js" %*
var nodeCall = regexp.MustCompile(`(?i)"(?:%dp0%|%~dp0)\\?([^"%]+\.[cm]?js)"\s+%\*`)

// nodeScript is the script such a .cmd file runs, or "".
func nodeScript(cmd string) string {
	switch strings.ToLower(filepath.Ext(cmd)) {
	case ".cmd", ".bat":
	default:
		return ""
	}
	f, err := os.Open(cmd)
	if err != nil {
		return ""
	}
	defer f.Close()
	text, err := io.ReadAll(io.LimitReader(f, 64*1024))
	if err != nil {
		return ""
	}
	m := nodeCall.FindSubmatch(text)
	if m == nil {
		return ""
	}
	script := filepath.Join(filepath.Dir(cmd), filepath.FromSlash(strings.ReplaceAll(string(m[1]), `\`, "/")))
	if !isFile(script) {
		return ""
	}
	return script
}

// throughNode runs such a .cmd file's script with node itself. cmd.exe would read the arguments a second time, and a prompt is
// full of what means something to it (quotes, %, &, |); PowerShell avoids that with the .ps1 beside it, which the shim hides.
func throughNode(real string, args []string) (string, []string) {
	script := nodeScript(real)
	if script == "" {
		return real, args
	}
	node := filepath.Join(filepath.Dir(real), "node.exe")
	if !isFile(node) {
		found, err := exec.LookPath("node")
		if err != nil {
			return real, args
		}
		node = found
	}
	return node, append([]string{script}, args...)
}
