package main

import (
	"encoding/json"
	"fmt"
	"io"
	"os"
	"strings"
	"time"
	_ "time/tzdata" // Windows and minimal containers have no zone database.
)

// The one place bctl turns an instant into words for a person. How they read it — locale, zone, clock — is what their
// window reported to the session server (formats.get; ViewerFormatsBook.cs has the rule). --json output keeps ISO 8601 UTC.
// Twins: ViewerFormats.cs and the window's formats.svelte.ts; tests/fixtures/formats-vectors.json holds them together.
// Go has no locale data, so weekday and month names are English here; the zone and the clock are the user's.

const formatsUsage = `usage: bctl formats [--json]

How the user reads dates and times, as their BeagleTerm window reported it: locale, time zone, 12- or 24-hour clock and
first day of the week. Use it for text you write for them; keep ISO 8601 UTC in files, logs and data.

source says where it comes from: window (one is connected), stale (the last one that was) or host (none ever: this
host's own). A terminal also has BEAGLE_LOCALE, BEAGLE_TIME_ZONE and BEAGLE_HOUR_CYCLE, as they were when it opened;
a program that runs for long asks here again.`

type viewerFormats struct {
	Locale    string     `json:"locale"`
	TimeZone  string     `json:"timeZone"`
	HourCycle string     `json:"hourCycle"` // h12 | h23
	FirstDay  int        `json:"firstDay"`  // 1 Monday … 7 Sunday
	Source    string     `json:"source"`
	At        *time.Time `json:"at"`
}

func (f viewerFormats) in(at time.Time) time.Time {
	zone, err := time.LoadLocation(f.TimeZone)
	if err != nil {
		zone = time.UTC
	}
	return at.In(zone)
}

func (f viewerFormats) time(at time.Time) string {
	if f.HourCycle == "h12" {
		return f.in(at).Format("3:04 PM")
	}
	return f.in(at).Format("15:04")
}

// clock is the time alone while it is today for the user, else with the weekday, and with the date from six days away,
// where a weekday alone names the wrong week.
func (f viewerFormats) clock(at, now time.Time) string {
	there, today := f.in(at), f.in(now)
	if there.Year() == today.Year() && there.YearDay() == today.YearDay() {
		return f.time(at)
	}
	if at.Sub(now).Abs() >= 6*24*time.Hour {
		return there.Format("Mon 2 Jan ") + f.time(at)
	}
	return there.Format("Mon ") + f.time(at)
}

// zoneLabel is the offset at that instant: "UTC-6", "UTC+5:30".
func (f viewerFormats) zoneLabel(at time.Time) string {
	_, s := f.in(at).Zone()
	if s == 0 {
		return "UTC"
	}
	sign := "+"
	if s < 0 {
		sign, s = "-", -s
	}
	label := fmt.Sprintf("UTC%s%d", sign, s/3600)
	if m := s % 3600 / 60; m != 0 {
		label += fmt.Sprintf(":%02d", m)
	}
	return label
}

func formatFormats(w io.Writer, raw json.RawMessage, now time.Time) error {
	var f viewerFormats
	if err := json.Unmarshal(raw, &f); err != nil {
		return err
	}
	clock, days := "24-hour", []string{"Monday", "Tuesday", "Wednesday", "Thursday", "Friday", "Saturday", "Sunday"}
	if f.HourCycle == "h12" {
		clock = "12-hour"
	}
	first := "?"
	if f.FirstDay >= 1 && f.FirstDay <= 7 {
		first = days[f.FirstDay-1]
	}
	from := map[string]string{
		"window": "the window in use",
		"stale":  "the last window that was connected",
		"host":   "this host: no window has reported yet",
	}[f.Source]
	if from == "" {
		from = f.Source
	}
	fmt.Fprintf(w, "locale:     %s\ntime zone:  %s (%s)\nclock:      %s, now %s\nweek:       starts on %s\nfrom:       %s\n",
		f.Locale, f.TimeZone, f.zoneLabel(now), clock, f.time(now), first, from)
	return nil
}

func cmdFormats(args []string) {
	asJSON := false
	for _, a := range args {
		switch a {
		case "--json":
			asJSON = true
		case "-h", "--help", "help":
			fmt.Println(formatsUsage)
			return
		default:
			fatal("unknown argument " + a + "\n" + formatsUsage)
		}
	}
	c, err := ConnectDaemon()
	if err != nil {
		fatal(err.Error())
	}
	defer c.Close()
	r, err := c.Call("formats.get", map[string]any{})
	if err != nil {
		if strings.Contains(err.Error(), "Method not found") {
			fatal("this host's session server is older than bctl formats; it is updated with the next deploy")
		}
		fatal(err.Error())
	}
	if asJSON {
		os.Stdout.Write(r)
		fmt.Println()
		return
	}
	if err := formatFormats(os.Stdout, r, time.Now()); err != nil {
		fatal(err.Error())
	}
}

func formatsMCPTool() mcpTool {
	return mcpTool{
		Name: "user_formats",
		Description: "How the user reads dates and times: locale, IANA time zone, hourCycle (h12 or h23), firstDay (1 Monday to 7 Sunday), " +
			"and whether it comes from a connected window (window), the last one (stale) or this host (host). Use it before writing a time " +
			"for the user: say it in their zone, never in UTC. Data, logs and files stay ISO 8601 UTC.",
		InputSchema: map[string]any{"type": "object", "properties": map[string]any{}},
		Annotations: readOnly,
		handler: func(s *mcpServer, a map[string]any) (string, error) {
			return s.withClient(map[string]any{}, func(c *Client) (string, error) {
				r, err := c.Call("formats.get", map[string]any{})
				return string(r), err
			})
		},
	}
}
