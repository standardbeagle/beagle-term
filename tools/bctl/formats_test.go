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
		Links []struct {
			Href string
			At   *time.Time
		}
	}
	if err := json.Unmarshal(raw, &v); err != nil || len(v.Cases) == 0 {
		t.Fatalf("no cases: %v", err)
	}
	for _, l := range v.Links {
		at, ok := linkedInstant(l.Href)
		if ok != (l.At != nil) || ok && !at.Equal(*l.At) {
			t.Errorf("%s: got %v %v, want %v", l.Href, at, ok, l.At)
		}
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

func TestFormatsWithoutDaemonAreTheTerminalsThenTheHosts(t *testing.T) {
	env := map[string]string{"BEAGLE_LOCALE": "en-IN", "BEAGLE_TIME_ZONE": "Asia/Kolkata", "BEAGLE_HOUR_CYCLE": "h12"}
	at := time.Date(2026, 12, 21, 19, 55, 0, 0, time.UTC)
	if got := formatsWithoutDaemon(func(k string) string { return env[k] }).time(at); got != "1:25 AM" {
		t.Errorf("terminal's: %q", got)
	}
	for _, zone := range []string{"", "Nowhere/Else"} {
		env["BEAGLE_TIME_ZONE"] = zone
		if got, want := formatsWithoutDaemon(func(k string) string { return env[k] }).in(at), at.Local(); got.Format("15:04") != want.Format("15:04") {
			t.Errorf("zone %q: %s, want the host's %s", zone, got, want)
		}
	}
}

func TestListsSayTimesInTheUsersZone(t *testing.T) {
	was := userFormats
	t.Cleanup(func() { userFormats = was })
	userFormats = func() viewerFormats { return viewerFormats{TimeZone: "Asia/Kolkata", HourCycle: "h23"} }
	now := time.Date(2026, 12, 21, 20, 0, 0, 0, time.UTC)
	if got := noticeWhen("2026-12-10T19:55:00Z", now); got != "2026-12-11" {
		t.Errorf("notice list: %q", got)
	}
	if got := localTimes("Resets [19:55 UTC](time:2026-12-21T19:55:00Z), [then](time:soon) or [docs](https://x.y)", now); got != "Resets 01:25, then or [docs](https://x.y)" {
		t.Errorf("time link: %q", got)
	}
	if got := shortDate("2026-12-10T19:55:00Z"); got != "2026-12-11" {
		t.Errorf("recovery key: %q", got)
	}
}

func TestFormatsACalendarDayIsNotMovedByAZone(t *testing.T) {
	for _, c := range []struct {
		date     string
		withYear bool
		want     string
	}{
		{"2026-12-03", false, "Thu 3 Dec"},
		{"2025-12-04", true, "Thu 4 Dec 2025"},
		{"soon", true, "soon"},
	} {
		if got := calendarDay(c.date, c.withYear); got != c.want {
			t.Errorf("%s: got %q, want %q", c.date, got, c.want)
		}
	}
}
