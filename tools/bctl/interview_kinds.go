package main

import (
	"errors"
	"fmt"
	"math"
	"strconv"
	"strings"
)

// The interview kinds that carry their own structure rather than options: a state chart to confirm or
// correct, a decision tree to walk, a chart to react to, and a sketch (with voice) to draw. Each has a
// normalizer, run when the agent asks (a mistake is an error to the agent now), and a resolver, run
// when the user answers (the page's ids become the agent's labels; anything that does not name a part
// of the question is dropped).

const (
	maxChartStates     = 16
	maxChartArrows     = 20
	maxCorrections     = 40
	maxTreeNodes       = 40
	maxTreeDepth       = 6
	maxTreeBranches    = 8
	maxReactSeries     = 6
	maxReactCategories = 40
	maxAnnotations     = 20
	maxAnnotationNote  = 1000
)

// labelled reads an entry that is a bare label or {id, label, ...}; a bare label gets `prefix<n>`.
func labelled(v any, n int, prefix string) (map[string]any, error) {
	var m map[string]any
	switch x := v.(type) {
	case string:
		m = map[string]any{"label": x}
	case map[string]any:
		m = cloneMap(x)
	default:
		return nil, fmt.Errorf("entry %d must be a label or {id, label}", n)
	}
	id, _ := m["id"].(string)
	if id == "" {
		id = fmt.Sprintf("%s%d", prefix, n)
		m["id"] = id
	}
	if !interviewIDRe.MatchString(id) {
		return nil, fmt.Errorf("id %q: letters, digits and - _ . :", id)
	}
	l, _ := m["label"].(string)
	if strings.TrimSpace(l) == "" {
		return nil, fmt.Errorf("%q needs a label", id)
	}
	m["label"] = clip(l, maxInterviewLabel)
	if d, ok := m["detail"].(string); ok {
		m["detail"] = clip(d, maxInterviewText)
	}
	return m, nil
}

// ---- statechart -------------------------------------------------------------------------------

// normalizeStatechart checks a lifecycle the user is to confirm: 2-16 states, 1-20 arrows between
// them. An arrow's from/to may name a state by id or by its label; `breaks` / `mayBreak` mark an arrow
// that breaks something (a string says what, true says only that it does).
func normalizeStatechart(q map[string]any) error {
	rawStates, _ := q["states"].([]any)
	if len(rawStates) < 2 || len(rawStates) > maxChartStates {
		return fmt.Errorf("a statechart needs 2 to %d states", maxChartStates)
	}
	ids := map[string]bool{}
	byLabel := map[string]string{}
	states := make([]any, 0, len(rawStates))
	for j, s := range rawStates {
		m, err := labelled(s, j+1, "s")
		if err != nil {
			return fmt.Errorf("state %v", err)
		}
		id := m["id"].(string)
		if ids[id] {
			return fmt.Errorf("state id %q is used twice", id)
		}
		ids[id] = true
		byLabel[strings.ToLower(m["label"].(string))] = id
		for _, k := range []string{"initial", "final"} {
			if b, _ := m[k].(bool); !b {
				delete(m, k)
			}
		}
		states = append(states, m)
	}
	rawArrows, _ := q["arrows"].([]any)
	if len(rawArrows) < 1 || len(rawArrows) > maxChartArrows {
		return fmt.Errorf("a statechart needs 1 to %d arrows; split a bigger lifecycle into parts", maxChartArrows)
	}
	arrowIDs := map[string]bool{}
	arrows := make([]any, 0, len(rawArrows))
	for j, a := range rawArrows {
		am, ok := a.(map[string]any)
		if !ok {
			return fmt.Errorf("arrow %d must be {from, to, label?}", j+1)
		}
		am = cloneMap(am)
		id, _ := am["id"].(string)
		if id == "" {
			id = fmt.Sprintf("a%d", j+1)
			am["id"] = id
		}
		if !interviewIDRe.MatchString(id) || arrowIDs[id] {
			return fmt.Errorf("arrow id %q must be unique, letters, digits and - _ . :", id)
		}
		arrowIDs[id] = true
		for _, end := range []string{"from", "to"} {
			s, _ := am[end].(string)
			if !ids[s] {
				if byID, ok := byLabel[strings.ToLower(strings.TrimSpace(s))]; ok {
					s = byID
				} else {
					return fmt.Errorf("arrow %q: %s %q is not one of the states", id, end, s)
				}
			}
			am[end] = s
		}
		if l, ok := am["label"].(string); ok {
			am["label"] = clip(l, maxInterviewLabel)
		} else {
			delete(am, "label")
		}
		for _, k := range []string{"breaks", "mayBreak"} {
			switch v := am[k].(type) {
			case string:
				if strings.TrimSpace(v) == "" {
					delete(am, k)
				} else {
					am[k] = clip(v, maxInterviewLabel)
				}
			case bool:
				if !v {
					delete(am, k)
				}
			default:
				delete(am, k)
			}
		}
		arrows = append(arrows, am)
	}
	q["states"], q["arrows"] = states, arrows
	return nil
}

func chartParts(q map[string]any) (states, arrows map[string]map[string]any, stateLabel func(string) string) {
	states, arrows = map[string]map[string]any{}, map[string]map[string]any{}
	sl, _ := q["states"].([]any)
	for _, s := range sl {
		if m, _ := s.(map[string]any); m != nil {
			id, _ := m["id"].(string)
			states[id] = m
		}
	}
	al, _ := q["arrows"].([]any)
	for _, a := range al {
		if m, _ := a.(map[string]any); m != nil {
			id, _ := m["id"].(string)
			arrows[id] = m
		}
	}
	stateLabel = func(id string) string {
		l, _ := states[id]["label"].(string)
		return l
	}
	return
}

func arrowText(a map[string]any, stateLabel func(string) string) string {
	from, _ := a["from"].(string)
	to, _ := a["to"].(string)
	s := stateLabel(from) + " → " + stateLabel(to)
	if l, _ := a["label"].(string); l != "" {
		s += " (" + l + ")"
	}
	return s
}

// resolveStatechart reads {confirmed} or {corrections: [...]}: rename / remove a state or arrow, add
// an arrow between two states, or flag one as wrong with a note. Corrections naming nothing are dropped.
func resolveStatechart(q, a, res map[string]any) string {
	states, arrows, stateLabel := chartParts(q)
	var out []any
	var said []string
	raw, _ := a["corrections"].([]any)
	for _, r := range raw {
		if len(out) >= maxCorrections {
			break
		}
		m, _ := r.(map[string]any)
		op, _ := m["op"].(string)
		target, _ := m["target"].(string)
		id, _ := m["id"].(string)
		var what string
		if op != "add" {
			switch {
			case target == "state" && states[id] != nil:
				what = "state " + stateLabel(id)
			case target == "arrow" && arrows[id] != nil:
				what = "arrow " + arrowText(arrows[id], stateLabel)
			default:
				continue
			}
		}
		c := map[string]any{"op": op}
		switch op {
		case "rename":
			to, _ := m["to"].(string)
			to = strings.TrimSpace(clip(to, maxInterviewLabel))
			if to == "" {
				continue
			}
			c["target"], c["id"], c["what"], c["to"] = target, id, what, to
			said = append(said, fmt.Sprintf("rename %s to %q", what, to))
		case "remove":
			c["target"], c["id"], c["what"] = target, id, what
			said = append(said, "remove "+what)
		case "wrong":
			note, _ := m["note"].(string)
			note = strings.TrimSpace(clip(note, maxAnnotationNote))
			c["target"], c["id"], c["what"] = target, id, what
			line := what + " is wrong"
			if note != "" {
				c["note"] = note
				line += ": " + note
			}
			said = append(said, line)
		case "add":
			from, _ := m["from"].(string)
			to, _ := m["to"].(string)
			if states[from] == nil || states[to] == nil {
				continue
			}
			label, _ := m["label"].(string)
			label = strings.TrimSpace(clip(label, maxInterviewLabel))
			c["from"], c["to"] = from, to
			what = stateLabel(from) + " → " + stateLabel(to)
			if label != "" {
				c["label"] = label
				what += " (" + label + ")"
			}
			c["what"] = what
			said = append(said, "add arrow "+what)
		default:
			continue
		}
		out = append(out, c)
	}
	if len(out) > 0 {
		res["confirmed"], res["corrections"] = false, out
		return "corrected: " + strings.Join(said, "; ")
	}
	if a["confirmed"] == true {
		res["confirmed"] = true
		return "confirmed as drawn"
	}
	return ""
}

// ---- tree -------------------------------------------------------------------------------------

// normalizeTree checks a decision tree the user walks: each node a question with 2-8 branches, a
// branch either leading to the next node (`next`) or ending (`outcome`). At most 40 nodes, 6 deep. A
// branch marked recommended (or a node's `recommended: "<branch id>"`) is the recommendation at its
// node; the question's `recommended` becomes the path that follows them from the root. A node-level
// value that names no branch is an error, never dropped: the agent meant something by it.
func normalizeTree(q map[string]any) error {
	root, ok := q["tree"].(map[string]any)
	if !ok {
		return errors.New("a tree question needs tree: {title, branches: [{label, next? | outcome?}]}")
	}
	count := 0
	nodeIDs := map[string]bool{}
	var norm func(raw map[string]any, depth int) (map[string]any, []any, error)
	norm = func(raw map[string]any, depth int) (map[string]any, []any, error) {
		if depth > maxTreeDepth {
			return nil, nil, fmt.Errorf("the tree is deeper than %d questions; ask the rest in the next round", maxTreeDepth)
		}
		count++
		if count > maxTreeNodes {
			return nil, nil, fmt.Errorf("the tree has more than %d questions", maxTreeNodes)
		}
		n := cloneMap(raw)
		id, _ := n["id"].(string)
		if id == "" {
			id = fmt.Sprintf("n%d", count)
			n["id"] = id
		}
		if !interviewIDRe.MatchString(id) || nodeIDs[id] {
			return nil, nil, fmt.Errorf("tree node id %q must be unique, letters, digits and - _ . :", id)
		}
		nodeIDs[id] = true
		title, _ := n["title"].(string)
		if title == "" {
			title, _ = n["question"].(string)
			delete(n, "question")
		}
		if strings.TrimSpace(title) == "" {
			return nil, nil, fmt.Errorf("tree node %q needs a title (its question)", id)
		}
		n["title"] = clip(title, maxInterviewText)
		if b, ok := n["body"].(string); ok {
			n["body"] = clip(b, maxInterviewText)
		}
		rawB, _ := n["branches"].([]any)
		if len(rawB) < 2 || len(rawB) > maxTreeBranches {
			return nil, nil, fmt.Errorf("tree node %q needs 2 to %d branches", id, maxTreeBranches)
		}
		nodeRec, _ := n["recommended"].(string)
		if v, has := n["recommended"]; has && v != nil && nodeRec == "" {
			return nil, nil, fmt.Errorf("tree node %q: recommended must be one of its branch ids", id)
		}
		delete(n, "recommended")
		seen := map[string]bool{}
		branches := make([]any, 0, len(rawB))
		var recPath []any
		for j, rb := range rawB {
			b, err := labelled(rb, j+1, "b")
			if err != nil {
				return nil, nil, fmt.Errorf("tree node %q: branch %v", id, err)
			}
			bid := b["id"].(string)
			if seen[bid] {
				return nil, nil, fmt.Errorf("tree node %q: branch id %q is used twice", id, bid)
			}
			seen[bid] = true
			if o, ok := b["outcome"].(string); ok {
				b["outcome"] = clip(o, maxInterviewText)
			} else {
				delete(b, "outcome")
			}
			var childRec []any
			if nx, has := b["next"]; has && nx != nil {
				nm, ok := nx.(map[string]any)
				if !ok {
					return nil, nil, fmt.Errorf("tree node %q: branch %q's next must be a node", id, bid)
				}
				child, cr, err := norm(nm, depth+1)
				if err != nil {
					return nil, nil, err
				}
				b["next"], childRec = child, cr
			} else {
				delete(b, "next")
			}
			if rec, _ := b["recommended"].(bool); rec || (nodeRec != "" && bid == nodeRec) {
				if n["recommended"] != nil {
					return nil, nil, fmt.Errorf("tree node %q recommends two branches", id)
				}
				n["recommended"] = bid
				recPath = append([]any{bid}, childRec...)
			}
			delete(b, "recommended")
			branches = append(branches, b)
		}
		if nodeRec != "" && !seen[nodeRec] {
			return nil, nil, fmt.Errorf("tree node %q recommends %q, which is not one of its branches", id, nodeRec)
		}
		n["branches"] = branches
		return n, recPath, nil
	}
	tree, recPath, err := norm(root, 1)
	if err != nil {
		return err
	}
	q["tree"] = tree
	if q["recommended"] == nil && len(recPath) > 0 {
		q["recommended"] = recPath
	}
	return nil
}

type treeStep struct {
	node, branch map[string]any
}

// walkTree follows `path` (branch ids) from the root as far as it names real branches.
func walkTree(root map[string]any, path []string) (steps []treeStep, leaf bool) {
	node := root
	for _, bid := range path {
		if node == nil {
			return steps, false
		}
		bl, _ := node["branches"].([]any)
		var hit map[string]any
		for _, b := range bl {
			if bm, _ := b.(map[string]any); bm != nil && bm["id"] == bid {
				hit = bm
			}
		}
		if hit == nil {
			return steps, false
		}
		steps = append(steps, treeStep{node, hit})
		next, _ := hit["next"].(map[string]any)
		if next == nil {
			return steps, true
		}
		node = next
	}
	return steps, false
}

func stringList(v any) []string {
	l, _ := v.([]any)
	out := make([]string, 0, len(l))
	for _, x := range l {
		if s, ok := x.(string); ok {
			out = append(out, s)
		}
	}
	return out
}

func checkTreeRecommendation(q map[string]any) error {
	l, ok := q["recommended"].([]any)
	if !ok {
		return errors.New("recommended must be the path of branch ids from the root")
	}
	root, _ := q["tree"].(map[string]any)
	if steps, _ := walkTree(root, stringList(l)); len(steps) != len(l) {
		return errors.New("recommended must be a path of branch ids that the tree has, from the root")
	}
	return nil
}

// resolveTree reads {path: [branch ids]} and answers with each step's question and branch.
func resolveTree(q, a, res map[string]any) (string, bool) {
	root, _ := q["tree"].(map[string]any)
	path := stringList(a["path"])
	if len(path) > maxTreeDepth {
		path = path[:maxTreeDepth]
	}
	steps, leaf := walkTree(root, path)
	if len(steps) == 0 {
		return "", false
	}
	ids := make([]string, 0, len(steps))
	var out []any
	var said []string
	for _, s := range steps {
		bid, _ := s.branch["id"].(string)
		nid, _ := s.node["id"].(string)
		title, _ := s.node["title"].(string)
		label, _ := s.branch["label"].(string)
		ids = append(ids, bid)
		out = append(out, map[string]any{"node": nid, "question": title, "branch": bid, "label": label})
		said = append(said, title+" → "+label)
	}
	res["path"], res["steps"], res["complete"] = ids, out, leaf
	text := strings.Join(said, "; ")
	if leaf {
		if o, _ := steps[len(steps)-1].branch["outcome"].(string); o != "" {
			res["outcome"] = o
			text += " ⇒ " + o
		}
	} else {
		text += " (stopped before the end)"
	}
	rec := stringList(q["recommended"])
	accepted := len(rec) == len(ids) && len(rec) > 0
	for i := range rec {
		accepted = accepted && rec[i] == ids[i]
	}
	return text, accepted
}

// ---- chart ------------------------------------------------------------------------------------

// normalizeChart checks a small chart the user reacts to: bar or line, 1-40 categories, 1-6 series
// with one value (or null) per category.
func normalizeChart(q map[string]any) error {
	c, ok := q["chart"].(map[string]any)
	if !ok {
		return errors.New("a chart question needs chart: {type, categories, series: [{label, values}]}")
	}
	c = cloneMap(c)
	t, _ := c["type"].(string)
	if t == "" {
		t = "bar"
	}
	if t != "bar" && t != "line" {
		return fmt.Errorf("chart type is bar or line, not %q", t)
	}
	c["type"] = t
	rawC, _ := c["categories"].([]any)
	if len(rawC) < 1 || len(rawC) > maxReactCategories {
		return fmt.Errorf("a chart needs 1 to %d categories (the x axis)", maxReactCategories)
	}
	cats := make([]any, 0, len(rawC))
	for _, x := range rawC {
		switch v := x.(type) {
		case string:
			cats = append(cats, clip(v, 60))
		case float64:
			cats = append(cats, strconv.FormatFloat(v, 'f', -1, 64))
		default:
			return errors.New("a chart's categories are labels")
		}
	}
	c["categories"] = cats
	rawS, _ := c["series"].([]any)
	if len(rawS) < 1 || len(rawS) > maxReactSeries {
		return fmt.Errorf("a chart needs 1 to %d series", maxReactSeries)
	}
	seen := map[string]bool{}
	series := make([]any, 0, len(rawS))
	points := 0
	for j, s := range rawS {
		sm, ok := s.(map[string]any)
		if !ok {
			return fmt.Errorf("series %d must be {label, values}", j+1)
		}
		sm = cloneMap(sm)
		if sm["label"] == nil {
			sm["label"] = sm["name"]
			delete(sm, "name")
		}
		m, err := labelled(sm, j+1, "s")
		if err != nil {
			return fmt.Errorf("series %v", err)
		}
		id := m["id"].(string)
		if seen[id] {
			return fmt.Errorf("series id %q is used twice", id)
		}
		seen[id] = true
		vals, _ := m["values"].([]any)
		if len(vals) != len(cats) {
			return fmt.Errorf("series %q needs one value per category (%d), or null for none", id, len(cats))
		}
		for _, v := range vals {
			if v == nil {
				continue
			}
			f, ok := v.(float64)
			if !ok || math.IsNaN(f) || math.IsInf(f, 0) {
				return fmt.Errorf("series %q: values are numbers or null", id)
			}
			points++
		}
		series = append(series, m)
	}
	if points == 0 {
		return errors.New("a chart needs at least one value")
	}
	c["series"] = series
	for _, k := range []string{"unit", "xLabel", "yLabel"} {
		if s, ok := c[k].(string); ok {
			c[k] = clip(s, 60)
		} else {
			delete(c, k)
		}
	}
	q["chart"] = c
	return nil
}

var annotationTags = map[string]string{"wrong": "this is wrong", "why": "why?", "note": "note"}

// resolveChart reads {verdict: right | off, annotations: [{series, from, to?, tag, note?}]}.
func resolveChart(q, a, res map[string]any) string {
	c, _ := q["chart"].(map[string]any)
	cats := stringList(c["categories"])
	series := map[string]string{}
	sl, _ := c["series"].([]any)
	for _, s := range sl {
		sm, _ := s.(map[string]any)
		id, _ := sm["id"].(string)
		l, _ := sm["label"].(string)
		series[id] = l
	}
	var said []string
	verdict, _ := a["verdict"].(string)
	switch verdict {
	case "right":
		said = append(said, "looks right")
	case "off":
		said = append(said, "something's off")
	default:
		verdict = ""
	}
	index := func(v any) (int, bool) {
		f, ok := v.(float64)
		if !ok || f != math.Trunc(f) || f < 0 || int(f) >= len(cats) {
			return 0, false
		}
		return int(f), true
	}
	var out []any
	raw, _ := a["annotations"].([]any)
	for _, r := range raw {
		if len(out) >= maxAnnotations {
			break
		}
		m, _ := r.(map[string]any)
		sid, _ := m["series"].(string)
		tag, _ := m["tag"].(string)
		from, ok := index(m["from"])
		if series[sid] == "" || annotationTags[tag] == "" || !ok {
			continue
		}
		an := map[string]any{"series": sid, "seriesLabel": series[sid], "from": from, "tag": tag}
		at := cats[from]
		if m["to"] != nil {
			if to, ok := index(m["to"]); ok && to > from {
				an["to"] = to
				at += "–" + cats[to]
			}
		}
		an["at"] = at
		line := fmt.Sprintf("%s at %s: %s", series[sid], at, annotationTags[tag])
		if note, _ := m["note"].(string); strings.TrimSpace(note) != "" {
			an["note"] = strings.TrimSpace(clip(note, maxAnnotationNote))
			line += " — " + an["note"].(string)
		}
		out = append(out, an)
		said = append(said, line)
	}
	if verdict != "" {
		res["verdict"] = verdict
	}
	if len(out) > 0 {
		res["annotations"] = out
	}
	if verdict == "" && len(out) == 0 {
		return ""
	}
	return strings.Join(said, "; ")
}

// ---- sketch -----------------------------------------------------------------------------------

// normalizeSketch: a canvas to draw on, with voice unless `voice: false`.
func normalizeSketch(q map[string]any) error {
	if v, ok := q["voice"]; ok {
		if _, isBool := v.(bool); !isBool {
			return errors.New("voice is true or false")
		}
	}
	return nil
}

// resolveSketch reports what materializeMedia saved for this question, and what the user typed.
func resolveSketch(a, media, res map[string]any) string {
	var said []string
	for _, k := range []string{"sketch", "sketchBytes", "audio", "audioBytes", "audioSeconds", "transcript", "transcription", "transcriptionNote", "mediaErrors"} {
		if v, ok := media[k]; ok {
			res[k] = v
		}
	}
	if p, _ := media["sketch"].(string); p != "" {
		said = append(said, "sketch saved at "+p)
	}
	if t, _ := media["transcript"].(string); t != "" {
		said = append(said, fmt.Sprintf("said: %q", clip(t, 400)))
	} else if p, _ := media["audio"].(string); p != "" {
		said = append(said, "recording saved at "+p)
	}
	if t, _ := a["text"].(string); strings.TrimSpace(t) != "" {
		res["text"] = strings.TrimSpace(clip(t, maxInterviewText))
		said = append(said, fmt.Sprintf("wrote: %q", clip(res["text"].(string), 400)))
	}
	return strings.Join(said, "; ")
}
