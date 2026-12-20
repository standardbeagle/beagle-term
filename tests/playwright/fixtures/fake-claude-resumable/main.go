// A stand-in for Claude Code in tests/resumed-agent-answer.spec.ts: a program named `claude` that only does what the
// spec needs an agent to do, with the real bctl (beside it) and its own terminal's identity. It never reaches a model.
//
//	claude --session-id <uuid>   asks one question (title and choices from question.txt beside it), prints "asked",
//	                             and runs until the file `end` appears beside it
//	claude --resume <uuid>       reads its mail as a resumed agent does; a message that names an answer to read is
//	                             followed ("heard <choice>"), and then it looks again ("then nothing" or "then more")
package main

import (
	"fmt"
	"os"
	"os/exec"
	"path/filepath"
	"regexp"
	"runtime"
	"strings"
	"time"
)

var readWith = regexp.MustCompile("bctl notice wait ([A-Za-z0-9_-]+)")

func main() {
	exe, err := os.Executable()
	if err != nil {
		fail(err)
	}
	dir := filepath.Dir(exe)
	if len(os.Args) > 1 && os.Args[1] == "--resume" {
		resumed(dir)
	} else {
		ask(dir)
	}
}

func ask(dir string) {
	title, err := os.ReadFile(filepath.Join(dir, "question.txt"))
	if err != nil {
		fail(err)
	}
	// A summary makes it a notice of the agent's; a bare title and choices is a round of the program's own, which ends with it.
	// This program asks within milliseconds of its start, when the daemon may not have listed its terminal yet and
	// refuses the terminal's own token. Only that refusal is tried again, and how often is printed: no real agent is so
	// quick, and the refusal is the daemon's to end, not this spec's subject.
	refused := 0
	for {
		out, err := bctl(dir, "notice", "post", "--kind", "action", "--title", string(title), "--summary", string(title),
			"--option", "ship=Ship it", "--option", "hold=Hold it")
		if err == nil {
			break
		}
		if refused++; refused > 50 || !strings.Contains(out, "not a BeagleTerm terminal") {
			fail(fmt.Errorf("%v (refused %d times): %s", err, refused, out))
		}
		time.Sleep(100 * time.Millisecond)
	}
	fmt.Printf("asked (refused %d times first)\n", refused)
	for {
		if _, err := os.Stat(filepath.Join(dir, "end")); err == nil {
			return
		}
		time.Sleep(100 * time.Millisecond)
	}
}

func resumed(dir string) {
	fmt.Println("resumed")
	var id string
	for id == "" {
		mail, _ := bctl(dir, "msg", "recv", "--wait", "30") // a wait that ends empty is an exit code, not a fault
		if m := readWith.FindStringSubmatch(mail); m != nil {
			id = m[1]
		}
	}
	answer, err := bctl(dir, "notice", "wait", id, "--timeout", "30s")
	if err != nil {
		fail(fmt.Errorf("%v: %s", err, answer))
	}
	fmt.Println("heard " + strings.TrimSpace(answer))
	if mail, _ := bctl(dir, "msg", "recv", "--wait", "3"); readWith.MatchString(mail) {
		fmt.Println("then more")
	} else {
		fmt.Println("then nothing")
	}
	for {
		time.Sleep(time.Hour)
	}
}

func bctl(dir string, args ...string) (string, error) {
	name := "bctl"
	if runtime.GOOS == "windows" {
		name += ".exe"
	}
	out, err := exec.Command(filepath.Join(dir, name), args...).CombinedOutput()
	return string(out), err
}

func fail(err error) {
	fmt.Println("fake claude failed:", err)
	time.Sleep(time.Minute) // its terminal stays up to be read
	os.Exit(1)
}
