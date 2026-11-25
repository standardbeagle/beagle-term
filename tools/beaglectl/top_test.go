package main

import (
	"bytes"
	"os"
	"path/filepath"
	"strings"
	"testing"
	"time"
)

func TestParseProcStatCountsFieldsFromTheLastParen(t *testing.T) {
	line := "4242 (my (weird) name) S 1 4242 4242 0 -1 4194560 100 0 0 0 30 12 0 0 20 0 1 0 555 1000000 250 18446744073709551615"
	s, ok := parseProcStat(line, 4096)
	if !ok || s.Pid != 4242 || s.PPid != 1 || s.Ticks != 42 || s.RSS != 250*4096 {
		t.Fatalf("%v %+v", ok, s)
	}
	if _, ok := parseProcStat("garbage", 4096); ok {
		t.Fatal("garbage parsed")
	}
}

func TestDescendantsWalksTheTreeAndSurvivesACycle(t *testing.T) {
	stats := map[int]procStat{10: {Pid: 10, PPid: 1}, 11: {Pid: 11, PPid: 10}, 12: {Pid: 12, PPid: 11}, 20: {Pid: 20, PPid: 1}, 30: {Pid: 30, PPid: 31}, 31: {Pid: 31, PPid: 30}}
	if got := descendants(stats, 10); len(got) != 3 {
		t.Fatalf("%v", got)
	}
	if got := descendants(stats, 30); len(got) != 2 {
		t.Fatalf("%v", got)
	}
}

func TestParseListeningInodesKeepsListenOnly(t *testing.T) {
	text := "  sl  local_address rem_address   st tx_queue rx_queue tr tm->when retrnsmt   uid  timeout inode\n" +
		"   0: 0100007F:1F90 00000000:0000 0A 00000000:00000000 00:00000000 00000000  1000        0 5551 1\n" +
		"   1: 0100007F:A000 0100007F:1F90 01 00000000:00000000 00:00000000 00000000  1000        0 5552 1\n"
	m := map[uint64]int{}
	parseListeningInodes(text, m)
	if len(m) != 1 || m[5551] != 8080 {
		t.Fatalf("%v", m)
	}
}

func TestGitProjectReadsBranchFromADirAndAWorktreeFile(t *testing.T) {
	root := t.TempDir()
	repo := filepath.Join(root, "repo")
	_ = os.MkdirAll(filepath.Join(repo, ".git", "worktrees", "wt"), 0o755)
	_ = os.MkdirAll(filepath.Join(repo, "src", "deep"), 0o755)
	_ = os.WriteFile(filepath.Join(repo, ".git", "HEAD"), []byte("ref: refs/heads/main\n"), 0o644)
	if top, br := gitProject(filepath.Join(repo, "src", "deep")); top != repo || br != "main" {
		t.Fatalf("%q %q", top, br)
	}
	wt := filepath.Join(root, "wt")
	_ = os.MkdirAll(wt, 0o755)
	_ = os.WriteFile(filepath.Join(wt, ".git"), []byte("gitdir: "+filepath.Join(repo, ".git", "worktrees", "wt")+"\n"), 0o644)
	_ = os.WriteFile(filepath.Join(repo, ".git", "worktrees", "wt", "HEAD"), []byte("0123456789abcdef\n"), 0o644)
	if top, br := gitProject(wt); top != wt || br != "0123456" {
		t.Fatalf("%q %q", top, br)
	}
}

type fakeClock struct{ t time.Time }

func (f *fakeClock) now() time.Time { return f.t }

func fakeTopProbe(stats map[int]procStat) topProbe {
	return topProbe{
		stats:     func() map[int]procStat { return stats },
		listening: func() map[uint64]int { return map[uint64]int{1: 5173} },
		ports: func(pid int, _ map[uint64]int) []int {
			if pid == 12 {
				return []int{5173}
			}
			return nil
		},
		cwd: func(pid int) string {
			if pid == 12 {
				return "/w/app/web"
			}
			return "/w/app"
		},
		git: func(dir string) (string, string) { return "/w/app", "feat/x" },
	}
}

func TestTopSamplerRatesCPUOverTheWholeTree(t *testing.T) {
	stats := map[int]procStat{10: {Pid: 10, PPid: 1, Ticks: 100, RSS: 1 << 20}, 12: {Pid: 12, PPid: 10, Ticks: 1000, RSS: 99 << 20}}
	clock := &fakeClock{t: time.Unix(1000, 0)}
	s := newTopSampler(fakeTopProbe(stats), true, clock.now)
	pid := 10
	rows := []topActivity{{ProcessID: "p1", Name: "dev", State: "working", Pid: &pid}, {ProcessID: "p2", Command: "bash", State: "idle"}}
	s.sample(rows)
	stats[12] = procStat{Pid: 12, PPid: 10, Ticks: 1200, RSS: 99 << 20}
	clock.t = clock.t.Add(2 * time.Second)
	ts := s.sample(rows)
	if ts[0].ProcessID != "p1" || ts[0].CPU != 100 || ts[0].RSS != 100<<20 || ts[0].Procs != 2 {
		t.Fatalf("%+v", ts[0])
	}
	if ts[0].Cwd != "/w/app/web" || ts[0].Branch != "feat/x" || len(ts[0].Ports) != 1 || ts[0].Ports[0] != 5173 {
		t.Fatalf("%+v", ts[0])
	}
	if ts[1].Name != "bash" || ts[1].Pid != 0 {
		t.Fatalf("%+v", ts[1])
	}
	if len(s.history["p1"]) != 2 {
		t.Fatalf("history %v", s.history)
	}
}

func TestTopSurfacesOffersOpenForEachPortOnce(t *testing.T) {
	ts := []topTerminal{
		{ProcessID: "p1", Name: "web", CPU: 50, Project: "/w/app", Branch: "main", Ports: []int{5173}},
		{ProcessID: "p2", Name: "api", Project: "/w/app", Branch: "main", Ports: []int{5173, 8080}},
	}
	posts := topSurfaces(ts, map[string][][2]float64{"p1": {{0, 50}}}, true)
	if len(posts) != 3 || posts[0]["id"] != "top" || posts[1]["kind"] != "chart" || posts[2]["kind"] != "list" {
		t.Fatalf("%v", posts)
	}
	actions := posts[0]["actions"].([]any)
	if len(actions) != 2 {
		t.Fatalf("%v", actions)
	}
	eff := actions[1].(map[string]any)["effect"].(map[string]any)
	if eff["type"] != "open" || eff["target"] != "http://localhost:8080" {
		t.Fatalf("%v", eff)
	}
	if remote := topSurfaces(ts, nil, false); len(remote) != 1 || !strings.Contains(remote[0]["title"].(string), "another host") {
		t.Fatalf("%v", remote)
	}
}

func TestRunTopRefreshesUntilTheTableIsDismissed(t *testing.T) {
	c := &fakeCaller{answers: map[string][]string{
		"process.listActivity": {`{"processes":[{"processId":"p1","name":"dev","state":"idle","pid":10}]}`},
		"surface.waitEvent":    {`{"events":[]}`, `{"events":[]}`, `{"events":[{"type":"dismissed","surfaceId":"top","actionId":null}]}`},
	}}
	stats := map[int]procStat{10: {Pid: 10, PPid: 1}}
	s := newTopSampler(fakeTopProbe(stats), true, time.Now)
	var errOut bytes.Buffer
	code := runTop(c, s, nil, false, func(k string) string { return inTerminal[k] }, func(time.Duration) {}, &bytes.Buffer{}, &errOut)
	if code != 0 {
		t.Fatalf("exit %d %s", code, errOut.String())
	}
	posts, closes := 0, 0
	for _, call := range c.calls {
		switch call.method {
		case "surface.post":
			posts++
		case "surface.close":
			closes++
		}
	}
	if posts != 6 || closes != 3 {
		t.Fatalf("posts %d closes %d", posts, closes)
	}
}

func TestRunTopOnceJSON(t *testing.T) {
	c := &fakeCaller{answers: map[string][]string{"process.listActivity": {`{"processes":[{"processId":"p1","name":"dev","state":"idle","pid":10}]}`}}}
	s := newTopSampler(fakeTopProbe(map[int]procStat{10: {Pid: 10, PPid: 1}}), true, time.Now)
	var out bytes.Buffer
	if code := runTop(c, s, []string{"--once", "--json"}, false, func(string) string { return "" }, func(time.Duration) {}, &out, &bytes.Buffer{}); code != 0 {
		t.Fatalf("exit %d", code)
	}
	if !strings.Contains(out.String(), `"resources":true`) || !strings.Contains(out.String(), `"branch":"feat/x"`) {
		t.Fatalf("%s", out.String())
	}
}
