package main

import (
	"bytes"
	"encoding/json"
	"strings"
	"testing"
	"time"
)

const outlookAnswer = `{"at":1766500000000,"schedules":true,"machines":[
 {"name":"big","state":"ok","asOf":1766499990000,"cores":32,"memMb":28672,"freeCores":4.5,"freeMemMb":2048,"runsTotal":6,
  "runs":[{"id":"a","state":"running","label":"suite\u001b[2J","project":"web","expectedEndAt":1766500600000,"basisRuns":12},
          {"id":"b","state":"waiting","label":"image","waitingOn":"memory","expectedStartAt":1766501200000,"expectedEndAt":1766501500000,"holdsPlace":true,"holdsPlaceUntil":1766501800000},
          {"id":"c","state":"waiting","label":"new"},
          {"id":"e","state":"held","label":"reserved"},
          {"id":"f","state":"running","label":"slow","startedAt":1766499000000,"expectedSeconds":600}],
  "maintenance":[{"from":1766503600000,"until":1766504800000,"what":"updates"}]},
 {"name":"small","state":"away","asOf":1766490000000,"text":"did not answer","runsTotal":1,"runs":[{"id":"d","state":"running","label":"old","expectedEndAt":1766500600000}],"maintenance":[]},
 {"name":"new","state":"unknown","runsTotal":0,"runs":[],"maintenance":[]}]}`

func TestMachines_SaysWhatIsFreeAndWhenRunsAreLikelyToEndAndStart(t *testing.T) {
	c := &fakeCaller{answers: map[string][]string{"machines.outlook": {outlookAnswer}}}
	var out, errOut bytes.Buffer
	if code := runMachines(c, nil, &out, &errOut); code != 0 {
		t.Fatalf("exit %d: %s", code, errOut.String())
	}
	now := time.UnixMilli(1766500000000)
	at := func(ms int64) string { return clockText(time.UnixMilli(ms), now) }
	for _, want := range []string{
		"big: 4.5 cores, 2.0 GB free of 32 cores, 28.0 GB",
		"expected to end about " + at(1766500600000),
		"expected to start about " + at(1766501200000) + " and end about " + at(1766501500000) + ", waiting on memory, later runs wait for it until " + at(1766501800000),
		"no estimate of its start", "held until it is released", "running longer than it usually does", "and 1 more",
		"maintenance (updates) " + at(1766503600000) + " to " + at(1766504800000),
		"small: not reachable, last seen " + at(1766490000000) + " (did not answer)", "last known",
		"new: what it has free is unknown",
	} {
		if !strings.Contains(out.String(), want) {
			t.Errorf("output lacks %q:\n%s", want, out.String())
		}
	}
	if strings.Contains(out.String(), "\x1b") {
		t.Error("a label's control characters reached the terminal")
	}
	if strings.Contains(out.String(), "Nothing here schedules") {
		t.Error("said that nothing schedules here")
	}
}

func TestMachines_AComputerOnItsOwnShowsWhatItHasFree(t *testing.T) {
	c := &fakeCaller{answers: map[string][]string{"machines.outlook": {`{"at":1766500000000,"schedules":false,"machines":[{"name":"laptop","state":"ok","cores":8,"freeCores":6,"runs":[],"runsTotal":0,"maintenance":[]}]}`}}}
	var out, errOut bytes.Buffer
	runMachines(c, nil, &out, &errOut)
	for _, want := range []string{"laptop: 6 cores, ? GB free of 8 cores, ? GB", "Nothing here schedules runs"} {
		if !strings.Contains(out.String(), want) {
			t.Errorf("output lacks %q:\n%s", want, out.String())
		}
	}
	if code := runMachines(c, []string{"extra"}, &out, &errOut); code != 1 {
		t.Error("an unknown argument was accepted")
	}
}

func TestMachineOutlook_GivesEveryTimeInTheReadersZone(t *testing.T) {
	now := time.UnixMilli(1766500000000)
	text := withLocalTimes(json.RawMessage(outlookAnswer), now, outlookTimes...)
	for _, key := range []string{"atLocal", "asOfLocal", "expectedEndAtLocal", "expectedStartAtLocal", "holdsPlaceUntilLocal", "fromLocal", "untilLocal"} {
		if !strings.Contains(text, `"`+key+`":"`) {
			t.Errorf("no %s in %s", key, text)
		}
	}
}
