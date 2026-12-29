package main

import (
	"bytes"
	"encoding/json"
	"errors"
	"os"
	"path/filepath"
	"runtime"
	"strings"
	"testing"
	"time"
)

const allocSnapshot = `{"rev":4,"at":1764590400000,"machines":[
 {"name":"hub","role":"hub","reach":"local","state":"ok","host":"hub","os":"linux","surface":"native",
  "queues":[{"name":"agents","budget":{"cores":4,"memMb":4096,"slots":4},"booked":{"cores":1,"memMb":1024,"slots":2},"free":{"cores":3,"memMb":3072,"slots":2},"waitingCount":1}]},
 {"name":"buildhost3","role":"runner","reach":"ssh","state":"unreachable","error":"ssh: connect to host buildhost3 port 22: Connection timed out","polledAt":1764590395000,"downSince":1764586680000,"answeredAt":1764586620000,"host":"buildhost3","os":"linux","surface":"native","queues":[]}],
 "allocations":[{"id":"fa-1","machine":"hub","queue":"agents","kind":"agent","state":"waiting","agentLabel":"lead","position":1,
   "owner":{"host":"hub","processId":"p1","name":"claude"},"slots":1,"queuedAt":1764590390000,"source":"beagleterm","actions":["unreserve","cancel"]}]}`

func TestFleetTop_KeepsTheRunsOfASilentMachineAsLastSeen(t *testing.T) {
	away := `"answeredAt":1764586620000,"away":{"lastSeenAt":1764586620000,"omitted":3,"runs":[
	 {"id":"r1","state":"running","kind":"test","name":"unit-tests","repo":"shop"},{"id":"r2","state":"waiting","kind":"build"}]}`
	f := &fakeFleet{replies: map[string][]string{"fleet.allocation": {strings.Replace(allocSnapshot, `"answeredAt":1764586620000`, away, 1)}}}
	cli, out, errOut := newFleetCLI(f)
	now := time.UnixMilli(1764590400000)
	cli.now = func() time.Time { return now }
	if code := cli.run([]string{"top"}); code != 0 {
		t.Fatalf("exit %d: %s", code, errOut)
	}
	seen := userFormats().clock(time.UnixMilli(1764586620000), now)
	want := "  unit-tests shop: was running on buildhost3, last seen " + seen + "\n  r2: waiting for buildhost3, last seen " + seen + "\n  and 3 more\n"
	if !strings.Contains(out.String(), want) {
		t.Errorf("top lacks %q:\n%s", want, out)
	}
}

func TestFleetTop_ShowsMachinesQueuesAndAllocations(t *testing.T) {
	f := &fakeFleet{replies: map[string][]string{"fleet.allocation": {allocSnapshot}}}
	cli, out, errOut := newFleetCLI(f)
	cli.now = func() time.Time { return time.UnixMilli(1764590400000) }
	if code := cli.run([]string{"top"}); code != 0 {
		t.Fatalf("exit %d: %s", code, errOut)
	}
	s := out.String()
	for _, want := range []string{"agents 2/4 slots +1", "fa-1", "wait#1", "lead", "waiting 10s · claude@hub", "1 slot"} {
		if !strings.Contains(s, want) {
			t.Errorf("top lacks %q:\n%s", want, s)
		}
	}
	// The table keeps its columns whatever the error says; the error has its own line, with since when.
	since := userFormats().clock(time.UnixMilli(1764586680000), time.UnixMilli(1764590400000))
	for _, want := range []string{"buildhost3           runner   offline 1h2m  buildhost3", "buildhost3 offline since " + since + " (1h2m): ssh: connect to host buildhost3 port 22: Connection timed out"} {
		if !strings.Contains(s, want) {
			t.Errorf("top lacks %q:\n%s", want, s)
		}
	}
}

func TestFleetTop_RoundsWhatItPrints(t *testing.T) {
	snap := `{"rev":1,"at":1764590400000,"machines":[{"name":"hub","role":"hub","state":"ok","host":"hub",
	  "queues":[{"name":"default","budget":{"cores":5.9507068776808,"memMb":1},"booked":{"cores":1.9000000000000008,"memMb":1},"free":{"cores":3,"memMb":1}}]}],
	  "allocations":[{"id":"r1","machine":"hub","kind":"test","state":"running","cores":0.30000000000000004,"memMb":100},{"id":"s1","machine":"hub","kind":"other","state":"running","cores":0.04,"memMb":64}]}`
	cli, out, _ := newFleetCLI(&fakeFleet{replies: map[string][]string{"fleet.allocation": {snap}}})
	if code := cli.run([]string{"top"}); code != 0 || !strings.Contains(out.String(), "default 1.9/6") || !strings.Contains(out.String(), "0.3c 100 MB") || !strings.Contains(out.String(), "0.04c 64 MB") {
		t.Fatalf("exit %d:\n%s", code, out)
	}
}

// What the panel says of a run, the table says too: its booking (tman sends slots 0 for a run that books none, which used to
// stand in for its cores and memory), when it should end or start, and why it waits.
func TestFleetTop_SaysWhatARunBooks_WhenItEnds_AndWhyItWaits(t *testing.T) {
	const now = int64(1764590400000)
	at := func(min int64) string { return userFormats().clock(time.UnixMilli(now+min*60000), time.UnixMilli(now)) }
	snap := `{"rev":1,"at":1764590400000,"machines":[],"allocations":[
	 {"id":"run-ends","machine":"m","kind":"test","state":"running","agentLabel":"unit","cores":6,"memMb":4096,"slots":0,"queuedAt":1764590000000,"admittedAt":1764590280000,
	  "predictedWallSeconds":600,"estimatedEndAt":1764590700000,"origin":{"method":"label","host":"hub","processId":"p","agent":"claude","name":"story"}},
	 {"id":"run-late","machine":"m","kind":"test","state":"running","cores":1,"memMb":512,"slots":0,"admittedAt":1764589800000,"predictedWallSeconds":300,"pastUsual":true,
	  "owner":{"host":"far","processId":"p9"},"origin":{"method":"label","host":"hub","processId":"p9","agent":"codex"}},
	 {"id":"run-new","machine":"m","kind":"test","state":"running","cores":1,"memMb":512,"slots":0,"admittedAt":1764590280000,"predictedWallSeconds":600},
	 {"id":"run-in","machine":"m","kind":"test","state":"running","source":"tman","name":"vitest","repo":"shop","repoIsFolder":true},
	 {"id":"w-false","machine":"m","kind":"build","state":"waiting","position":2,"cores":2,"memMb":2048,"slots":0,"queuedAt":1764590220000,"estimatedStartAt":1764590520000,
	  "waitReason":"cores full","bottleneck":"false","priority":3},
	 {"id":"w-short","machine":"m","kind":"build","state":"waiting","position":1,"cores":2,"memMb":2048,"slots":1,"queuedAt":1764589200000,
	  "waitReason":"memory full","bottleneck":"shortage","startNowAt":1764590340000,"waitingOn":"memory pressure","attention":"stalled","overuse":{"stage":"asked"}}]}`
	cli, out, _ := newFleetCLI(&fakeFleet{replies: map[string][]string{"fleet.allocation": {snap}}})
	cli.now = func() time.Time { return time.UnixMilli(now) }
	if code := cli.run([]string{"top"}); code != 0 {
		t.Fatalf("exit %d", code)
	}
	rows := map[string]string{}
	for _, l := range strings.Split(out.String(), "\n") {
		if id, rest, ok := strings.Cut(l, " "); ok {
			rows[id] = strings.TrimSpace(rest)
		}
	}
	for id, want := range map[string][]string{
		"run-ends": {"6c 4.0 GB ", "2m · ends about " + at(5) + " · story@hub"},
		"run-in":   {"books nothing", "vitest folder shop"},
		"run-late": {"10m · past its usual 5m · codex@hub"},
		"w-false":  {"wait#2", "waiting 3m · starts about " + at(2) + " · not enough cores left unbooked · but there is room for it now (the user can start it) · priority +3"},
		"w-short":  {"2c 2.0 GB 1 slot", "waiting 20m · memory pressure · start-now asked for · a long wait · using more than it booked"},
	} {
		for _, w := range want {
			if !strings.Contains(rows[id], w) {
				t.Errorf("%s lacks %q: %q", id, w, rows[id])
			}
		}
	}
	if strings.Contains(out.String(), "0 slot") || !strings.HasSuffix(rows["run-new"], " 2m") {
		t.Errorf("a run with no slots and no end to give:\n%s", out)
	}
}

// A run inside another one has that run's labels, so it read as the same run listed twice.
func TestFleetTop_ListsARunInsideAnother_UnderIt_ByItsOwnName(t *testing.T) {
	snap := `{"rev":1,"at":1764590400000,"machines":[],"allocations":[
	 {"id":"deepest","machine":"m","kind":"test","state":"running","source":"tman","agentLabel":"unit","program":"dotnet","tmanParentId":"inner"},
	 {"id":"other","machine":"m","kind":"test","state":"running","source":"tman","agentLabel":"lint","cores":1,"memMb":512},
	 {"id":"inner","machine":"m","kind":"test","state":"running","source":"tman","agentLabel":"unit","name":"testf","tmanParentId":"outer"},
	 {"id":"outer","machine":"m","kind":"test","state":"running","source":"tman","agentLabel":"unit","cores":6,"memMb":4096},
	 {"id":"held","tmanId":"t-held","machine":"m","kind":"agent","state":"held","source":"beagleterm","agentLabel":"slot"},
	 {"id":"in-slot","machine":"m","kind":"build","state":"running","source":"tman","agentLabel":"slot","program":"make","tmanParentId":"t-held"},
	 {"id":"orphan","machine":"m","kind":"test","state":"running","source":"tman","agentLabel":"left","tmanParentId":"ended"},
	 {"id":"elsewhere","machine":"n","kind":"test","state":"running","source":"tman","agentLabel":"far","tmanParentId":"outer"},
	 {"id":"ring-a","machine":"m","kind":"test","state":"running","source":"tman","agentLabel":"ra","tmanParentId":"ring-b"},
	 {"id":"ring-b","machine":"m","kind":"test","state":"running","source":"tman","agentLabel":"rb","tmanParentId":"ring-a"}]}`
	cli, out, _ := newFleetCLI(&fakeFleet{replies: map[string][]string{"fleet.allocation": {snap}}})
	if code := cli.run([]string{"top"}); code != 0 {
		t.Fatalf("exit %d", code)
	}
	var ids []string
	rows := map[string]string{}
	_, table, _ := strings.Cut(out.String(), "WHEN / WHO\n")
	for _, l := range strings.Split(strings.TrimSpace(table), "\n") {
		id, rest, _ := strings.Cut(l, " ")
		ids, rows[id] = append(ids, id), rest
	}
	if got := strings.Join(ids, " "); got != "held in-slot other outer inner deepest orphan elsewhere ring-a ring-b" {
		t.Errorf("order %q", got)
	}
	for id, want := range map[string]string{"outer": " unit ", "inner": " - testf ", "in-slot": " - make ", "orphan": " left ", "elsewhere": " far "} {
		if !strings.Contains(rows[id], want) {
			t.Errorf("%s lacks %q: %q", id, want, rows[id])
		}
	}
	if in, deeper := strings.Index(out.String(), "- testf"), strings.Index(out.String(), "- dotnet"); column(out.String(), deeper) != column(out.String(), in)+2 {
		t.Errorf("a run two deep is not set in further:\n%s", out)
	}
}

func column(s string, at int) int { return at - strings.LastIndex(s[:max(at, 0)], "\n") }

func TestFleetTop_Json_IsTheSnapshot(t *testing.T) {
	f := &fakeFleet{replies: map[string][]string{"fleet.allocation": {allocSnapshot}}}
	cli, out, _ := newFleetCLI(f)
	if code := cli.run([]string{"top", "--json"}); code != 0 || !strings.Contains(out.String(), `"rev":4`) {
		t.Fatalf("exit %d: %s", code, out)
	}
}

func TestFleetReserve_PassesFacts_AndWaitsInOneRequest(t *testing.T) {
	t.Setenv("CLAUDE_CODE_SESSION_ID", "sess-1")
	f := &fakeFleet{replies: map[string][]string{"fleet.reserve": {`{"allocation":{"id":"fa-2","machine":"hub","kind":"build","state":"held"}}`}}}
	cli, out, errOut := newFleetCLI(f)
	if code := cli.run([]string{"reserve", "--kind", "build", "--cores", "4", "--mem", "2G", "--wait", "--timeout", "5m"}); code != 0 {
		t.Fatalf("exit %d: %s", code, errOut)
	}
	p := f.callsOf("fleet.reserve")[0]
	if p["kind"] != "build" || p["cores"] != float64(4) || p["memMb"] != float64(2048) || p["wait"] != true ||
		p["waitMs"] != float64(300000) || p["agentSession"] != "sess-1" {
		t.Fatalf("params %v", p)
	}
	if !strings.HasPrefix(out.String(), "fa-2\thub\theld") {
		t.Fatalf("out %q", out)
	}
}

func TestFleetReserve_StillWaitingAfterTheTimeout_Exits124(t *testing.T) {
	f := &fakeFleet{replies: map[string][]string{"fleet.reserve": {`{"allocation":{"id":"fa-3","machine":"hub","kind":"test","state":"waiting"}}`}}}
	cli, _, _ := newFleetCLI(f)
	if code := cli.run([]string{"reserve", "--kind", "test", "--wait", "--timeout", "1s"}); code != 124 {
		t.Fatalf("exit %d", code)
	}
}

func TestFleetCancel_SomeoneElses_PrintsTheDaemonsRefusal(t *testing.T) {
	f := &fakeFleet{replies: map[string][]string{"fleet.cancel": {"!not-yours"}}}
	cli, _, errOut := newFleetCLI(f)
	if code := cli.run([]string{"cancel", "fa-9"}); code != 1 || !strings.Contains(errOut.String(), "not-yours") {
		t.Fatalf("exit %d: %s", code, errOut)
	}
}

func TestParseMemMb(t *testing.T) {
	for in, want := range map[string]int64{"512": 512, "512M": 512, "512mb": 512, "2G": 2048, "1.5g": 1536} {
		if got, err := parseMemMb(in); err != nil || got != want {
			t.Errorf("parseMemMb(%q) = %d, %v; want %d", in, got, err, want)
		}
	}
	if _, err := parseMemMb("lots"); err == nil {
		t.Error("lots parsed")
	}
}

func TestFleetHooks_ReserveBeforeASubagent_ReleaseWhenOneStops(t *testing.T) {
	dir := t.TempDir()
	t.Setenv("XDG_CACHE_HOME", dir)
	t.Setenv("HOME", dir)
	t.Setenv("LocalAppData", dir)
	t.Setenv("BEAGLE_FLEET_SUBAGENT_WAIT", "2m")
	f := &fakeFleet{replies: map[string][]string{"fleet.reserve": {
		`{"allocation":{"id":"fa-a","machine":"hub","kind":"subagent","state":"held"}}`,
		`{"allocation":{"id":"fa-b","machine":"hub","kind":"subagent","state":"held"}}`,
	}}}
	cli, _, _ := newFleetCLI(f)
	pre := `{"session_id":"s1","tool_name":"Agent","tool_use_id":"t1","tool_input":{"description":"look around","subagent_type":"Explore"}}`
	if cli.hook("pre-agent", strings.NewReader(pre)) != 0 || cli.hook("pre-agent", strings.NewReader(pre)) != 0 {
		t.Fatal("a hook exited nonzero")
	}
	p := f.callsOf("fleet.reserve")[0]
	if p["kind"] != "subagent" || p["agentSession"] != "s1" || p["agentLabel"] != "Explore" || p["waitMs"] != float64(120000) {
		t.Fatalf("params %v", p)
	}
	cli.hook("subagent-stop", strings.NewReader(`{"session_id":"s1","agent_id":"a1","agent_type":"Explore"}`))
	un := f.callsOf("fleet.unreserve")
	if len(un) != 1 || un[0]["allocationId"] != "fa-a" {
		t.Fatalf("unreserve %v", un)
	}
	// A bad session id, or garbage on stdin, does nothing and never blocks.
	if cli.hook("pre-agent", strings.NewReader(`{"session_id":"../x"}`)) != 0 || cli.hook("pre-agent", strings.NewReader("nope")) != 0 {
		t.Fatal("a hook exited nonzero")
	}
	if len(f.callsOf("fleet.reserve")) != 2 {
		t.Fatal("reserved for a bad session")
	}
}

func TestFleetHook_OffUnlessOptedIn(t *testing.T) {
	t.Setenv("BEAGLE_FLEET_SUBAGENTS", "")
	if fleetHook([]string{"pre-agent"}) != 0 || fleetHooksEnabled() {
		t.Fatal("hooks acted without BEAGLE_FLEET_SUBAGENTS")
	}
}

const statsReply = `{"days":2,"from":"2026-12-03","to":"2026-12-04","timeZone":"UTC","at":1764849600000,
 "hosts":[{"host":"buildhost3","machines":["buildhost3"],"capacityCores":32,
   "days":[{"date":"2026-12-03","runs":15,"kinds":{"build":10,"test":5},"failures":1,"cancelled":4,"cpuHours":96,"wallHours":4,"bookedCoreHours":120,"waited":15,"waitP50Seconds":0,"waitP90Seconds":300,"capacityCores":32,"usedCores":4,"utilisation":0.126},
           {"date":"2026-12-04","runs":0,"kinds":{},"failures":0,"cpuHours":0,"wallHours":0,"bookedCoreHours":0,"waited":0,"capacityCores":32,"usedCores":0,"utilisation":0}],
   "total":{"date":"total","runs":15,"kinds":{"build":10,"test":5},"failures":1,"cancelled":4,"cpuHours":96,"wallHours":4,"bookedCoreHours":120,"waited":15,"waitP50Seconds":0,"waitP90Seconds":300,"utilisation":0.0833}}],
 "fleet":{"host":"fleet","machines":["buildhost3"],"capacityCores":32,"days":[],"total":{"date":"total","runs":15,"kinds":{},"failures":1,"cpuHours":96,"wallHours":4,"bookedCoreHours":120,"waited":15}},
 "trend":{"verdict":"not-enough-data","windowDays":0},
 "collection":[{"machine":"buildhost3","collectedAt":1764849000000,"attemptedAt":1764849000000,"counted":3},{"machine":"mac","attemptedAt":1764849000000,"error":"tman: unknown flag --all","counted":0,"behind":true},{"machine":"buildhost4","collectedAt":1764838800000,"attemptedAt":1764838800000,"counted":9,"behind":true},{"machine":"buildhost5","counted":0,"behind":true},{"machine":"hub","collectedAt":1764849570000,"error":"exit 1","counted":2}],
 "storedHours":2,"retentionDays":400}`

func TestFleetStats_PrintsEachHostsDays_TheTrend_AndWhatWasNotRead(t *testing.T) {
	f := &fakeFleet{replies: map[string][]string{"fleet.stats": {statsReply}}}
	cli, out, errOut := newFleetCLI(f)
	if code := cli.run([]string{"stats", "--days", "2"}); code != 0 {
		t.Fatalf("exit %d: %s", code, errOut)
	}
	if f.calls[0] != "fleet.stats" || f.params[0]["days"] != float64(2) {
		t.Fatalf("asked %v %v", f.calls, f.params)
	}
	s := out.String()
	for _, want := range []string{"BUILDHOST3 (32 cores)", "Fleet runs Thu 3 Dec to Fri 4 Dec (UTC)", "Thu 3 Dec ", "build 10, test 5", "13%", "5m", "not enough history yet",
		"2 stored hours, kept 400 days.",
		// what is missing from the figures comes before them, with how old each machine's last reading is
		"UTC)\nMissing recent work: mac (tman: unknown flag --all; never read); buildhost4 (last read 3h0m ago); buildhost5 (never read); hub (exit 1; last read under a minute ago)\n",
		// a daemon from before outcomes: its failures cannot be split, so they print as "+N?", never as fleet faults
		"RUNS   INFRA INFRA% VERDICT CANCL", "Thu 3 Dec     15    0+1?      -       0     4", "+N?: failures recorded before"} {
		if !strings.Contains(s, want) {
			t.Errorf("stats lacks %q:\n%s", want, s)
		}
	}
}

const statsBusyReply = `{"days":1,"from":"2026-12-04","to":"2026-12-04","timeZone":"UTC","at":1764849600000,
 "hosts":[{"host":"buildhost3","capacityCores":32,"days":[],"total":{},"busy":{"state":"measured","cores":20,"capacityCores":32,"share":0.625,"at":1764849591000}},
  {"host":"buildhost4","capacityCores":8,"days":[],"total":{},"busy":{"state":"unknown","reason":"its last reading is too old to count"}},
  {"host":"basehub","capacityCores":8,"days":[],"total":{},"busy":{"state":"measured","cores":4,"capacityCores":8,"share":0.5},"leftOut":"the hub"}],
 "fleet":{"host":"fleet","capacityCores":40,"days":[{"date":"2026-12-04","utilisation":0.31,"underWayRuns":2,"underWayUnmeasured":1}],"total":{},
  "busy":{"state":"measured","cores":20,"capacityCores":32,"share":0.625,"at":1764849591000,"reason":"buildhost4 (its last reading is too old to count)"}},
 "trend":{"verdict":"steady","windowDays":0},"collection":[],"storedHours":1,"retentionDays":400}`

func TestFleetStats_SaysHowBusyTheMachinesAreNow_AndNamesWhatIsUnknownOrLeftOut(t *testing.T) {
	f := &fakeFleet{replies: map[string][]string{"fleet.stats": {statsBusyReply}}}
	cli, out, errOut := newFleetCLI(f)
	if code := cli.run([]string{"stats"}); code != 0 {
		t.Fatalf("exit %d: %s", code, errOut)
	}
	for _, want := range []string{
		"Busy now: 62% (20 of 32 cores, Windows and WSL together, read 9s ago); tman's runs today, on average: 31%, 2 under way included (1 more whose CPU tman cannot see)\n",
		"Not known now: buildhost4 (its last reading is too old to count)\n",
		"Not in the share: basehub (the hub)\n",
		"BUILDHOST4 (8 cores)\n  busy now: unknown: its last reading is too old to count\n",
	} {
		if !strings.Contains(out.String(), want) {
			t.Errorf("stats lacks %q:\n%s", want, out)
		}
	}
}

const statsOutcomeReply = `{"days":1,"from":"2026-12-04","to":"2026-12-04","timeZone":"UTC",
 "hosts":[],
 "fleet":{"host":"fleet","machines":["build-x"],"capacityCores":32,"days":[],"total":{"date":"total","runs":40,"kinds":{"test":40},"failures":5,"cancelled":2,
   "cpuHours":10,"wallHours":4,"bookedCoreHours":21,"waited":15,"passed":20,"verdicts":15,"infraFailures":4,"infraCauses":{"queue-timeout":3,"lost":1},
   "cancelledBySystem":1,"fleetFaults":5,"infraFailureRate":0.119,"unclassifiedRuns":0,"unclassifiedFailures":0,"bookedOverUsedCores":2.1,"bookedOverPeakMem":3.4,"unknown":7,"unmeasuredCoreHours":9.5,"unmeasuredRuns":3,"otherMayBeHolds":12}},
 "trend":{"verdict":"steady","windowDays":3},"collection":[],"storedHours":1,"retentionDays":400}`

func TestFleetStats_SaysInWordsWhenTheTrendCannotBeCompared(t *testing.T) {
	f := &fakeFleet{replies: map[string][]string{"fleet.stats": {strings.Replace(statsOutcomeReply, `"steady"`, `"not-comparable"`, 1)}}}
	cli, out, errOut := newFleetCLI(f)
	if code := cli.run([]string{"stats"}); code != 0 {
		t.Fatalf("exit %d: %s", code, errOut)
	}
	if want := "Trend: can't tell yet: older days may count containers' holds as runs"; !strings.Contains(out.String(), want) {
		t.Errorf("stats lacks %q:\n%s", want, out)
	}
}

func TestFleetStats_ShowsFleetFaultsApartFromVerdicts_AndTheirCauses(t *testing.T) {
	f := &fakeFleet{replies: map[string][]string{"fleet.stats": {statsOutcomeReply}}}
	cli, out, errOut := newFleetCLI(f)
	if code := cli.run([]string{"stats"}); code != 0 {
		t.Fatalf("exit %d: %s", code, errOut)
	}
	s := out.String()
	for _, want := range []string{"total         40       5    12%      15     2", "2.1x   3.4x", "fleet faults by cause: lost 1, queue-timeout 3",
		"9.5 of the booked hours are 3 runs whose CPU tman cannot see (Windows jobs booked from WSL): not in BK/CPU or UTIL",
		"up to 12 of the \"other\" runs may be containers' holds, not work: hours counted before those were left out",
		"7 runs ended without an exit status anybody saw: neither passed nor failed"} {
		if !strings.Contains(s, want) {
			t.Errorf("stats lacks %q:\n%s", want, s)
		}
	}
	f.replies["fleet.stats"] = []string{strings.Replace(statsOutcomeReply, `"otherMayBeHolds":12`, `"otherMayBeHolds":0`, 1)}
	cli, out, _ = newFleetCLI(f)
	if code := cli.run([]string{"stats"}); code != 0 || strings.Contains(out.String(), "containers' holds") {
		t.Errorf("exit %d, holds named where none can be counted:\n%s", code, out)
	}
	if strings.Contains(s, "+N?") {
		t.Errorf("a classified day was called unsplit:\n%s", s)
	}
}

func TestFleetStats_OverTwoYears_SaysWhichYearADayIsIn(t *testing.T) {
	reply := strings.NewReplacer(`"from":"2026-12-04"`, `"from":"2025-12-04"`, `"days":[],"total"`, `"days":[{"date":"2025-12-04","runs":1,"kinds":{}}],"total"`).Replace(statsOutcomeReply)
	f := &fakeFleet{replies: map[string][]string{"fleet.stats": {reply}}}
	cli, out, errOut := newFleetCLI(f)
	if code := cli.run([]string{"stats", "--days", "366"}); code != 0 {
		t.Fatalf("exit %d: %s", code, errOut)
	}
	for _, want := range []string{"Fleet runs Thu 4 Dec 2025 to Fri 4 Dec 2026 (UTC)", "  Thu 4 Dec 2025      1 ", "  total              40 "} {
		if !strings.Contains(out.String(), want) {
			t.Errorf("stats lacks %q:\n%s", want, out)
		}
	}
}

func TestFleetStats_Json_IsTheDaemonsAnswer_AndABadDaysIsRefused(t *testing.T) {
	f := &fakeFleet{replies: map[string][]string{"fleet.stats": {statsReply}}}
	cli, out, _ := newFleetCLI(f)
	if code := cli.run([]string{"stats", "--json"}); code != 0 || !strings.Contains(out.String(), `"retentionDays":400`) {
		t.Fatalf("exit %d: %s", code, out)
	}
	if len(f.params[0]) != 0 {
		t.Fatalf("no --days sends no days (the daemon's default): %v", f.params[0])
	}
	cli, _, errOut := newFleetCLI(f)
	if code := cli.run([]string{"stats", "--days", "soon"}); code == 0 || !strings.Contains(errOut.String(), "--days") {
		t.Fatalf("exit %d: %s", code, errOut)
	}
}

const diskSnapshot = `{"rev":5,"at":1764590400000,"machines":[
 {"name":"runner-a","role":"runner","reach":"ssh","state":"ok","host":"runner-a","os":"linux","surface":"native","queues":[],
  "volumes":[{"mount":"/","totalMb":479118,"freeMb":675,"level":"error"}],
  "alerts":[{"kind":"disk","level":"error","reason":"/ 675 MB free (0.1%)"}]},
 {"name":"runner-b","role":"runner","reach":"ssh","state":"ok","host":"runner-b","os":"linux","surface":"native","queues":[],
  "volumes":[{"mount":"/home","totalMb":1048576,"freeMb":614400,"level":"ok"}]},
 {"name":"runner-win","role":"e2e","reach":"ssh","state":"ok","host":"runner-win","os":"windows","surface":"native","queues":[]}],
 "allocations":[]}`

func TestDiskCell_ADiskThatIsNotToBeRead_IsNotMeasured_NotUnknown(t *testing.T) {
	if got := diskCell(fleetMachineView{DiskNotMeasured: true}); got != "not measured" {
		t.Errorf("got %q", got)
	}
	if got := diskCell(fleetMachineView{}); got != "unknown" {
		t.Errorf("got %q", got)
	}
}

func TestFleetTop_ShowsEachMachinesFreeDisk_TheDaemonsWarning_AndUnknownAsUnknown(t *testing.T) {
	f := &fakeFleet{replies: map[string][]string{"fleet.allocation": {diskSnapshot}}}
	cli, out, errOut := newFleetCLI(f)
	cli.now = func() time.Time { return time.UnixMilli(1764590400000) }
	if code := cli.run([]string{"top"}); code != 0 {
		t.Fatalf("exit %d: %s", code, errOut)
	}
	s := out.String()
	for _, want := range []string{"DISK", "675 MB free [error]", "600.0 GB free ", "error runner-a disk: / 675 MB free (0.1%)"} {
		if !strings.Contains(s, want) {
			t.Errorf("top lacks %q:\n%s", want, s)
		}
	}
	for _, line := range strings.Split(s, "\n") {
		if strings.HasPrefix(line, "runner-win") && !strings.Contains(line, "unknown") {
			t.Errorf("a disk the daemon could not read must read unknown: %q", line)
		}
		if strings.HasPrefix(line, "runner-b") && strings.Contains(line, "[") {
			t.Errorf("an ok disk carries no level: %q", line)
		}
	}
}

func TestFleetHookIdsTakenUnderTheOldNameAreFound(t *testing.T) {
	if runtime.GOOS != "linux" {
		t.Skip("os.UserCacheDir follows XDG_CACHE_HOME on Linux only")
	}
	cache := t.TempDir()
	t.Setenv("XDG_CACHE_HOME", cache)
	legacy := filepath.Join(cache, "beaglectl", "fleet-hooks", "sess1.json")
	_ = os.MkdirAll(filepath.Dir(legacy), 0o700)
	_ = os.WriteFile(legacy, []byte(`["a1","a2"]`), 0o600)
	path, err := fleetHookFile("sess1")
	if err != nil {
		t.Fatal(err)
	}
	if path != filepath.Join(cache, "bctl", "fleet-hooks", "sess1.json") {
		t.Fatalf("hook file at %s", path)
	}
	if ids := readHookIDs(path); len(ids) != 2 {
		t.Fatalf("the slots a session took under the old name were lost: %v", ids)
	}
}

func TestFleetPrio_ARunOrAProject_AndARangeCheckBeforeAsking(t *testing.T) {
	f := &fakeFleet{replies: map[string][]string{"fleet.prio": {
		`{"changed":[{"id":"w-1","machine":"build-a","priority":-3}]}`,
		`{"changed":[{"id":"w-2","machine":"build-b","priority":-2}],"future":true}`,
	}}}
	cli, out, errOut := newFleetCLI(f)
	if code := cli.run([]string{"prio", "w-1", "-3"}); code != 0 {
		t.Fatalf("exit %d: %s", code, errOut)
	}
	if code := cli.run([]string{"prio", "--project", "proj-a", "-2"}); code != 0 {
		t.Fatalf("exit %d: %s", code, errOut)
	}
	calls := f.callsOf("fleet.prio")
	if calls[0]["allocationId"] != "w-1" || calls[0]["priority"] != float64(-3) || calls[0]["repo"] != nil {
		t.Fatalf("run params %v", calls[0])
	}
	if calls[1]["repo"] != "proj-a" || calls[1]["priority"] != float64(-2) || calls[1]["allocationId"] != nil {
		t.Fatalf("project params %v", calls[1])
	}
	if !strings.Contains(out.String(), "its runs from now on") {
		t.Fatalf("out %q", out)
	}
	for _, bad := range [][]string{{"prio", "w-1", "12"}, {"prio", "w-1"}, {"prio", "--project", "p"}, {"prio", "w-1", "x"}} {
		if code := cli.run(bad); code != 1 {
			t.Fatalf("%v: exit %d", bad, code)
		}
	}
	if len(f.callsOf("fleet.prio")) != 2 {
		t.Fatalf("a bad request reached the daemon: %v", f.calls)
	}
}

func TestFleetQueueMCPTools_OfferPrio_AndNoStartNow(t *testing.T) {
	var prio *mcpTool
	tools := fleetMCPTools()
	for i := range tools {
		switch tools[i].Name {
		case "fleet_start_now":
			t.Error("starting a waiting run now is the user's, not an agent's")
		case "fleet_prio":
			prio = &tools[i]
		}
	}
	if prio == nil {
		t.Fatal("fleet_prio must be listed")
	}
	req, _ := prio.InputSchema["required"].([]string)
	if len(req) != 1 || req[0] != "priority" {
		t.Fatalf("fleet_prio required = %v", prio.InputSchema["required"])
	}
}

func TestFleetTop_SaysWhatItLeavesOut_AndWhoseClockIsWrong(t *testing.T) {
	snap := `{"rev":1,"at":1764590400000,"allocationsOmitted":400,"machines":[
	 {"name":"box","role":"runner","state":"ok","error":"its run list could not be read: did not answer in time","host":"box","os":"linux","clockAheadSeconds":10800,"queues":[]},
	 {"name":"slow","role":"runner","state":"ok","host":"slow","os":"linux","clockAheadSeconds":-120,"queues":[]}],
	 "allocations":[{"id":"r1","machine":"box","kind":"test","state":"running"}]}`
	cli, out, _ := newFleetCLI(&fakeFleet{replies: map[string][]string{"fleet.allocation": {snap}}})
	code := cli.run([]string{"top"})
	for _, want := range []string{"400 more not shown", "box: its run list could not be read: did not answer in time", "box: its clock is 3h0m ahead", "slow: its clock is 2m behind"} {
		if code != 0 || !strings.Contains(out.String(), want) {
			t.Errorf("exit %d, lacks %q:\n%s", code, want, out)
		}
	}
}

func TestFleetTop_AnAsleepMachineIsNotAFault(t *testing.T) {
	snap := `{"rev":1,"at":1764590400000,"machines":[{"name":"box-linux","role":"runner","state":"asleep","error":"box is in windows mode; it runs in linux mode","host":"box","os":"linux","queues":[]}],"allocations":[]}`
	cli, out, _ := newFleetCLI(&fakeFleet{replies: map[string][]string{"fleet.allocation": {snap}}})
	if code := cli.run([]string{"top"}); code != 0 || !strings.Contains(out.String(), "box-linux asleep: box is in windows mode; it runs in linux mode") {
		t.Fatalf("exit %d:\n%s", code, out)
	}
}

func TestFleetTop_SaysWhyAMachineHasNoCoresToGive(t *testing.T) {
	snap := `{"rev":1,"at":1764590400000,"machines":[{"name":"box-win","role":"e2e","state":"ok","host":"box","os":"windows","noCoresWhy":"box has 11 of the machine's 12 cores","queues":[]}],"allocations":[]}`
	cli, out, _ := newFleetCLI(&fakeFleet{replies: map[string][]string{"fleet.allocation": {snap}}})
	if code := cli.run([]string{"top"}); code != 0 || !strings.Contains(out.String(), "box-win: no cores to give now: box has 11 of the machine's 12 cores") {
		t.Fatalf("exit %d:\n%s", code, out)
	}
}

func TestFleetTop_SaysWhatAQueueBooksForTheMachinesOtherSide(t *testing.T) {
	snap := `{"rev":1,"at":1764590400000,"machines":[
	 {"name":"box","role":"runner","state":"ok","host":"box","os":"linux","queues":[{"name":"default","budget":{"cores":6,"memMb":1},"booked":{"cores":12,"memMb":1},"free":{"cores":-6,"memMb":1},"forPeer":{"cores":6,"memMb":1}}]},
	 {"name":"box-win","role":"e2e","state":"ok","host":"box","os":"windows","fromPeer":{"cores":6,"memMb":1},"queues":[{"name":"default","budget":{"cores":0,"memMb":1},"booked":{"cores":0,"memMb":1},"free":{"cores":0,"memMb":1}}]}],"allocations":[]}`
	cli, out, _ := newFleetCLI(&fakeFleet{replies: map[string][]string{"fleet.allocation": {snap}}})
	if code := cli.run([]string{"top"}); code != 0 || !strings.Contains(out.String(), "default 6/6 (+6 for box-win)") || !strings.Contains(out.String(), "default 0/0 (+6 booked by box)") {
		t.Fatalf("exit %d:\n%s", code, out)
	}
	// The distro that booked it is named, not the first on the host; a queue that books for its sibling and is booked by it says both.
	two := `{"rev":1,"at":1764590400000,"machines":[
	 {"name":"wsl-a","state":"ok","host":"box","os":"linux","queues":[]},
	 {"name":"wsl-b","state":"ok","host":"box","os":"linux","queues":[{"name":"default","budget":{"cores":6,"memMb":1},"booked":{"cores":6,"memMb":1},"free":{"cores":0,"memMb":1},"forPeer":{"cores":6,"memMb":1}}]},
	 {"name":"win","state":"ok","host":"box","os":"windows","fromPeer":{"cores":6,"memMb":1},"queues":[{"name":"default","budget":{"cores":8,"memMb":1},"booked":{"cores":3,"memMb":1},"free":{"cores":0,"memMb":1},"forPeer":{"cores":2,"memMb":1}}]}],"allocations":[]}`
	cli, out, _ = newFleetCLI(&fakeFleet{replies: map[string][]string{"fleet.allocation": {two}}})
	if code := cli.run([]string{"top"}); code != 0 || !strings.Contains(out.String(), "default 1/8 (+2 for wsl-a) (+6 booked by wsl-b)") {
		t.Fatalf("exit %d:\n%s", code, out)
	}
}

func TestFleetStatus_SaysWhenTheMachinesCannotBeRead(t *testing.T) {
	f := &fakeFleet{replies: map[string][]string{"fleet.status": {`{"resources":[],"leases":[]}`}, "fleet.allocation": {"!unreachable"}}}
	cli, out, _ := newFleetCLI(f)
	if code := cli.run([]string{"status"}); code != 0 || !strings.Contains(out.String(), "Machines: could not be read (") {
		t.Fatalf("exit %d:\n%s", code, out)
	}
}

func TestKeepAlive_SaysWhetherTheCommandWorked_AndKeepsWhatItCouldNotSay(t *testing.T) {
	f := &fakeFleet{replies: map[string][]string{"fleet.renew": {lease("l1", "held", "box-win", 0), lease("l1", "held", "box-win", 0)}}}
	cli, _, _ := newFleetCLI(f)
	active := true
	cli.worked = func() (bool, bool) { return active, true }
	l := fleetLease{ID: "l1", Resource: "box-win", State: "held"}

	cli.c = failingFleet{}
	cli.keepAlive(l)
	active = false
	cli.c = f
	cli.keepAlive(l)
	cli.keepAlive(l)
	renews := f.callsOf("fleet.renew")
	if len(renews) != 2 || renews[0]["active"] != true || renews[1]["active"] != false {
		t.Fatalf("renews %v", renews)
	}
	cli.worked = func() (bool, bool) { return false, false }
	cli.keepAlive(l)
	if _, said := f.callsOf("fleet.renew")[2]["active"]; said {
		t.Fatal("it claimed to know what it cannot measure")
	}
}

func TestStuckLeases_ArePrintedWithWhoWhatAndSince(t *testing.T) {
	now := time.Date(2026, 12, 24, 15, 0, 0, 0, time.UTC)
	var out bytes.Buffer
	renderStuckLeases(&out, []fleetAllocation{
		{ID: "l1", Machine: "box-win", Owner: &fleetOwnerView{Host: "hub", ProcessID: "p-1", Name: "agent a"},
			Stuck: &fleetStuck{Since: now.Add(-9 * time.Hour).UnixMilli(), Measured: true, Stage: "told", Incident: "sl-1", Waiting: 2}},
		{ID: "l2", Machine: "box2-win"},
	}, now)
	got := out.String()
	for _, want := range []string{"box-win: the lease held by agent a@hub looks stuck", "has done nothing since", "2 waiting", "its agent was told", "[sl-1]"} {
		if !strings.Contains(got, want) {
			t.Fatalf("no %q in %s", want, got)
		}
	}
	if strings.Contains(got, "box2-win") {
		t.Fatalf("a lease that is not stuck is named: %s", got)
	}
}

// failingFleet is a connection that is gone.
type failingFleet struct{}

func (failingFleet) Call(string, any) (json.RawMessage, error) {
	return nil, errors.New("connection lost")
}
