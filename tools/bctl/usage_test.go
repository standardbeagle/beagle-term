package main

import (
	"strings"
	"testing"
)

// A verb without a help text of its own answers --help with its lines of `bctl help`, and does nothing else.
func TestUsageOfVerbsWithoutTheirOwnHelp(t *testing.T) {
	n := 0
	for _, c := range commands {
		if !c.inUsage {
			continue
		}
		n++
		got := usageOf(c.name)
		if !strings.HasPrefix(got, "  bctl "+c.name+" ") {
			t.Errorf("bctl %s --help prints %q", c.name, got)
		}
		for _, line := range strings.Split(strings.TrimSpace(got), "\n") {
			if strings.HasPrefix(line, "  bctl ") && !strings.HasPrefix(line, "  bctl "+c.name+" ") {
				t.Errorf("bctl %s --help also prints %q", c.name, line)
			}
		}
	}
	if n == 0 {
		t.Fatal("no verb takes its help from the usage text")
	}
	if op := usageOf("op"); !strings.Contains(op, "its exit code") || !strings.Contains(op, "bctl op cancel") {
		t.Errorf("op --help misses its continuation lines or its last command:\n%s", op)
	}
}
