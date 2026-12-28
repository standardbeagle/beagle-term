package main

import (
	"bytes"
	"encoding/json"
	"strings"
	"testing"
	"time"
)

const accountsAnswer = `{"at":1766500000000,"available":true,"accounts":[
 {"id":"claude:1","provider":"claude","name":"alice\u001b[2J","state":"ok","asOf":1766499990000,"leftPct":30.4,"refillsAt":1766680000000,
  "emptyFrom":1766536000000,"emptyUntil":1766572000000,"emptyLimit":"week",
  "limits":[{"name":"5h","leftPct":80,"refillsAt":1766503600000},{"name":"week","leftPct":30.4,"refillsAt":1766680000000}]},
 {"id":"codex:1","provider":"codex","name":"carol","state":"ok","asOf":1766499990000,"leftPct":9,"emptyFrom":1766536000000,"limits":[{"name":"week","leftPct":9}]},
 {"id":"claude:2","provider":"claude","name":"bob","state":"old","asOf":1766400000000,"leftPct":0,"refillsAt":1766450000000,"limits":[{"name":"week","leftPct":0,"refillsAt":1766450000000}]},
 {"id":"claude:3","provider":"claude","name":"dave","state":"unknown","limits":[]}]}`

func TestAccounts_SaysWhatIsLeftAndUntilWhen(t *testing.T) {
	c := &fakeCaller{answers: map[string][]string{"accounts.outlook": {accountsAnswer}}}
	var out, errOut bytes.Buffer
	if code := runAccounts(c, nil, &out, &errOut); code != 0 {
		t.Fatalf("exit %d: %s", code, errOut.String())
	}
	now := time.UnixMilli(1766500000000)
	at := func(ms int64) string { return clockText(time.UnixMilli(ms), now) }
	for _, want := range []string{
		"30% left, fills up " + at(1766680000000) + ", the week limit is likely to run out between " + at(1766536000000) + " and " + at(1766572000000) + "\n",
		"  5h: 80% left, fills up " + at(1766503600000),
		"codex carol: 9% left, may run out from " + at(1766536000000) + "\n",
		"claude bob: 0% left, should have filled up " + at(1766450000000) + " (last known, read " + at(1766400000000) + ")",
		"claude dave: what it has left is unknown",
	} {
		if !strings.Contains(out.String(), want) {
			t.Errorf("output lacks %q:\n%s", want, out.String())
		}
	}
	if strings.Contains(out.String(), "\x1b") {
		t.Error("a name's control characters reached the terminal")
	}
}

func TestAccounts_WithNothingToReadThemSaysSo(t *testing.T) {
	c := &fakeCaller{answers: map[string][]string{"accounts.outlook": {`{"at":1766500000000,"available":false,"accounts":[],"text":"Nothing here reads limits"}`}}}
	var out, errOut bytes.Buffer
	if code := runAccounts(c, nil, &out, &errOut); code != 0 || out.String() != "Nothing here reads limits\n" {
		t.Errorf("exit %d: %q", code, out.String())
	}
	if code := runAccounts(c, []string{"extra"}, &out, &errOut); code != 1 {
		t.Error("an unknown argument was accepted")
	}
}

func TestAccountOutlook_GivesEveryTimeInTheReadersZone(t *testing.T) {
	text := withLocalTimes(json.RawMessage(accountsAnswer), time.UnixMilli(1766500000000), accountTimes...)
	for _, key := range accountTimes {
		if !strings.Contains(text, `"`+key+`Local":"`) {
			t.Errorf("no %sLocal in %s", key, text)
		}
	}
}
