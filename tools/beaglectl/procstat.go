package main

import (
	"bufio"
	"os"
	"path/filepath"
	"strconv"
	"strings"
)

// procstat: what /proc says about a process tree (Linux, which includes WSL). On any other host
// every reader returns nothing, and beaglectl top shows the daemon's view without resources.

const clockTicks = 100 // USER_HZ; 100 on every Linux ABI beaglectl ships for

type procStat struct {
	Pid   int
	PPid  int
	Ticks uint64 // utime + stime
	RSS   uint64 // bytes
}

// parseProcStat reads /proc/<pid>/stat. The command name is in parentheses and may itself contain
// spaces and parentheses, so fields are counted from the LAST ')'.
func parseProcStat(line string, pageSize int) (procStat, bool) {
	open := strings.IndexByte(line, '(')
	end := strings.LastIndexByte(line, ')')
	if open < 0 || end < open {
		return procStat{}, false
	}
	pid, err := strconv.Atoi(strings.TrimSpace(line[:open]))
	if err != nil {
		return procStat{}, false
	}
	f := strings.Fields(line[end+1:])
	// f[0] is state (field 3); ppid is field 4, utime 14, stime 15, rss 24.
	if len(f) < 22 {
		return procStat{}, false
	}
	ppid, _ := strconv.Atoi(f[1])
	ut, _ := strconv.ParseUint(f[11], 10, 64)
	st, _ := strconv.ParseUint(f[12], 10, 64)
	rss, _ := strconv.ParseUint(f[21], 10, 64)
	return procStat{Pid: pid, PPid: ppid, Ticks: ut + st, RSS: rss * uint64(pageSize)}, true
}

// readAllStats reads every process's stat; nil where there is no /proc.
func readAllStats(root string) map[int]procStat {
	entries, err := os.ReadDir(root)
	if err != nil {
		return nil
	}
	page := os.Getpagesize()
	out := make(map[int]procStat, len(entries))
	for _, e := range entries {
		if _, err := strconv.Atoi(e.Name()); err != nil {
			continue
		}
		b, err := os.ReadFile(filepath.Join(root, e.Name(), "stat"))
		if err != nil {
			continue
		}
		if s, ok := parseProcStat(string(b), page); ok {
			out[s.Pid] = s
		}
	}
	return out
}

// descendants returns pid and every process under it.
func descendants(stats map[int]procStat, pid int) []int {
	children := map[int][]int{}
	for _, s := range stats {
		children[s.PPid] = append(children[s.PPid], s.Pid)
	}
	var out []int
	seen := map[int]bool{}
	queue := []int{pid}
	for len(queue) > 0 && len(out) < 4096 {
		p := queue[0]
		queue = queue[1:]
		if seen[p] {
			continue
		}
		seen[p] = true
		if _, ok := stats[p]; ok {
			out = append(out, p)
		}
		queue = append(queue, children[p]...)
	}
	return out
}

// parseListeningInodes reads /proc/net/tcp{,6}: inode → local port, for sockets in LISTEN (0A).
func parseListeningInodes(text string, into map[uint64]int) {
	sc := bufio.NewScanner(strings.NewReader(text))
	first := true
	for sc.Scan() {
		if first {
			first = false
			continue
		}
		f := strings.Fields(sc.Text())
		if len(f) < 10 || f[3] != "0A" {
			continue
		}
		colon := strings.LastIndexByte(f[1], ':')
		if colon < 0 {
			continue
		}
		port, err := strconv.ParseUint(f[1][colon+1:], 16, 16)
		if err != nil {
			continue
		}
		inode, err := strconv.ParseUint(f[9], 10, 64)
		if err != nil || inode == 0 {
			continue
		}
		into[inode] = int(port)
	}
}

func listeningInodes(root string) map[uint64]int {
	out := map[uint64]int{}
	for _, n := range []string{"tcp", "tcp6"} {
		if b, err := os.ReadFile(filepath.Join(root, "net", n)); err == nil {
			parseListeningInodes(string(b), out)
		}
	}
	return out
}

// socketPorts returns the listening ports pid holds open.
func socketPorts(root string, pid int, listening map[uint64]int) []int {
	if len(listening) == 0 {
		return nil
	}
	dir := filepath.Join(root, strconv.Itoa(pid), "fd")
	entries, err := os.ReadDir(dir)
	if err != nil {
		return nil
	}
	var ports []int
	for _, e := range entries {
		link, err := os.Readlink(filepath.Join(dir, e.Name()))
		if err != nil {
			continue
		}
		inner, ok := strings.CutPrefix(link, "socket:[")
		if !ok {
			continue
		}
		inode, err := strconv.ParseUint(strings.TrimSuffix(inner, "]"), 10, 64)
		if err != nil {
			continue
		}
		if port, ok := listening[inode]; ok {
			ports = append(ports, port)
		}
	}
	return ports
}

func processCwd(root string, pid int) string {
	p, err := os.Readlink(filepath.Join(root, strconv.Itoa(pid), "cwd"))
	if err != nil {
		return ""
	}
	return p
}

// gitProject finds the working tree holding dir and its branch, reading .git directly (no git
// process per tick). A worktree's .git file points at its gitdir.
func gitProject(dir string) (top, branch string) {
	for d := dir; d != "" && d != string(filepath.Separator) && d != "."; d = filepath.Dir(d) {
		g := filepath.Join(d, ".git")
		st, err := os.Stat(g)
		if err != nil {
			continue
		}
		gitdir := g
		if !st.IsDir() {
			b, err := os.ReadFile(g)
			if err != nil {
				return d, ""
			}
			ref, ok := strings.CutPrefix(strings.TrimSpace(string(b)), "gitdir: ")
			if !ok {
				return d, ""
			}
			if !filepath.IsAbs(ref) {
				ref = filepath.Join(d, ref)
			}
			gitdir = ref
		}
		head, err := os.ReadFile(filepath.Join(gitdir, "HEAD"))
		if err != nil {
			return d, ""
		}
		h := strings.TrimSpace(string(head))
		if b, ok := strings.CutPrefix(h, "ref: refs/heads/"); ok {
			return d, b
		}
		if len(h) >= 7 {
			return d, h[:7]
		}
		return d, ""
	}
	return "", ""
}
