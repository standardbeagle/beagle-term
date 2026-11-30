package main

import (
	"bytes"
	"strings"
	"testing"
)

func TestTag_SendsAddRemoveClear_AndPrintsTheResultingSet(t *testing.T) {
	f := &fakeEvents{reply: map[string]string{"process.tag": `{"processId":"p1","tags":["role:lead","solo"]}`}}
	var out, errOut bytes.Buffer
	if code := runTag(f, []string{"p1", "role:lead", "solo", "--remove", "team:x", "--clear"}, &out, &errOut); code != 0 {
		t.Fatalf("exit %d: %s", code, errOut.String())
	}
	p := f.params[0]
	if f.calls[0] != "process.tag" || p["processId"] != "p1" || p["clear"] != true ||
		len(p["add"].([]any)) != 2 || p["remove"].([]any)[0] != "team:x" {
		t.Fatalf("params %v", p)
	}
	if strings.TrimSpace(out.String()) != "role:lead solo" {
		t.Fatalf("out %q", out.String())
	}
}

func TestTag_APaneIsATarget_AndAStrayFlagIsRefused(t *testing.T) {
	f := &fakeEvents{}
	var out, errOut bytes.Buffer
	if code := runTag(f, []string{"%3"}, &out, &errOut); code != 0 || f.params[0]["target"] != "%3" || f.params[0]["add"] != nil {
		t.Fatalf("exit %d params %v", code, f.params)
	}
	if code := runTag(f, []string{"p1", "--colour"}, &out, &errOut); code != 1 {
		t.Fatal("an unknown flag was sent as a tag")
	}
}

func TestOpStart_TakesRepeatedTags(t *testing.T) {
	opts, err := parseStartArgs([]string{"--tag", "team:x", "--tag=role:tester", "--", "make"})
	if err != nil || len(opts.tags) != 2 || opts.tags[1] != "role:tester" {
		t.Fatalf("%+v %v", opts, err)
	}
}
