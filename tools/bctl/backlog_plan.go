package main

import (
	"bytes"
	"encoding/json"
	"errors"
	"fmt"
	"io"
	"strconv"
	"strings"
	"text/tabwriter"
	"time"
)

// takeMove takes the flags that say where a backlog item goes. Nil without any of them. --rank with --priority is the
// exact place an earlier move's undo names, good only while the item is still at --from.
func takeMove(flags []string) (map[string]any, []string, error) {
	before, rest := takeStringFlag(flags, "--before")
	priority, rest := takeStringFlag(rest, "--priority")
	rank, rest := takeStringFlag(rest, "--rank")
	from, rest := takeStringFlag(rest, "--from")
	top, bottom := hasFlag(rest, "--top"), hasFlag(rest, "--bottom")
	rest = dropFlag(dropFlag(rest, "--top"), "--bottom")
	params := map[string]any{}
	picked := 0
	if before != "" {
		params["beforeId"] = before
		picked++
	}
	if top {
		params["position"] = "top"
		picked++
	}
	if bottom {
		params["position"] = "bottom"
		picked++
	}
	if rank != "" || from != "" {
		fromPriority, fromRank, _ := strings.Cut(from, ":")
		_, err := strconv.ParseFloat(rank, 64)
		_, fromErr := strconv.ParseFloat(fromRank, 64)
		if err != nil || fromErr != nil || priority == "" || fromPriority == "" {
			return nil, rest, errors.New("--rank is a number, with --priority and --from PRIORITY:RANK")
		}
		params["rank"] = json.Number(rank)
		params["from"] = map[string]any{"priority": fromPriority, "rank": json.Number(fromRank)}
		picked++
	}
	if picked == 0 && priority == "" {
		return nil, rest, nil
	}
	if picked != 1 {
		return nil, rest, errors.New("one of --before, --top, --bottom and --rank")
	}
	if priority != "" {
		params["priority"] = backlogPriority(priority)
	}
	return params, rest, nil
}

// undoLine is the command that puts a moved item back; empty from a session server that does not say.
func undoLine(raw json.RawMessage, host string) string {
	var r struct {
		Undo *struct {
			ID       string      `json:"id"`
			Priority string      `json:"priority"`
			Rank     json.Number `json:"rank"`
			From     struct {
				Priority string      `json:"priority"`
				Rank     json.Number `json:"rank"`
			} `json:"from"`
		} `json:"undo"`
	}
	if json.Unmarshal(raw, &r) != nil || r.Undo == nil || r.Undo.Rank == "" {
		return ""
	}
	on := ""
	if host != "" {
		on = " --host " + host
	}
	return fmt.Sprintf("undo: bctl backlog move %s --priority %s --rank %s --from %s:%s%s\n", r.Undo.ID, r.Undo.Priority, r.Undo.Rank,
		r.Undo.From.Priority, r.Undo.From.Rank, on)
}

// backlogPriority is a priority by its name here: other trackers say medium for normal.
func backlogPriority(told string) string {
	if told == "medium" {
		return "normal"
	}
	return told
}

// priorityIgnored says so when a session server from before moves took a priority left the item's as it was.
func priorityIgnored(raw json.RawMessage, asked any) string {
	var r struct {
		Item struct {
			Priority string `json:"priority"`
		} `json:"item"`
	}
	if asked == nil || json.Unmarshal(raw, &r) != nil || r.Item.Priority == "" || r.Item.Priority == asked {
		return ""
	}
	return fmt.Sprintf("the priority is still %s: this session server is too old to change it with a move\n", r.Item.Priority)
}

// usualRow is what the measured runs of an agent took, which the plan's times come from.
type usualRow struct {
	Project           string   `json:"project"`
	Agent             string   `json:"agent"`
	Scope             string   `json:"scope"`
	Runs              int      `json:"runs"`
	HalfSeconds       float64  `json:"halfSeconds"`
	MostSeconds       float64  `json:"mostSeconds"`
	WaitedHalfSeconds *float64 `json:"waitedHalfSeconds"`
}

func (u usualRow) text(name string) string {
	in := "here"
	if u.Scope != "project" {
		in = "in every project on this host (too few in this one)"
	}
	took := func(seconds float64) string { return ageText(time.Duration(seconds * float64(time.Second))) }
	line := fmt.Sprintf("%s: %d %s runs measured %s: half took up to %s, 8 in 10 up to %s", name, u.Runs, u.Agent, in, took(u.HalfSeconds), took(u.MostSeconds))
	if u.WaitedHalfSeconds != nil && *u.WaitedHalfSeconds >= 60 {
		line += fmt.Sprintf("; half waited %s or more for you", took(*u.WaitedHalfSeconds))
	}
	return line
}

type planRange struct {
	HalfBy *int64 `json:"halfBy"`
	MostBy *int64 `json:"mostBy"`
}

type planRow struct {
	ID          string     `json:"id"`
	Project     string     `json:"project"`
	ProjectName string     `json:"projectName"`
	Title       string     `json:"title"`
	Place       *int       `json:"place"`
	Starts      *planRange `json:"starts"`
	Ends        *planRange `json:"ends"`
	Unknown     string     `json:"unknown"`
	Effect      string     `json:"effect"`
	Was         *struct {
		Place  *int       `json:"place"`
		Starts *planRange `json:"starts"`
	} `json:"was"`
}

var planUnknown = map[string]string{
	"paused":               "paused",
	"no-basis":             "no basis yet",
	"longer-than-measured": "longer than nearly every run measured here",
	"no-place":             "no place seen to come free",
}

// text is a range in the reader's own time; without one, why it is missing.
func (r *planRange) text(now time.Time, missing string) string {
	if r == nil || r.HalfBy == nil {
		return missing
	}
	half := time.UnixMilli(*r.HalfBy)
	if !half.After(now.Add(time.Minute)) && r.MostBy != nil && *r.MostBy == *r.HalfBy {
		return "now"
	}
	if r.MostBy == nil {
		return "half by " + clockText(half, now) + ", then unknown"
	}
	return "half by " + clockText(half, now) + ", 8 in 10 by " + clockText(time.UnixMilli(*r.MostBy), now)
}

func renderBacklogPlan(raw json.RawMessage, now time.Time, out io.Writer) int {
	var p struct {
		Items             []planRow  `json:"items"`
		AffectedElsewhere int        `json:"affectedElsewhere"`
		Usual             []usualRow `json:"usual"`
		Assumptions       []string   `json:"assumptions"`
	}
	_ = json.Unmarshal(raw, &p)
	if len(p.Items) == 0 {
		fmt.Fprintln(out, "Nothing is queued or running")
	}
	names := map[string]string{}
	tw := tabwriter.NewWriter(out, 0, 4, 2, ' ', 0)
	for _, r := range p.Items {
		place := "-"
		if r.Place != nil {
			place = fmt.Sprint(*r.Place)
		}
		missing := planUnknown[r.Unknown]
		if missing == "" {
			missing = "unknown"
		}
		starts := "running"
		switch {
		case r.Place != nil:
			starts = "starts " + r.Starts.text(now, missing)
		case r.Unknown == "paused":
			starts = "paused"
		}
		ends := "ends " + r.Ends.text(now, missing)
		if r.Unknown == "paused" {
			ends = ""
		}
		change := ""
		if r.Effect != "" && r.Was != nil {
			change = r.Effect
			if r.Was.Starts != nil && r.Was.Starts.HalfBy != nil {
				change += ", was " + r.Was.Starts.text(now, "")
			} else if r.Was.Place != nil {
				change += fmt.Sprintf(", was number %d", *r.Was.Place)
			}
		}
		name := r.ProjectName
		if name == "" {
			name = r.Project
		}
		names[r.Project] = stripControl(name)
		cells := []string{place, stripControl(name), r.ID, truncateRunes(stripControl(r.Title), 40), starts, ends, change}
		fmt.Fprintln(tw, strings.TrimRight(strings.Join(cells, "\t"), "\t"))
	}
	tw.Flush()
	if p.AffectedElsewhere > 0 {
		fmt.Fprintf(out, "The move also changes %d in other projects (leave out --project to see them)\n", p.AffectedElsewhere)
	}
	if len(p.Usual) > 0 {
		fmt.Fprintln(out, "\nMeasured on earlier runs:")
		for _, u := range p.Usual {
			fmt.Fprintln(out, "  "+u.text(names[u.Project]))
		}
	}
	if len(p.Assumptions) > 0 {
		fmt.Fprintln(out, "\nThis assumes:")
		for _, a := range p.Assumptions {
			fmt.Fprintln(out, "  "+stripControl(a))
		}
	}
	return 0
}

// withLocalTimes gives every time under the named keys its text in this computer's zone, for a reader that cannot turn epoch
// milliseconds into one.
func withLocalTimes(raw json.RawMessage, now time.Time, keys ...string) string {
	var p any
	dec := json.NewDecoder(bytes.NewReader(raw))
	dec.UseNumber()
	if dec.Decode(&p) != nil {
		return string(raw)
	}
	var walk func(v any)
	walk = func(v any) {
		switch v := v.(type) {
		case []any:
			for _, e := range v {
				walk(e)
			}
		case map[string]any:
			for _, key := range keys {
				if n, ok := v[key].(json.Number); ok {
					if ms, err := n.Int64(); err == nil {
						v[key+"Local"] = clockText(time.UnixMilli(ms), now)
					}
				}
			}
			for _, e := range v {
				walk(e)
			}
		}
	}
	walk(p)
	text, err := json.Marshal(p)
	if err != nil {
		return string(raw)
	}
	return string(text)
}
