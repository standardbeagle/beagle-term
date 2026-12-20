package main

import (
	"encoding/json"
	"fmt"
	"net"
	"os"
	"os/exec"
	"path/filepath"
	"runtime"
	"strconv"
	"strings"
	"syscall"
	"time"
)

// bctl web start|stop|status: the headless web host add-on (beagle-web, src/BeagleTerm.Web) that
// relays the user's paired devices. It binds 127.0.0.1 only and publishes itself in the instance's state
// directory as web.json (BeagleTermPaths.WebInfoPathFor) beside its lock, web.lock; both paths follow the
// instance exactly as the C# rule does.

const webDefaultPort = 5290

type webInfo struct {
	Pid       int    `json:"pid"`
	Port      int    `json:"port"`
	URL       string `json:"url"`
	StartedAt string `json:"startedAt"`
}

func webInfoPath(s pathSettings) string { return filepath.Join(stateDir(s), "web.json") }

// readWebInfo is the published info, or nil when there is none (or it is not ours to read).
func readWebInfo(path string) *webInfo {
	data, err := os.ReadFile(path)
	if err != nil {
		return nil
	}
	var info webInfo
	if json.Unmarshal(data, &info) != nil || info.Pid <= 0 || info.Port <= 0 || info.Port > 65535 {
		return nil
	}
	return &info
}

// webAnswers: something accepts connections on the loopback port the info names.
func webAnswers(port int) bool {
	c, err := net.DialTimeout("tcp", net.JoinHostPort("127.0.0.1", strconv.Itoa(port)), 2*time.Second)
	if err != nil {
		return false
	}
	c.Close()
	return true
}

func pidAlive(pid int) bool {
	p, err := os.FindProcess(pid)
	if err != nil {
		return false
	}
	if runtime.GOOS == "windows" {
		// FindProcess opens a handle on Windows, so finding it is the answer.
		p.Release()
		return true
	}
	return p.Signal(syscall.Signal(0)) == nil
}

// webState: "running" (live pid AND its port answers), "stale" (a file nothing is behind) or "stopped".
func webState(info *webInfo) string {
	switch {
	case info == nil:
		return "stopped"
	case pidAlive(info.Pid) && webAnswers(info.Port):
		return "running"
	default:
		return "stale"
	}
}

// The web host is an optional add-on (beagle-web, src/BeagleTerm.Web): its own executable, because it alone
// needs the ASP.NET Core runtime. Packages put it beside bctl; BEAGLE_WEB names it elsewhere.
const webAddonMissing = "the web host add-on (beagle-web) is not installed beside bctl; it is optional, and the desktop app does not need it (set BEAGLE_WEB to its path if it lives elsewhere)"

// webTarget is how to start the add-on: an apphost, or `dotnet beagle-web.dll`.
type webTarget struct {
	file string
	args []string
}

// locateWeb finds the add-on: BEAGLE_WEB, else beside bctl (apphost, then the dll through dotnet).
func locateWeb(env func(string) string, selfDir, goos string, exists func(string) bool) (webTarget, bool) {
	if p := env("BEAGLE_WEB"); p != "" {
		if strings.HasSuffix(strings.ToLower(p), ".dll") {
			return webTarget{"dotnet", []string{p}}, exists(p)
		}
		return webTarget{p, nil}, exists(p)
	}
	apphost := "beagle-web"
	if goos == "windows" {
		apphost += ".exe"
	}
	if p := filepath.Join(selfDir, apphost); exists(p) {
		return webTarget{p, nil}, true
	}
	if p := filepath.Join(selfDir, "beagle-web.dll"); exists(p) {
		return webTarget{"dotnet", []string{p}}, true
	}
	return webTarget{}, false
}

func fileExists(p string) bool {
	st, err := os.Stat(p)
	return err == nil && !st.IsDir()
}

// explainWebExit is a plain reason for an add-on that exited at start (WebHostLauncher.Explain's twin).
// 0x80008096 is the .NET host's FrameworkMissingFailure; Unix keeps its low byte, 0x96.
func explainWebExit(code int) string {
	switch {
	case code == 2:
		return "a web host is already running for this instance (bctl web status)"
	case code == 0x96 || uint32(code) == 0x80008096:
		return "the web host add-on needs the ASP.NET Core runtime (Microsoft.AspNetCore.App 10), which is not installed; install it to use remote access (the desktop app does not need it)"
	case code == 1:
		return "the web host could not start (a bad --allow-host, or the port is taken)"
	default:
		return fmt.Sprintf("the web host exited at start with code %d", code)
	}
}

// parseWebStartArgs: [--port N] [--allow-host name[:port]]... — validated by the app too, which refuses a bad name.
func parseWebStartArgs(args []string) (port int, hosts []string, err error) {
	port = webDefaultPort
	for i := 0; i < len(args); i++ {
		switch args[i] {
		case "--port":
			if i+1 >= len(args) {
				return 0, nil, fmt.Errorf("--port needs a number")
			}
			i++
			n, e := strconv.Atoi(args[i])
			if e != nil || n <= 0 || n > 65535 {
				return 0, nil, fmt.Errorf("--port %q is not a port", args[i])
			}
			port = n
		case "--allow-host":
			if i+1 >= len(args) {
				return 0, nil, fmt.Errorf("--allow-host needs a name, as the browser sends it (box.tailnet.ts.net:8443)")
			}
			i++
			hosts = append(hosts, args[i])
		default:
			return 0, nil, fmt.Errorf("unknown argument %q", args[i])
		}
	}
	return port, hosts, nil
}

// webStartCommandArgs is the add-on's command line. The instance is said on it (--instance) rather than only
// inherited, so the command line alone starts the same host again: an install that stops the add-on restarts it
// from its recorded command line, and a log-in entry has no environment to carry.
func webStartCommandArgs(port int, hosts []string, instance string) []string {
	out := []string{"--port", strconv.Itoa(port)}
	for _, h := range hosts {
		out = append(out, "--allow-host", h)
	}
	if name := normalizeInstance(instance); name != "default" {
		out = append(out, "--instance", name)
	}
	return out
}

// takeFlag removes every occurrence of flag from args and says whether there was one.
func takeFlag(args []string, flag string) (bool, []string) {
	found := false
	rest := make([]string, 0, len(args))
	for _, a := range args {
		if a == flag {
			found = true
			continue
		}
		rest = append(rest, a)
	}
	return found, rest
}

// webExitEventName is the named event a web host listens on to stop (Windows has no SIGTERM), as seen from a
// process in session self. Mirrors WebHostExitEvent (src/BeagleTerm/App/RemoteAccess) and
// scripts/windows-appdir-processes.ps1: change the three together.
func webExitEventName(pid, targetSession, selfSession int) string {
	if targetSession == selfSession {
		return fmt.Sprintf(`Local\beagle-web.%d.Exit`, pid)
	}
	return fmt.Sprintf(`Session\%d\beagle-web.%d.Exit`, targetSession, pid)
}

const webUsage = "usage: bctl web start [--port N] [--allow-host <name:port>]... [--at-login] | stop | status [--json] | autostart off|status [--json]"

func cmdWeb(args []string) {
	if len(args) == 0 {
		fatal(webUsage)
	}
	path := webInfoPath(currentPathSettings())
	switch args[0] {
	case "status":
		info := readWebInfo(path)
		state := webState(info)
		if len(args) > 1 && args[1] == "--json" {
			out := map[string]any{"state": state}
			if info != nil {
				out["pid"], out["port"], out["url"] = info.Pid, info.Port, info.URL
			}
			outputJSON(out, false)
			return
		}
		switch state {
		case "running":
			fmt.Printf("running  pid %d  %s\n", info.Pid, info.URL)
		case "stale":
			fmt.Printf("stopped  (a web host left %s; pid %d is gone or not serving)\n", path, info.Pid)
		default:
			fmt.Println("stopped")
		}
	case "start":
		atLogin, rest := takeFlag(args[1:], "--at-login")
		port, hosts, err := parseWebStartArgs(rest)
		if err != nil {
			fatal(err.Error())
		}
		self, _ := os.Executable()
		selfDir := filepath.Dir(self)
		target, ok := locateWeb(os.Getenv, selfDir, runtime.GOOS, fileExists)
		if !ok {
			fatal(webAddonMissing)
		}
		launch := webStartCommandArgs(port, hosts, os.Getenv("BEAGLETERM_INSTANCE"))
		if info := readWebInfo(path); webState(info) == "running" {
			fmt.Printf("already running  pid %d  %s\n", info.Pid, info.URL)
		} else {
			startWeb(path, target, launch)
		}
		if atLogin {
			// Registered after the start, so the entry holds arguments the add-on has just accepted.
			registerWebAutostart(target, selfDir, launch)
		}
	case "stop":
		info := readWebInfo(path)
		switch webState(info) {
		case "stopped":
			fmt.Println("not running")
			return
		case "stale":
			// Nothing is behind it: the OS released the lock when that process ended. Never kill a pid we
			// cannot show is the web host. The file goes, because the window starts a host whose web.json
			// was left behind again (WebHostRestart), and this one is to stay stopped.
			forgetWebInfo(path, info.Pid)
			fmt.Printf("not running (removed stale %s)\n", filepath.Base(path))
			return
		}
		stopWeb(info)
		forgetWebInfo(path, info.Pid)
	case "autostart":
		cmdWebAutostart(args[1:])
	default:
		fatal(fmt.Sprintf("unknown web command %q (start, stop, status, autostart)", strings.TrimSpace(args[0])))
	}
}

// startWeb starts the add-on detached and waits until it publishes web.json and serves.
func startWeb(path string, target webTarget, launch []string) {
	cmd := exec.Command(target.file, append(append([]string{}, target.args...), launch...)...)
	cmd.SysProcAttr = webDetachAttr()
	if err := cmd.Start(); err != nil {
		fatal("could not start the web host add-on (" + target.file + "): " + err.Error())
	}
	pid := cmd.Process.Pid
	exited := make(chan int, 1)
	go func() {
		_ = cmd.Wait()
		exited <- cmd.ProcessState.ExitCode()
	}()
	deadline := time.Now().Add(20 * time.Second)
	for time.Now().Before(deadline) {
		// `dotnet beagle-web.dll` is the add-on's own pid on every OS (dotnet execs in place).
		if info := readWebInfo(path); info != nil && info.Pid == pid && webAnswers(info.Port) {
			fmt.Printf("running  pid %d  %s\n", info.Pid, info.URL)
			return
		}
		select {
		case code := <-exited:
			fatal(explainWebExit(code))
		case <-time.After(200 * time.Millisecond):
		}
	}
	fatal(fmt.Sprintf("the web host (pid %d) did not start serving within 20s", pid))
}

// forgetWebInfo removes web.json when it still names pid: a host that was killed could not remove its own.
func forgetWebInfo(path string, pid int) {
	if info := readWebInfo(path); info != nil && info.Pid == pid {
		_ = os.Remove(path)
	}
}

// stopWeb asks the host to stop through its own stop (SIGTERM; on Windows its exit event), so it releases its
// lock, removes web.json and closes the device sockets, and kills it only when it has not gone within 10s.
func stopWeb(info *webInfo) {
	p, err := os.FindProcess(info.Pid)
	if err != nil {
		fatal(err.Error())
	}
	asked := requestWebStop(info.Pid)
	if asked {
		deadline := time.Now().Add(10 * time.Second)
		for time.Now().Before(deadline) {
			if !pidAlive(info.Pid) || !webAnswers(info.Port) {
				fmt.Printf("stopped  pid %d\n", info.Pid)
				return
			}
			time.Sleep(200 * time.Millisecond)
		}
	}
	if err := p.Kill(); err != nil && pidAlive(info.Pid) {
		fatal("could not stop pid " + strconv.Itoa(info.Pid) + ": " + err.Error())
	}
	if asked {
		fmt.Printf("stopped  pid %d (killed after 10s)\n", info.Pid)
	} else {
		// A build from before the exit event: nothing to ask, so the kill is the stop.
		fmt.Printf("stopped  pid %d (killed: it has no stop request to answer)\n", info.Pid)
	}
}
