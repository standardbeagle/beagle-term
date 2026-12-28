package main

import (
	"os"
	"path/filepath"
	"strconv"
	"strings"
)

// treeActivity tells whether the processes below one did anything between two looks: used CPU, read or wrote, started or
// ended. It is the fact behind "this lease looks stuck" (docs/features/fleet-leases.md); what it means is the daemon's.
// Without /proc (Windows, macOS) nothing can be told.
type treeActivity struct {
	root string
	pid  int
	last map[int]treeSample
}

type treeSample struct{ ticks, chars uint64 }

// A process that only waits still wakes now and then; below these a look saw nothing worth calling work.
const (
	treeIdleTicks = 5    // 50 ms of CPU at the usual 100 ticks a second
	treeIdleChars = 1024 // bytes read and written, terminals and sockets included
)

func (t *treeActivity) worked() (active, known bool) {
	stats := readAllStats(t.root)
	if len(stats) == 0 {
		return false, false
	}
	now := map[int]treeSample{}
	for _, pid := range descendants(stats, t.pid) {
		if pid != t.pid {
			now[pid] = treeSample{stats[pid].Ticks, readIoChars(t.root, pid)}
		}
	}
	before := t.last
	t.last = now
	if before == nil || len(before) != len(now) {
		return true, true
	}
	var ticks, chars uint64
	for pid, s := range now {
		b, ok := before[pid]
		if !ok || s.ticks < b.ticks || s.chars < b.chars {
			return true, true // another process under the same count, or the same pid reused
		}
		ticks += s.ticks - b.ticks
		chars += s.chars - b.chars
	}
	return ticks >= treeIdleTicks || chars >= treeIdleChars, true
}

// readIoChars is what a process has read and written since it started; 0 when it may not be read.
func readIoChars(root string, pid int) uint64 {
	b, err := os.ReadFile(filepath.Join(root, strconv.Itoa(pid), "io"))
	if err != nil {
		return 0
	}
	var sum uint64
	for _, line := range strings.Split(string(b), "\n") {
		name, value, ok := strings.Cut(line, ":")
		if ok && (name == "rchar" || name == "wchar") {
			n, _ := strconv.ParseUint(strings.TrimSpace(value), 10, 64)
			sum += n
		}
	}
	return sum
}
