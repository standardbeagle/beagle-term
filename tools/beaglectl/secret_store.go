package main

import (
	"bufio"
	"encoding/json"
	"errors"
	"fmt"
	"io"
	"os"
	"strings"
)

// beaglectl secret set / import — add secrets to the user's vault from the command line.
//
// The value is never an argument: it comes from an environment variable (--from-env, which is how
// `devkey run <key> -- beaglectl secret import VAR...` migrates a key without it passing through a
// terminal), from a pipe on stdin, or from a prompt that does not echo. On the computer that runs
// BeagleTerm it is stored at once; on a WSL or SSH host the daemon there has no vault, so the
// request goes to the BeagleTerm window and waits for the user to press Store (secret.store).

// storeInput is where set/import read values from; the tests replace every part of it.
type storeInput struct {
	getenv      func(string) (string, bool)
	stdinIsTTY  bool
	readStdin   func() (string, error)
	promptValue func(prompt string) (string, error)
}

func defaultStoreInput() storeInput {
	st, err := os.Stdin.Stat()
	return storeInput{
		getenv:      os.LookupEnv,
		stdinIsTTY:  err == nil && st.Mode()&os.ModeCharDevice != 0,
		readStdin:   readAllStdin,
		promptValue: promptHidden,
	}
}

// readAllStdin reads a piped value, dropping ONE trailing newline (echo / printf '%s\n' add it);
// anything else, including inner newlines of a PEM key, is the value.
func readAllStdin() (string, error) {
	b, err := io.ReadAll(bufio.NewReader(os.Stdin))
	s := string(b)
	s = strings.TrimSuffix(s, "\n")
	s = strings.TrimSuffix(s, "\r")
	return s, err
}

type storeOptions struct {
	description, delivery string
	scopes                []string
	replace               bool
}

func takeStoreOptions(args []string) (storeOptions, []string, error) {
	var o storeOptions
	var hosts string
	o.description, args = takeStringFlag(args, "--description")
	o.delivery, args = takeStringFlag(args, "--delivery")
	hosts, args = takeStringFlag(args, "--hosts")
	o.replace = hasFlag(args, "--replace")
	args = dropFlag(args, "--replace")
	if o.delivery != "" && o.delivery != "auto" && o.delivery != "on-request" {
		return o, args, fmt.Errorf("--delivery is auto or on-request")
	}
	for _, h := range strings.Split(hosts, ",") {
		if h = strings.TrimSpace(h); h != "" {
			o.scopes = append(o.scopes, h)
		}
	}
	return o, args, nil
}

func (o storeOptions) item(name string, aliases []string, value string) map[string]any {
	it := map[string]any{"name": name, "value": value}
	var keep []string
	for _, a := range aliases {
		if a != name {
			keep = append(keep, a)
		}
	}
	if len(keep) > 0 {
		it["aliases"] = keep
		// A daemon from before aliases reads one envName; a current one folds it into aliases.
		it["envName"] = keep[0]
	}
	if o.description != "" {
		it["description"] = o.description
	}
	if o.delivery != "" {
		it["delivery"] = o.delivery
	}
	if len(o.scopes) > 0 {
		it["scopes"] = o.scopes
	}
	return it
}

func runSecretStore(c caller, sub string, args []string, in storeInput, out, errOut io.Writer) int {
	fail := func(code int, format string, a ...any) int {
		fmt.Fprintf(errOut, "beaglectl: "+format+"\n", a...)
		return code
	}
	opts, args, err := takeStoreOptions(args)
	if err != nil {
		return fail(1, "secret %s: %v", sub, err)
	}
	var items []map[string]any

	switch sub {
	case "set":
		var aliases, legacy []string
		var fromEnv string
		aliases, args = takeAllFlag(args, "--alias")
		// --env VAR is the spelling from before aliases: one more alias.
		legacy, args = takeAllFlag(args, "--env")
		aliases = append(aliases, legacy...)
		fromEnv, args = takeStringFlag(args, "--from-env")
		for _, a := range args {
			if strings.HasPrefix(a, "-") {
				return fail(1, "secret set: unknown flag %s", a)
			}
		}
		if len(args) != 1 {
			if len(args) > 1 {
				return fail(1, "secret set: the value is never an argument (it would be in shell history and the process list); "+
					"pipe it on stdin, name a variable with --from-env, or type it at the prompt")
			}
			return fail(1, "usage: beaglectl secret set <name> [--from-env VAR] [--alias VAR]... [--description d] [--hosts scope,...] [--replace]")
		}
		name := args[0]
		var value string
		switch {
		case fromEnv != "":
			v, ok := in.getenv(fromEnv)
			if !ok {
				return fail(2, "secret set: %s is not set in this environment", fromEnv)
			}
			value = v
		case !in.stdinIsTTY:
			if value, err = in.readStdin(); err != nil {
				return fail(1, "secret set: reading stdin: %v", err)
			}
		default:
			if value, err = in.promptValue(fmt.Sprintf("Value for %s (not shown): ", name)); err != nil {
				return fail(1, "secret set: %v", err)
			}
		}
		if value == "" {
			return fail(1, "secret set: the value is empty; nothing stored")
		}
		items = append(items, opts.item(name, aliases, value))

	case "import":
		var missing []string
		for _, a := range args {
			if strings.HasPrefix(a, "-") {
				return fail(1, "secret import: unknown flag %s", a)
			}
			v, ok := in.getenv(a)
			if !ok || v == "" {
				missing = append(missing, a)
				continue
			}
			items = append(items, opts.item(a, nil, v))
		}
		if len(args) == 0 {
			return fail(1, "usage: beaglectl secret import <VAR>... [--description d] [--hosts scope,...] [--replace]\n"+
				"  e.g. devkey run b2 -- beaglectl secret import B2_APPLICATION_KEY_ID B2_APPLICATION_KEY")
		}
		if len(missing) > 0 {
			return fail(2, "secret import: not set in this environment: %s; nothing stored", strings.Join(missing, ", "))
		}
	}

	// Say where it is going before a call that may wait minutes for the user.
	if raw, err := c.Call("secret.status", map[string]any{}); err == nil {
		var st secretStatus
		if json.Unmarshal(raw, &st) == nil && !st.HasVault {
			fmt.Fprintln(errOut, "beaglectl: this host keeps no vault; approve storing in the BeagleTerm window…")
		}
	}

	params := map[string]any{"secrets": items}
	if opts.replace {
		params["replace"] = true
	}
	raw, err := c.Call("secret.store", params)
	if err != nil {
		var rpcErr *RPCError
		if errors.As(err, &rpcErr) {
			var d struct {
				Reason string   `json:"reason"`
				Names  []string `json:"names"`
			}
			_ = json.Unmarshal(rpcErr.Data, &d)
			switch d.Reason {
			case "exists":
				return fail(3, "already in the vault: %s (pass --replace to overwrite)", strings.Join(d.Names, ", "))
			case "declined", "dismissed", "unanswered":
				return fail(4, "%s", rpcErr.Message)
			}
			if rpcErr.Code == -32601 {
				return fail(1, "this host's session server is older than secret set; reconnect it from BeagleTerm to update it")
			}
			return fail(1, "%s", rpcErr.Message)
		}
		return fail(1, "%v", err)
	}
	var res struct {
		Stored   []string `json:"stored"`
		Replaced []string `json:"replaced"`
	}
	_ = json.Unmarshal(raw, &res)
	replaced := map[string]bool{}
	for _, r := range res.Replaced {
		replaced[r] = true
	}
	for _, n := range res.Stored {
		if replaced[n] {
			fmt.Fprintf(out, "replaced %s\n", n)
		} else {
			fmt.Fprintf(out, "stored %s\n", n)
		}
	}
	return 0
}
