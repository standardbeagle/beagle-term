package main

import (
	"encoding/json"
	"errors"
	"fmt"
	"io"
	"os"
	"os/exec"
	"os/signal"
	"sort"
	"strings"
	"text/tabwriter"
)

// beaglectl secret — the secrets a terminal's host holds (docs/design/secrets/SPEC.md).
//
// The user enters a key once, in Settings > Secrets; each host it is allowed on holds a lease in its
// session server's memory. `auto` secrets are already in every terminal started after the lease
// arrived. `secret run` is for everything else: a terminal older than the secret, an `on-request`
// secret, or a script that must not depend on the shell it was started from. The value goes from the
// daemon straight into the child's environment — never onto a command line, into stdout, or through
// the caller — which is why there is deliberately no verb that prints one.

const secretUsage = `beaglectl secret — use the keys the user stored in BeagleTerm (Settings > Secrets)

  beaglectl secret list [--json]                  what this host holds: names, variables, delivery, expiry — never values
  beaglectl secret has <name>                     exit 0 if held here, 1 if not (by secret name or variable name)
  beaglectl secret run [<name>...] [--allow-missing] -- <cmd> [args]
                                                  run <cmd> with those secrets set (all held ones when none are named);
                                                  exits with <cmd>'s exit code, 2 if a named one is not held

There is no command that prints a value: put it in a process's environment with "run" instead.
Every "secret" command takes --host wsl://… | ssh://… like "term", for listing another host.`

func cmdSecret(args []string) {
	if len(args) == 0 || args[0] == "--help" || args[0] == "-h" || args[0] == "help" {
		fmt.Fprintln(os.Stderr, secretUsage)
		if len(args) == 0 {
			os.Exit(1)
		}
		return
	}
	host, rest := takeHostFlag(args[1:])
	if args[0] == "run" && host != "" {
		fatal("secret run uses this host's secrets; --host is for list and has")
	}
	c, err := connectForOp(host)
	if err != nil {
		fatal(err.Error())
	}
	defer c.Close()
	os.Exit(runSecret(c, args[0], rest, runChild, os.Stdout, os.Stderr))
}

type heldSecret struct {
	Name      string  `json:"name"`
	EnvName   string  `json:"envName"`
	Delivery  string  `json:"delivery"`
	ExpiresAt *string `json:"expiresAt"`
}

type secretStatus struct {
	HasVault bool         `json:"hasVault"`
	Held     []heldSecret `json:"held"`
}

type resolvedSecrets struct {
	Values []struct {
		Name    string `json:"name"`
		EnvName string `json:"envName"`
		Value   string `json:"value"`
	} `json:"values"`
	Missing []string `json:"missing"`
}

// childRunner starts argv with env added to this process's environment and returns its exit code.
type childRunner func(argv []string, env map[string]string) (int, error)

// runSecret is cmdSecret after the connection is open, returning the exit status; the tests drive it.
func runSecret(c caller, sub string, args []string, run childRunner, out, errOut io.Writer) int {
	fail := func(code int, format string, a ...any) int {
		fmt.Fprintf(errOut, "beaglectl: "+format+"\n", a...)
		return code
	}
	status := func() (secretStatus, json.RawMessage, error) {
		var st secretStatus
		raw, err := c.Call("secret.status", map[string]any{})
		if err == nil {
			err = json.Unmarshal(raw, &st)
		}
		return st, raw, err
	}

	switch sub {
	case "list", "ls", "status":
		st, raw, err := status()
		if err != nil {
			return fail(1, "%v", err)
		}
		if hasFlag(args, "--json") {
			fmt.Fprintln(out, string(raw))
			return 0
		}
		if len(st.Held) == 0 {
			fmt.Fprintln(out, "No secrets are held on this host. Add one in BeagleTerm: Settings > Secrets, and allow it on this host.")
			return 0
		}
		sort.Slice(st.Held, func(i, j int) bool { return st.Held[i].Name < st.Held[j].Name })
		tw := tabwriter.NewWriter(out, 0, 0, 2, ' ', 0)
		fmt.Fprintln(tw, "NAME\tVARIABLE\tDELIVERY\tEXPIRES")
		for _, h := range st.Held {
			exp := "never (this computer)"
			if h.ExpiresAt != nil {
				exp = *h.ExpiresAt
			}
			fmt.Fprintf(tw, "%s\t%s\t%s\t%s\n", h.Name, h.EnvName, h.Delivery, exp)
		}
		_ = tw.Flush()
		return 0

	case "has":
		if len(args) != 1 {
			return fail(1, "usage: beaglectl secret has <name>")
		}
		st, _, err := status()
		if err != nil {
			return fail(1, "%v", err)
		}
		for _, h := range st.Held {
			if h.Name == args[0] || h.EnvName == args[0] {
				return 0
			}
		}
		return 1

	case "run":
		names, argv := splitAtDoubleDash(args)
		if argv == nil {
			return fail(1, "usage: beaglectl secret run [<name>...] -- <cmd> [args]")
		}
		allowMissing := hasFlag(names, "--allow-missing")
		names = dropFlag(names, "--allow-missing")
		for _, n := range names {
			if strings.HasPrefix(n, "-") {
				return fail(1, "secret run: unknown flag %s", n)
			}
		}
		params := map[string]any{}
		if len(names) > 0 {
			params["names"] = names
		}
		raw, err := c.Call("secret.resolve", params)
		if err != nil {
			return fail(1, "%v", err)
		}
		var res resolvedSecrets
		if err := json.Unmarshal(raw, &res); err != nil {
			return fail(1, "%v", err)
		}
		if len(res.Missing) > 0 && !allowMissing {
			return fail(2, "not held on this host: %s (add or allow it in Settings > Secrets; --allow-missing runs without it)",
				strings.Join(res.Missing, ", "))
		}
		env := make(map[string]string, len(res.Values))
		for _, v := range res.Values {
			env[v.EnvName] = v.Value
		}
		code, err := run(argv, env)
		if err != nil {
			return fail(127, "%v", err)
		}
		return code

	default:
		return fail(1, "unknown secret command %q\n%s", sub, secretUsage)
	}
}

// splitAtDoubleDash returns what precedes the first "--" and what follows it (nil when there is no
// "--" or nothing after it).
func splitAtDoubleDash(args []string) (before, after []string) {
	for i, a := range args {
		if a == "--" {
			if i+1 < len(args) {
				return args[:i], args[i+1:]
			}
			return args[:i], nil
		}
	}
	return args, nil
}

// runChild runs argv in the foreground, inheriting the terminal, with env laid over ours. Ctrl+C
// reaches the child through the terminal's process group; we ignore it so we outlive the child and
// report its exit code.
func runChild(argv []string, env map[string]string) (int, error) {
	cmd := exec.Command(argv[0], argv[1:]...)
	cmd.Stdin, cmd.Stdout, cmd.Stderr = os.Stdin, os.Stdout, os.Stderr
	cmd.Env = mergeEnv(os.Environ(), env)
	signal.Ignore(os.Interrupt)
	defer signal.Reset(os.Interrupt)
	err := cmd.Run()
	var exitErr *exec.ExitError
	if errors.As(err, &exitErr) {
		return exitErr.ExitCode(), nil
	}
	if err != nil {
		return 0, err
	}
	return 0, nil
}

// mergeEnv lays add over base; a name in add replaces base's entry (case-insensitively on Windows,
// where the environment is).
func mergeEnv(base []string, add map[string]string) []string {
	fold := func(s string) string {
		if pathListSeparatorIsWindows() {
			return strings.ToUpper(s)
		}
		return s
	}
	replace := map[string]bool{}
	for k := range add {
		replace[fold(k)] = true
	}
	out := make([]string, 0, len(base)+len(add))
	for _, kv := range base {
		name, _, _ := strings.Cut(kv, "=")
		if !replace[fold(name)] {
			out = append(out, kv)
		}
	}
	keys := make([]string, 0, len(add))
	for k := range add {
		keys = append(keys, k)
	}
	sort.Strings(keys)
	for _, k := range keys {
		out = append(out, k+"="+add[k])
	}
	return out
}

func pathListSeparatorIsWindows() bool { return os.PathListSeparator == ';' }
