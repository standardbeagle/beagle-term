package main

import (
	"encoding/json"
	"errors"
	"fmt"
	"io"
	"os"
	"strings"
)

const claudeUsage = `Usage: bctl claude accounts [--json]
       bctl claude profile <email> <profile> [--browser chrome|edge|brave]
       bctl claude card

accounts   your Claude accounts: how much each has used, and its browser profile
profile    which browser profile on the window's computer an account is signed in to, by the name the browser shows; for an
           account that has none yet (Settings changes one)
card       show the card for the account that is running out, also after it was closed

Switching is the user's: the card's button opens Claude's sign-in page, and they press Authorize. No command does either.`

type claudeState struct {
	Accounts []struct {
		Email   string   `json:"email"`
		UsedPct *float64 `json:"usedPct"`
		Profile *string  `json:"profile"`
	} `json:"accounts"`
	Card *struct {
		Email string `json:"email"`
	} `json:"card"`
}

func writeClaudeAccounts(out io.Writer, s claudeState) {
	for _, a := range s.Accounts {
		used, profile := "use unknown", "no browser profile"
		if a.UsedPct != nil {
			used = fmt.Sprintf("%d%% used", int(*a.UsedPct))
		}
		if a.Profile != nil {
			profile = *a.Profile
		}
		fmt.Fprintf(out, "%s: %s, %s\n", a.Email, used, profile)
	}
}

// parseClaude is the window call an invocation makes.
func parseClaude(args []string) (cmd string, call map[string]any, asJSON bool, err error) {
	call = map[string]any{}
	var words []string
	for i := 0; i < len(args); i++ {
		switch a := args[i]; {
		case a == "--json":
			asJSON = true
		case a == "--browser" && i+1 < len(args):
			i++
			call["browser"] = args[i]
		case strings.HasPrefix(a, "-"):
			return "", nil, false, fmt.Errorf("unexpected argument %q", a)
		default:
			words = append(words, a)
		}
	}
	switch {
	case len(words) == 1 && (words[0] == "accounts" || words[0] == "card"):
	case len(words) == 3 && words[0] == "profile":
		call["email"], call["profile"] = words[1], words[2]
	default:
		return "", nil, false, errors.New("claude takes: accounts, profile <email> <profile>, card")
	}
	return "claude." + words[0], call, asJSON, nil
}

func cmdClaude(args []string) {
	if len(args) == 0 || args[0] == "help" || args[0] == "--help" || args[0] == "-h" {
		fmt.Println(claudeUsage)
		return
	}
	cmd, call, asJSON, err := parseClaude(args)
	if err != nil {
		fatal(err.Error())
	}
	c, err := ConnectDaemon()
	if err != nil {
		fatal(err.Error())
	}
	defer c.Close()
	raw, err := windowCall(c, "window", cmd, call, 120_000)
	if err != nil {
		msg, code := describeWindowError(err)
		fmt.Fprintln(os.Stderr, "bctl: "+msg)
		os.Exit(code)
	}
	var s claudeState
	if asJSON {
		fmt.Println(string(raw))
	} else if err := json.Unmarshal(raw, &s); err != nil {
		fatal("the window's answer could not be read")
	} else if cmd == "claude.card" && s.Card == nil {
		fmt.Println("No account a Claude session runs on is at its percent, so there is no card.")
	} else if cmd == "claude.card" {
		fmt.Printf("The window shows the card for %s.\n", s.Card.Email)
	} else {
		writeClaudeAccounts(os.Stdout, s)
	}
}
