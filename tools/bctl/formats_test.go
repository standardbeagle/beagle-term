package main

import (
	"encoding/json"
	"os"
	"strings"
	"testing"
	"time"
)

func TestFormatsVectors(t *testing.T) {
	raw, err := os.ReadFile("../../tests/fixtures/formats-vectors.json")
	if err != nil {
		t.Fatal(err)
	}
	var v struct {
		Cases []struct {
			Name, Locale, TimeZone, HourCycle, Time, Clock, ZoneLabel string
			At, Now                                                   time.Time
		}
	}
	if err := json.Unmarshal(raw, &v); err != nil || len(v.Cases) == 0 {
		t.Fatalf("no cases: %v", err)
	}
	for _, c := range v.Cases {
		f := viewerFormats{Locale: c.Locale, TimeZone: c.TimeZone, HourCycle: c.HourCycle}
		if got := f.time(c.At); got != c.Time {
			t.Errorf("%s: time %q, want %q", c.Name, got, c.Time)
		}
		if got := f.clock(c.At, c.Now); got != c.Clock {
			t.Errorf("%s: clock %q, want %q", c.Name, got, c.Clock)
		}
		if got := f.zoneLabel(c.At); got != c.ZoneLabel {
			t.Errorf("%s: zone %q, want %q", c.Name, got, c.ZoneLabel)
		}
	}
}

func TestFormatsSixDaysAwayCarriesItsDate(t *testing.T) {
	f := viewerFormats{TimeZone: "America/Chicago", HourCycle: "h12"}
	now := time.Date(2026, 12, 21, 12, 0, 0, 0, time.UTC)
	if got := f.clock(now.Add(7*24*time.Hour), now); got != "Mon 28 Dec 6:00 AM" {
		t.Errorf("got %q", got)
	}
}

func TestFormatsSaysWhoseTheyAre(t *testing.T) {
	var b strings.Builder
	now := time.Date(2026, 12, 21, 19, 55, 0, 0, time.UTC)
	if err := formatFormats(&b, json.RawMessage(`{"locale":"en-GB","timeZone":"Asia/Kolkata","hourCycle":"h23","firstDay":1,"source":"stale","at":"2026-12-21T19:00:00Z"}`), now); err != nil {
		t.Fatal(err)
	}
	for _, want := range []string{"Asia/Kolkata (UTC+5:30)", "24-hour, now 01:25", "starts on Monday", "the last window that was connected"} {
		if !strings.Contains(b.String(), want) {
			t.Errorf("missing %q in\n%s", want, b.String())
		}
	}
}
