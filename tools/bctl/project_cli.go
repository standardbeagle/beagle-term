package main

import (
	"bytes"
	"encoding/json"
	"errors"
	"fmt"
	"io"
	"os"
	"regexp"
	"sort"
	"strings"
	"text/tabwriter"
	"unicode"
)

// bctl project config: a repository's BeagleTerm config (<repo>/.beagleterm/*.kdl) as the daemon on
// the host that owns the repository reads it — files, hash, trust, errors, recognizers and the sections
// stored for later. The daemon parses, validates and decides trust; this only shows it. Trusting is the
// notice's Trust button in the window, never a command.

const projectUsage = `bctl project — this host's projects

  bctl project config [--repo <dir>] [--ask-again] [--json]
                                    The repository's BeagleTerm config (.beagleterm/*.kdl at its root) as
                                    this host's daemon reads it: the files and their hash, whether you trust
                                    them (trusted, untrusted, declined), every error as file:line, the
                                    recognizers in the order they apply, every command and host its desktop
                                    layouts name, and the sections stored for later (panel, notify). --repo defaults to the current directory.
                                    An untrusted config is ignored and asks you once, as a notice in the
                                    window's Projects lens (Trust / Ignore). --ask-again forgets this
                                    host's answer for the repository so the notice is posted again.
  bctl project work [PROJECT] [--refresh] [--json]
                                    The project's open pull requests (checks, review, conflicts, place in
                                    the merge queue) and open issues on GitHub, read with this host's own
                                    gh login and shared by everyone who asks: changes show within a
                                    minute, a finished check that is run again within five. Then its open
                                    tasks in worktrack, where this host has it. "Work" comes first: which
                                    of these, this host's terminals and its backlog belong together, by
                                    branch, terminal or closing reference (--json names each proof).
                                    PROJECT is a project's name or key, or a folder; default the current
                                    directory. --refresh reads again now, for right after a push or merge;
                                    pull requests past the first 50 every 10 minutes at most.
                                    Exit 125 when this host has no such project.
  bctl project attention [PROJECT [--refresh]] [--json]
                                    What waits for the user: open questions, prompts, sign-ins, things that
                                    do not work now. Then what an agent should pick up: stuck pull requests,
                                    notices that ask nothing, agents gone quiet. Without PROJECT it answers
                                    for the whole host from what was last read from GitHub.
  bctl project overview [--refresh] [--json]
                                    Every project of this host: what waits, what is under way and how far it
                                    is, what is in the backlog, and what is likely to merge next. It answers
                                    at once from what was read before, and has what is old read behind the
                                    answer: ask again to see it. --refresh has every project read again.
  bctl project goals [PROJECT] [--json]
                                    What the user works towards, with the work under each goal, and what was
                                    suggested. Only the user sets goals, in the window.
  bctl project suggest-goal TITLE | --goal ID [--project PROJECT] [--piece PIECE] [--json]
                                    Suggests which goal the work of this terminal serves, by an ID that
                                    "goals" shows or by the TITLE of a new one. The user sees it beside the
                                    work and decides; it interrupts nobody. PIECE is an id from
                                    "project work --json", for work this terminal is not on.

Every command takes --host. docs/features/project-config.md has the config's schema.`

// projectConfigReply is project.config's reply.
type projectConfigReply struct {
	Path      string              `json:"path"`
	RepoRoot  string              `json:"repoRoot"`
	Trust     string              `json:"trust"`
	Reason    string              `json:"reason"`
	Config    *projectConfigFiles `json:"config"`
	User      *projectConfigFiles `json:"user"`
	Effective []projectRecognizer `json:"effective"`
}

// projectConfigFiles is one config directory as the daemon read it: a repository's, or the user's own.
type projectConfigFiles struct {
	ConfigDir string `json:"configDir"`
	Exists    bool   `json:"exists"`
	Files     []struct {
		Name  string `json:"name"`
		Bytes int    `json:"bytes"`
	} `json:"files"`
	Hash    string `json:"hash"`
	Trust   string `json:"trust"`
	Applies bool   `json:"applies"`
	Errors  []struct {
		Text string `json:"text"`
	} `json:"errors"`
	Recognizers []projectRecognizer `json:"recognizers"`
	Layouts     []struct {
		Name  string `json:"name"`
		File  string `json:"file"`
		Line  int    `json:"line"`
		Tiles []struct {
			Kind   string   `json:"kind"`
			Name   string   `json:"name"`
			Folder string   `json:"folder"`
			Host   string   `json:"host"`
			Argv   []string `json:"argv"`
			Waits  *bool    `json:"waits"`
			Shows  string   `json:"shows"`
		} `json:"tiles"`
	} `json:"layouts"`
	Dock []struct {
		Match string `json:"match"`
		Kind  string `json:"kind"`
		View  string `json:"view"`
		File  string `json:"file"`
		Line  int    `json:"line"`
	} `json:"dock"`
	Reserved []struct {
		Section string `json:"section"`
		Name    string `json:"name"`
		File    string `json:"file"`
		Line    int    `json:"line"`
	} `json:"reserved"`
}

func (c *projectConfigFiles) fileNames() string {
	names := make([]string, 0, len(c.Files))
	for _, f := range c.Files {
		names = append(names, f.Name)
	}
	return strings.Join(names, ", ")
}

type projectRecognizer struct {
	Name    string   `json:"name"`
	Source  string   `json:"source"`
	File    string   `json:"file"`
	Line    int      `json:"line"`
	Matches []string `json:"matches"`
	// Parallel to Matches: the kind a run matching that line is filed under (a line's kind= or the
	// recognizer's). Kind is empty when every match line names its own.
	MatchKinds []string `json:"matchKinds"`
	Kind       string   `json:"kind"`
	Tool       string   `json:"tool"`
	Parser     struct {
		Type     string            `json:"type"`
		Families []string          `json:"families"`
		Fields   map[string]string `json:"fields"`
		Argv     []string          `json:"argv"`
	} `json:"parser"`
}

// matchText lists the match lines, each annotated with its own kind where it differs from the recognizer's.
func (r projectRecognizer) matchText() string {
	parts := make([]string, len(r.Matches))
	for i, m := range r.Matches {
		parts[i] = m
		if i < len(r.MatchKinds) && r.MatchKinds[i] != "" && r.MatchKinds[i] != r.Kind {
			parts[i] = m + " (" + r.MatchKinds[i] + ")"
		}
	}
	return strings.Join(parts, " | ")
}

func (r projectRecognizer) parserText() string {
	switch r.Parser.Type {
	case "exec":
		return "exec " + shownCommand(r.Parser.Argv)
	case "json-lines":
		fields := make([]string, 0, len(r.Parser.Fields))
		for field, from := range r.Parser.Fields {
			fields = append(fields, field+"="+from)
		}
		sort.Strings(fields)
		return "json-lines " + strings.Join(fields, " ")
	}
	return strings.Join(r.Parser.Families, "+")
}

func (r projectRecognizer) where() string {
	if r.File == "" {
		return r.Source
	}
	return fmt.Sprintf("%s:%s:%d", r.Source, r.File, r.Line)
}

// trustText is what a trust state means for the user.
func trustText(trust string) string {
	switch trust {
	case "trusted":
		return "trusted - applied"
	case "untrusted":
		return "untrusted - ignored until you press Trust on its notice in the window's Projects lens (too large to show whole: it has no Trust)"
	case "declined":
		return "declined - ignored; --ask-again posts the question again"
	case "none":
		return "none - no config"
	}
	return trust
}

func cmdProject(args []string) {
	if len(args) == 0 || args[0] == "--help" || args[0] == "-h" || args[0] == "help" {
		fmt.Fprintln(os.Stderr, projectUsage)
		if len(args) == 0 {
			os.Exit(1)
		}
		return
	}
	host, rest := takeHostFlag(args[1:])
	asJSON := hasFlag(rest, "--json")
	rest = dropFlag(rest, "--json")
	c, err := connectForOp(host)
	if err != nil {
		fatal(err.Error())
	}
	defer c.Close()
	os.Exit(runProject(c, args[0], rest, asJSON, os.Getwd, os.Stdout, os.Stderr))
}

func runProject(c caller, sub string, args []string, asJSON bool, getwd func() (string, error), out, errOut io.Writer) int {
	fail := func(format string, a ...any) int {
		return failSaid(errOut, "bctl: ", format, a...)
	}
	switch sub {
	case "work":
		return runProjectWork(c, args, asJSON, getwd, out, errOut)
	case "attention":
		return runProjectAttention(c, args, asJSON, out, errOut)
	case "overview":
		return runProjectOverview(c, args, asJSON, out, errOut)
	case "goals":
		return runProjectGoals(c, args, asJSON, out, errOut)
	case "suggest-goal":
		return runProjectSuggestGoal(c, args, asJSON, out, errOut)
	case "config":
		repo, args := takeStringFlag(args, "--repo")
		askAgain := hasFlag(args, "--ask-again")
		args = dropFlag(args, "--ask-again")
		if len(args) != 0 {
			return fail("project config: unexpected %q (bctl project --help)", strings.Join(args, " "))
		}
		if repo == "" {
			wd, err := getwd()
			if err != nil {
				return fail("project config: no current directory: %v", err)
			}
			repo = wd
		}
		params := map[string]any{"path": absPath(repo)}
		if askAgain {
			params["askAgain"] = true
		}
		raw, err := c.Call("project.config", params)
		if err != nil {
			var rpc *RPCError
			if errors.As(err, &rpc) {
				return fail("%s", rpc.Message)
			}
			return fail("%v", err)
		}
		if asJSON {
			fmt.Fprintln(out, string(raw))
			return 0
		}
		var r projectConfigReply
		shown, err := visibleTexts(raw)
		if err == nil {
			err = json.Unmarshal(shown, &r)
		}
		if err != nil {
			return fail("project config: unreadable reply: %v", err)
		}
		printProjectConfig(out, r)
		return 0
	}
	return fail("unknown project subcommand %q (bctl project --help)", sub)
}

// visible writes every character of a repository's text that a terminal shows as nothing, or that turns the text around,
// and every space that is not the plain one, as its code: ⟨U+202E⟩. The daemon's trust question writes them the same way
// (DesktopLayoutParser.Visible). A word written from right to left ends with a left-to-right mark, so what follows stays after it.
func visible(s string) string {
	var b strings.Builder
	turned := false
	for _, r := range s {
		turns := isRightToLeft(r) || turned && unicode.Is(unicode.Mn, r)
		if turned && !turns {
			b.WriteRune(leftToRight)
		}
		turned = turns
		if unicode.IsPrint(r) && r != unicode.ReplacementChar && !drawsNothing(r) {
			b.WriteRune(r)
		} else {
			fmt.Fprintf(&b, "⟨U+%04X⟩", r)
		}
	}
	if turned {
		b.WriteRune(leftToRight)
	}
	return b.String()
}

const leftToRight = '\u200e'

// isRightToLeft is the blocks of the scripts written from right to left (Hebrew, Arabic and their like), digits included.
func isRightToLeft(r rune) bool {
	return r >= 0x0590 && r <= 0x08FF || r >= 0xFB1D && r <= 0xFDFF || r >= 0xFE70 && r <= 0xFEFE ||
		r >= 0x10800 && r <= 0x10FFF || r >= 0x1E800 && r <= 0x1EFFF
}

// drawsNothing is letters, marks and signs that draw nothing though their category says otherwise: fillers, blanks and variation selectors.
func drawsNothing(r rune) bool {
	switch r {
	case 0x034F, 0x115F, 0x1160, 0x17B4, 0x17B5, 0x2800, 0x3164, 0xFFA0, 0x13441, 0x13442, 0x16FE4, 0x1D159:
		return true
	}
	return r >= 0x180B && r <= 0x180F || r >= 0xFE00 && r <= 0xFE0F || r >= 0xE0000 && r <= 0xE0FFF
}

// visibleTexts is a JSON reply with every text in it made visible.
func visibleTexts(raw []byte) ([]byte, error) {
	d := json.NewDecoder(bytes.NewReader(raw))
	d.UseNumber()
	var reply any
	if err := d.Decode(&reply); err != nil {
		return nil, err
	}
	var walk func(any) any
	walk = func(v any) any {
		switch v := v.(type) {
		case string:
			return visible(v)
		case []any:
			for i := range v {
				v[i] = walk(v[i])
			}
		case map[string]any:
			for k := range v {
				v[k] = walk(v[k])
			}
		}
		return v
	}
	return json.Marshal(walk(reply))
}

func printProjectConfig(out io.Writer, r projectConfigReply) {
	if r.RepoRoot == "" || r.Config == nil {
		switch r.Reason {
		case "no-repo":
			fmt.Fprintf(out, "%s is not in a git repository: project config lives at a repository's root (.beagleterm/*.kdl)\n", r.Path)
		case "unreadable":
			fmt.Fprintf(out, "%s: the repository could not be read\n", r.Path)
		default:
			fmt.Fprintf(out, "%s: this host's daemon has no project config support (%s)\n", r.Path, r.Reason)
		}
	} else {
		cfg := r.Config
		fmt.Fprintf(out, "Repository  %s\n", r.RepoRoot)
		if !cfg.Exists || (len(cfg.Files) == 0 && len(cfg.Errors) == 0) {
			fmt.Fprintf(out, "Config      none (%s does not exist or holds no .kdl files)\n", cfg.ConfigDir)
		} else {
			hash := cfg.Hash
			if len(hash) > 16 {
				hash = hash[:16]
			}
			fmt.Fprintf(out, "Config      %s (%d files: %s)\n", cfg.ConfigDir, len(cfg.Files), cfg.fileNames())
			fmt.Fprintf(out, "Hash        %s\n", hash)
			fmt.Fprintf(out, "Trust       %s\n", trustText(r.Trust))
			printConfigErrors(out, cfg)
			if !cfg.Applies && len(cfg.Recognizers) > 0 {
				fmt.Fprintf(out, "Project recognizers (not applied: %s)\n", r.Trust)
				printRecognizers(out, cfg.Recognizers)
			}
			printLayouts(out, cfg)
			if len(cfg.Dock) > 0 {
				fmt.Fprintln(out, "How the dock shows commands")
				for _, d := range cfg.Dock {
					fmt.Fprintf(out, "  %s  %s  %s:%d\n", d.Match, strings.TrimSpace(d.Kind+" "+d.View), d.File, d.Line)
				}
			}
			if len(cfg.Reserved) > 0 {
				fmt.Fprintln(out, "Stored for later, not used yet")
				for _, s := range cfg.Reserved {
					name := s.Name
					if name != "" {
						name = " " + name
					}
					fmt.Fprintf(out, "  %s%s  %s:%d\n", s.Section, name, s.File, s.Line)
				}
			}
		}
	}
	if u := r.User; u != nil && (len(u.Files) > 0 || len(u.Errors) > 0) {
		fmt.Fprintf(out, "User config %s (%d files: %s)\n", u.ConfigDir, len(u.Files), u.fileNames())
		printConfigErrors(out, u)
	}
	if len(r.Effective) > 0 {
		fmt.Fprintln(out, "Recognizers in effect (first match wins, in this order, before the built-in table)")
		printRecognizers(out, r.Effective)
	}
}

// printLayouts lists every command and host the repository's desktop layouts name: what trusting them allows.
func printLayouts(out io.Writer, c *projectConfigFiles) {
	for _, l := range c.Layouts {
		fmt.Fprintf(out, "Desktop layout %s  %s:%d\n", l.Name, l.File, l.Line)
		for _, t := range l.Tiles {
			what := t.Kind
			switch {
			case len(t.Argv) > 0 && t.Waits != nil && !*t.Waits:
				what = "starts at once: " + shownCommand(t.Argv)
			case len(t.Argv) > 0:
				what = "waits for Start: " + shownCommand(t.Argv)
			case t.Shows != "":
				what += " " + t.Shows
			}
			if t.Folder != "" {
				what += "  in " + t.Folder
			}
			if t.Host != "" {
				what += "  on " + t.Host
			}
			fmt.Fprintf(out, "  %s  %s\n", t.Name, what)
		}
	}
}

func printConfigErrors(out io.Writer, c *projectConfigFiles) {
	if len(c.Errors) == 0 {
		return
	}
	fmt.Fprintln(out, "Errors (a file with errors is not used)")
	for _, e := range c.Errors {
		fmt.Fprintf(out, "  %s\n", e.Text)
	}
}

func printRecognizers(out io.Writer, list []projectRecognizer) {
	w := tabwriter.NewWriter(out, 0, 0, 2, ' ', 0)
	for _, rc := range list {
		kind := rc.Kind
		if kind == "" {
			kind = "per match"
		}
		fmt.Fprintf(w, "  %s\t%s\t%s\t%s\t%s\t%s\n", rc.Name, rc.matchText(), kind, rc.Tool, rc.parserText(), rc.where())
	}
	_ = w.Flush()
}

var plainWord = regexp.MustCompile(`^[A-Za-z0-9_./:,+=@%-]+$`)

// shownCommand is an argv as one line to read: a word is quoted only when it has to be.
func shownCommand(argv []string) string {
	words := make([]string, len(argv))
	for i, a := range argv {
		if words[i] = a; !plainWord.MatchString(a) {
			words[i] = shellQuote(a)
		}
	}
	return strings.Join(words, " ")
}
