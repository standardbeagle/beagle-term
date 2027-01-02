package main

import (
	"encoding/json"
	"errors"
	"fmt"
	"io"
	"os"
	"strings"
	"text/tabwriter"
)

// bctl conversations: the agent conversations open panels of this host have (docs/features/conversations.md). The daemon owns
// the rules (Conversations/ConversationList.cs); this file only asks and prints.

const conversationsUsage = `bctl conversations — the agent conversations that open panels of this host show or can resume

  bctl conversations [list] [--json]
        Every conversation of an open terminal or chat, whether or not its agent runs: the agent, its id, its terminal or
        chat, the desktop, and whether it runs, its process is gone, or the user ended it in a terminal that is still
        open. All instances on the host, also with no window open. --json also has the ids a conversation had before.
        Panels that run on another computer are listed apart, as unseen: their conversations are not known here.
Exits with 1 when something could not be read, and still prints the rest. A conversation that is not listed then may have
an open panel. Take one for closed only when the list is complete and it can't be one of the unseen.
Takes --host.`

type listedConversation struct {
	Provider     string  `json:"provider"`
	Conversation *string `json:"conversation"`
	Process      string  `json:"process"`
	Folder       *string `json:"folder"`
	Desktop      *string `json:"desktop"`
	Detached     *bool   `json:"detached"`
	State        string  `json:"state"`
}

type unseenPanel struct {
	Process string `json:"process"`
	Kind    string `json:"kind"`
	Host    string `json:"host"`
	// Desktop is null when no desktop of this computer shows it.
	Desktop *string `json:"desktop"`
}

type conversationList struct {
	// Complete is a pointer: an answer that does not say it is not complete.
	Complete      *bool                `json:"complete"`
	Problems      []string             `json:"problems"`
	Conversations []listedConversation `json:"conversations"`
	Unseen        []unseenPanel        `json:"unseen"`
}

func cmdConversations(args []string) {
	host, rest := takeHostFlag(args)
	if len(rest) > 0 && (rest[0] == "--help" || rest[0] == "-h" || rest[0] == "help") {
		fmt.Fprintln(os.Stderr, conversationsUsage)
		return
	}
	c, err := connectForOp(host)
	if err != nil {
		fatal(err.Error())
	}
	defer c.Close()
	os.Exit(runConversations(c, rest, os.Stdout, os.Stderr))
}

// askConversations returns the daemon's answer as it came, and what it says.
func askConversations(c caller) (json.RawMessage, conversationList, error) {
	var list conversationList
	raw, err := c.Call("conversations.list", map[string]any{})
	if err != nil {
		var rpc *RPCError
		if errors.As(err, &rpc) && rpc.Code == -32601 {
			return nil, list, errors.New("this session server is too old to list conversations; reconnect from the window to update it")
		}
		return nil, list, err
	}
	if err := json.Unmarshal(raw, &list); err != nil {
		return nil, list, fmt.Errorf("the session server's answer can't be read: %w", err)
	}
	return raw, list, nil
}

func runConversations(c caller, args []string, out, errOut io.Writer) int {
	asJSON := hasFlag(args, "--json")
	args = dropFlag(args, "--json")
	if len(args) > 0 && args[0] == "list" {
		args = args[1:]
	}
	if len(args) > 0 {
		return failSaid(errOut, "bctl: ", "conversations: takes only --json and --host (bctl conversations --help)")
	}
	raw, list, err := askConversations(c)
	if err != nil {
		return failSaid(errOut, "bctl: ", "conversations: %v", err)
	}
	if asJSON {
		fmt.Fprintln(out, string(raw))
	} else {
		printConversations(list, out)
	}
	if list.Complete == nil || !*list.Complete {
		return failSaid(errOut, "bctl: ", "conversations: the list is not complete, so one that is missing may have an open panel: %s", strings.Join(list.Problems, "; "))
	}
	return 0
}

func printConversations(list conversationList, out io.Writer) {
	or := func(s *string, other string) string {
		if s == nil || *s == "" {
			return other
		}
		return *s
	}
	if len(list.Conversations) == 0 {
		fmt.Fprintln(out, "no open panel has an agent conversation")
	} else {
		w := tabwriter.NewWriter(out, 0, 4, 2, ' ', 0)
		fmt.Fprintln(w, "AGENT\tCONVERSATION\tSTATE\tPROCESS\tDESKTOP\tFOLDER")
		for _, c := range list.Conversations {
			desktop := or(c.Desktop, "-")
			if c.Detached != nil && *c.Detached {
				desktop += " (detached)"
			}
			fmt.Fprintf(w, "%s\t%s\t%s\t%s\t%s\t%s\n", c.Provider, or(c.Conversation, "not known"), conversationState(c.State), c.Process, desktop, or(c.Folder, "-"))
		}
		w.Flush()
	}
	for _, u := range list.Unseen {
		fmt.Fprintf(out, "unseen: %s %s on %s (desktop %s)\n", u.Kind, u.Process, u.Host, or(u.Desktop, "-"))
	}
}

func conversationState(state string) string {
	switch state {
	case "process-gone":
		return "process gone"
	case "ended-by-user":
		return "ended by the user"
	}
	return state
}
