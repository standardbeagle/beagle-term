package main

import (
	"encoding/json"
	"errors"
	"fmt"
	"io"
	"strings"
	"text/tabwriter"
	"time"
)

// takeMove takes the flags that say where a backlog item goes. Nil without any of them.
func takeMove(flags []string) (map[string]any, []string, error) {
	before, rest := takeStringFlag(flags, "--before")
	priority, rest := takeStringFlag(rest, "--priority")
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
	if picked == 0 && priority == "" {
		return nil, rest, nil
	}
	if picked != 1 {
		return nil, rest, errors.New("one of --before, --top and --bottom")
	}
	if priority != "" {
		params["priority"] = priority
	}
	return params, rest, nil
}

// undoLine is the command that puts a moved item back; empty from a session server that does not say.
func undoLine(raw json.RawMessage) string {
	var r struct {
		Undo *struct {
			ID, BeforeID, Position, Priority string
		} `json:"undo"`
	}
	if json.Unmarshal(raw, &r) != nil || r.Undo == nil {
		return ""
	}
	u := r.Undo
	if u.BeforeID != "" {
		return fmt.Sprintf("undo: bctl backlog move %s --before %s\n", u.ID, u.BeforeID)
	}
	return fmt.Sprintf("undo: bctl backlog move %s --%s --priority %s\n", u.ID, u.Position, u.Priority)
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
	"longer-than-measured": "longer than any run measured here",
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
		Items             []planRow `json:"items"`
		AffectedElsewhere int       `json:"affectedElsewhere"`
		Assumptions       []string  `json:"assumptions"`
	}
	_ = json.Unmarshal(raw, &p)
	if len(p.Items) == 0 {
		fmt.Fprintln(out, "Nothing is queued or running")
	}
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
		cells := []string{place, stripControl(name), r.ID, truncateRunes(stripControl(r.Title), 40), starts, ends, change}
		fmt.Fprintln(tw, strings.TrimRight(strings.Join(cells, "\t"), "\t"))
	}
	tw.Flush()
	if p.AffectedElsewhere > 0 {
		fmt.Fprintf(out, "The move also changes %d in other projects (leave out --project to see them)\n", p.AffectedElsewhere)
	}
	if len(p.Assumptions) > 0 {
		fmt.Fprintln(out, "\nThis assumes:")
		for _, a := range p.Assumptions {
			fmt.Fprintln(out, "  "+stripControl(a))
		}
	}
	return 0
}
