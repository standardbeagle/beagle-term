package main

import (
	"encoding/json"
	"errors"
	"fmt"
	"io"
	"os"
	"os/exec"
	"sort"
	"strings"
	"text/tabwriter"
)

// bctl secret — the secrets a terminal's host holds (docs/design/secrets/SPEC.md).
//
// The user enters a key once, in Settings > Secrets; each host it is allowed on holds a lease in its
// session server's memory. `auto` secrets are already in every terminal started after the lease
// arrived. `secret run` is for everything else: a terminal older than the secret, an `on-request`
// secret, or a script that must not depend on the shell it was started from. The value goes from the
// daemon straight into the child's environment — never onto a command line, into stdout, or through
// the caller — which is why there is deliberately no verb that prints one. Values go IN through
// `secret set` / `import` (secret_store.go), which never take one as an argument.

const secretUsage = `bctl secret — use and add the keys the user stores in BeagleTerm (Settings > Secrets)

  bctl secret list [--json]                  what this host holds: names, aliases, delivery, expiry — never values
  bctl secret has <name>                     exit 0 if held here, 1 if not (by secret name or alias)
  bctl secret run [<name>...] [--allow-missing] -- <cmd> [args]
                                                  run <cmd> with those secrets set, each under its name and every alias
                                                  (all held ones when none are named); exits with <cmd>'s exit code,
                                                  2 if a named one is not held, 1 if two would set the same variable
  bctl secret run --askpass <name> [--askpass-user <u>] -- <cmd> [args]
                                                  answer <cmd>'s ssh / sudo -A / git password prompts with <name>
                                                  instead of putting it in the environment
  bctl secret set <name> [--from-env VAR] [--alias VAR]... [--description d] [--delivery auto|auto-agents|on-request]
                    [--hosts scope,...] [--replace]
                                                  add a secret to the vault; it is set as <name> and as each --alias (for
                                                  projects that expect another name; --env VAR is the old spelling of one).
                                                  The value comes from VAR, a pipe on stdin, or a
                                                  prompt that does not echo — never an argument. On a WSL/SSH host the
                                                  BeagleTerm window asks you to approve it, and it is allowed on this computer
                                                  and that host unless --hosts says otherwise (local, host:<key>, hosts:*)
  bctl secret import <VAR>... [--description d] [--hosts scope,...] [--replace]
                                                  store each variable from this environment under its own name:
                                                  direnv exec . bctl secret import B2_APPLICATION_KEY_ID B2_APPLICATION_KEY
  bctl secret delivery auto|auto-agents|on-request <name>...
                                                  how secrets already in the vault reach new terminals: in every one but
                                                  an agent's, in agents' too, or only through "secret run". The value stays as it is. All of them change
                                                  or none; on a WSL/SSH host the window asks you to approve, once for all
  bctl secret git-helper [--secret <name>] [--username <u>] get
                                                  a git credential helper: git config credential.https://github.com.helper
                                                  '!bctl secret git-helper --secret GITHUB_TOKEN'

  bctl secret backup-status [--json]          the vault's recovery key, backup folder, last good backup and any
                                                  failure (exit 2 when backups are failing or cannot run)
  bctl secret restore <file> [--keep newer|local|backup] [--key-from-env VAR] [--replace]
                                                  restore a .btbackup file: asks for the recovery key without echo,
                                                  and for each secret that differs from this computer's which to keep.
                                                  On a WSL/SSH host the window asks you to approve, as for set
  bctl secret backup-hook set <command> [--secret NAME]... [--timeout 5m]
  bctl secret backup-hook show | clear | test | log
                                                  a command run after each verified backup (e.g. an upload), with the
                                                  backup in BEAGLE_BACKUP_FILE and only the named secrets set. Set on
                                                  the computer that runs BeagleTerm only

There is no command that prints a value: put it in a process's environment with "run" instead.
Exit codes for set/import/delivery/restore: 2 a variable or secret is not there, 3 already stored or undecided conflicts, 4 declined or unanswered.
With 1 the message says what went wrong; the vault may have been changed all the same when it says to check there.
"list" and "has" take --host wsl://… | ssh://… like "term", for another host; the rest work on this host.`

func cmdSecret(args []string) {
	if len(args) == 0 || args[0] == "--help" || args[0] == "-h" || args[0] == "help" {
		fmt.Fprintln(os.Stderr, secretUsage)
		if len(args) == 0 {
			os.Exit(1)
		}
		return
	}
	host, rest := takeHostFlag(args[1:])
	if (args[0] == "run" || args[0] == "set" || args[0] == "import" || args[0] == "delivery" || args[0] == "restore" || args[0] == "backup-hook" ||
		args[0] == "backup-status") && host != "" {
		fatal("secret " + args[0] + " works on this host; --host is for list and has")
	}
	c, err := connectForOp(host)
	if err != nil {
		fatal(err.Error())
	}
	defer c.Close()
	os.Exit(runSecret(c, args[0], rest, runChild, os.Stdout, os.Stderr))
}

type heldSecret struct {
	Name string `json:"name"`
	// Aliases are the other variables it is set as. A daemon from before aliases sends none, only
	// EnvName: the one variable it sets.
	Aliases   []string `json:"aliases"`
	EnvName   string   `json:"envName"`
	Delivery  string   `json:"delivery"`
	ExpiresAt *string  `json:"expiresAt"`
}

// aliases is what h is set as besides its name, from either kind of daemon.
func (h heldSecret) aliases() []string {
	if h.Aliases != nil {
		return h.Aliases
	}
	if h.EnvName != "" && h.EnvName != h.Name {
		return []string{h.EnvName}
	}
	return nil
}

// resolvedValue is one secret.resolve answer: a value and the variables to set it as.
type resolvedValue struct {
	Name      string   `json:"name"`
	Variables []string `json:"variables"`
	EnvName   string   `json:"envName"`
	Value     string   `json:"value"`
}

// variables to set: what the daemon says, or — a daemon from before aliases — its one envName.
func (v resolvedValue) variables() []string {
	if len(v.Variables) > 0 {
		return v.Variables
	}
	if v.EnvName != "" {
		return []string{v.EnvName}
	}
	return []string{v.Name}
}

type secretStatus struct {
	HasVault bool `json:"hasVault"`
	// AsksUser: a change to the vault from here waits for the user in the BeagleTerm window.
	AsksUser  bool             `json:"asksUser"`
	Held      []heldSecret     `json:"held"`
	Conflicts []secretConflict `json:"conflicts"`
}

// sayTheUserIsAsked tells where a change is going, before a call that may wait minutes for the user.
// hereOnly: a host without a vault refuses it and asks nobody.
func sayTheUserIsAsked(c caller, what string, hereOnly bool, errOut io.Writer) {
	raw, err := c.Call("secret.status", map[string]any{})
	if err != nil {
		return
	}
	var st secretStatus
	if json.Unmarshal(raw, &st) != nil {
		return
	}
	switch {
	case !st.HasVault && !hereOnly:
		fmt.Fprintf(errOut, "bctl: this host keeps no vault; approve %s in the BeagleTerm window…\n", what)
	case st.HasVault && st.AsksUser:
		fmt.Fprintf(errOut, "bctl: approve %s in the BeagleTerm window…\n", what)
	}
}

// secretConflict is a variable two held secrets would both set; the daemon sets it as neither.
type secretConflict struct {
	Variable string   `json:"variable"`
	Secrets  []string `json:"secrets"`
}

func (c secretConflict) secret(i int) string {
	if i < len(c.Secrets) {
		return c.Secrets[i]
	}
	return "?"
}

type resolvedSecrets struct {
	Values  []resolvedValue `json:"values"`
	Missing []string        `json:"missing"`
}

// childRunner starts argv with env added to this process's environment and returns its exit code.
type childRunner func(argv []string, env map[string]string) (int, error)

// runSecret is cmdSecret after the connection is open, returning the exit status; the tests drive it.
func runSecret(c caller, sub string, args []string, run childRunner, out, errOut io.Writer) int {
	fail := func(code int, format string, a ...any) int {
		return failSaidWith(code, errOut, "bctl: ", format, a...)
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
		fmt.Fprintln(tw, "NAME\tALIASES\tDELIVERY\tEXPIRES")
		for _, h := range st.Held {
			exp := "never (this computer)"
			if h.ExpiresAt != nil {
				exp = *h.ExpiresAt
			}
			aliases := strings.Join(h.aliases(), ",")
			if aliases == "" {
				aliases = "-"
			}
			fmt.Fprintf(tw, "%s\t%s\t%s\t%s\n", h.Name, aliases, h.Delivery, exp)
		}
		_ = tw.Flush()
		for _, c := range st.Conflicts {
			fmt.Fprintf(errOut, "bctl: %s and %s both set %s; it is set as neither (fix it in Settings > Secrets)\n",
				c.secret(0), c.secret(1), c.Variable)
		}
		return 0

	case "has":
		if len(args) != 1 {
			return fail(1, "usage: bctl secret has <name>")
		}
		st, _, err := status()
		if err != nil {
			return fail(1, "%v", err)
		}
		for _, h := range st.Held {
			if h.Name == args[0] {
				return 0
			}
		}
		for _, h := range st.Held {
			for _, a := range h.aliases() {
				if a == args[0] {
					return 0
				}
			}
		}
		return 1

	case "set", "import":
		return runSecretStore(c, sub, args, defaultStoreInput(), out, errOut)

	case "delivery":
		return runSecretDelivery(c, args, out, errOut)

	case "backup-status":
		return runBackupStatus(c, args, out, errOut)

	case "restore":
		return runSecretRestore(c, args, defaultBackupInput(), out, errOut)

	case "backup-hook":
		return runBackupHook(c, args, out, errOut)

	case "git-helper":
		return runGitHelper(c, args, readStdin, stdoutIsTerminal(), out, errOut)

	case "run":
		names, argv := splitAtDoubleDash(args)
		if argv == nil {
			return fail(1, "usage: bctl secret run [<name>...] -- <cmd> [args]")
		}
		allowMissing := hasFlag(names, "--allow-missing")
		names = dropFlag(names, "--allow-missing")
		askpass, names := takeStringFlag(names, "--askpass")
		askpassUser, names := takeStringFlag(names, "--askpass-user")
		for _, n := range names {
			if strings.HasPrefix(n, "-") {
				return fail(1, "secret run: unknown flag %s", n)
			}
		}
		params := map[string]any{}
		if len(names) > 0 {
			params["names"] = names
		} else if askpass != "" {
			params["names"] = []string{askpass} // checked now, so a missing one fails before the command runs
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
		if askpass != "" {
			// Asking only for the askpass secret must not hand the command every other one.
			if len(names) == 0 {
				res.Values = nil
			}
			self, err := os.Executable()
			if err != nil {
				return fail(1, "secret run --askpass: %v", err)
			}
			for k, v := range askpassEnv(self, askpass, askpassUser) {
				env[k] = v
			}
		}
		for _, v := range res.Values {
			for _, name := range v.variables() {
				env[name] = v.Value
			}
		}
		// The command may run for hours, and the connection has done its work: it gives its place back.
		if conn, ok := c.(io.Closer); ok {
			_ = conn.Close()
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
	defer leaveInterruptToChild()()
	err := cmd.Run()
	var exitErr *exec.ExitError
	if errors.As(err, &exitErr) {
		return childExitCode(exitErr), nil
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

// ---- askpass and the git credential helper -----------------------------------------------------
//
// Both hand a value to a program that asked for it over a pipe (ssh, sudo -A, git), which is their
// whole point; both refuse to print to a terminal, so a person or an agent running one by hand does
// not paint the value onto a screen and into its scrollback.

const askpassSecretVar, askpassUserVar = "BEAGLE_ASKPASS_SECRET", "BEAGLE_ASKPASS_USERNAME"

// askpassEnv points every askpass convention at this binary and names the secret it answers with.
func askpassEnv(self, secret, user string) map[string]string {
	env := map[string]string{
		"SSH_ASKPASS":         self,
		"SSH_ASKPASS_REQUIRE": "force",
		"SUDO_ASKPASS":        self,
		"GIT_ASKPASS":         self,
		askpassSecretVar:      secret,
	}
	if user != "" {
		env[askpassUserVar] = user
	}
	return env
}

// askpassMode: started with the secret named and no bctl command, i.e. as an askpass with its
// prompt as the only argument. A bctl command run inside `secret run --askpass` is still that
// command.
func askpassMode(argv []string, getenv func(string) string) bool {
	if getenv(askpassSecretVar) == "" {
		return false
	}
	return len(argv) < 2 || findCommand(argv[1]) == nil
}

func cmdAskpass(args []string) int {
	if stdoutIsTerminal() {
		fmt.Fprintln(os.Stderr, "bctl: askpass answers a program's prompt over a pipe, never a terminal")
		return 1
	}
	prompt := strings.Join(args, " ")
	if user := os.Getenv(askpassUserVar); user != "" && strings.Contains(strings.ToLower(prompt), "username") {
		fmt.Println(user)
		return 0
	}
	c, err := ConnectDaemon()
	if err != nil {
		fmt.Fprintln(os.Stderr, "bctl askpass:", err)
		return 1
	}
	defer c.Close()
	value, ok, err := resolveOne(c, os.Getenv(askpassSecretVar))
	if err != nil || !ok {
		fmt.Fprintln(os.Stderr, "bctl askpass: the secret is not held on this host")
		return 1
	}
	fmt.Println(value)
	return 0
}

func resolveOne(c caller, name string) (string, bool, error) {
	raw, err := c.Call("secret.resolve", map[string]any{"names": []string{name}})
	if err != nil {
		return "", false, err
	}
	var res resolvedSecrets
	if err := json.Unmarshal(raw, &res); err != nil {
		return "", false, err
	}
	if len(res.Values) == 0 {
		return "", false, nil
	}
	return res.Values[0].Value, true, nil
}

// defaultGitSecrets is which secret answers for a host when --secret is not given: the variables
// those hosts' own CLIs read.
var defaultGitSecrets = map[string][]string{
	"github.com": {"GITHUB_TOKEN", "GH_TOKEN"},
	"gitlab.com": {"GITLAB_TOKEN"},
}

// runGitHelper speaks git's credential-helper protocol (gitcredentials(7)): on `get`, read
// key=value lines and answer username/password when the host's secret is held; say nothing
// otherwise, so git moves on to the next helper or its prompt. `store` and `erase` are no-ops —
// the vault, not git, owns the value.
func runGitHelper(c caller, args []string, stdin func() (string, error), toTerminal bool, out, errOut io.Writer) int {
	secret, rest := takeStringFlag(args, "--secret")
	user, rest := takeStringFlag(rest, "--username")
	if len(rest) != 1 {
		fmt.Fprintln(errOut, "usage: bctl secret git-helper [--secret <name>] [--username <u>] get|store|erase")
		return 1
	}
	if rest[0] != "get" {
		return 0
	}
	if toTerminal {
		fmt.Fprintln(errOut, "bctl: git-helper answers git over a pipe, never a terminal")
		return 1
	}
	text, err := stdin()
	if err != nil {
		return 0
	}
	fields := map[string]string{}
	for _, line := range strings.Split(text, "\n") {
		if k, v, ok := strings.Cut(strings.TrimRight(line, "\r"), "="); ok {
			fields[k] = v
		}
	}
	if fields["protocol"] != "" && fields["protocol"] != "https" {
		return 0
	}
	candidates := defaultGitSecrets[strings.ToLower(fields["host"])]
	if secret != "" {
		candidates = []string{secret}
	}
	for _, name := range candidates {
		value, ok, err := resolveOne(c, name)
		if err != nil || !ok {
			continue
		}
		if user == "" {
			user = fields["username"]
		}
		if user == "" {
			user = "x-access-token"
		}
		fmt.Fprintf(out, "username=%s\npassword=%s\n", user, value)
		return 0
	}
	return 0
}

func stdoutIsTerminal() bool {
	st, err := os.Stdout.Stat()
	return err == nil && st.Mode()&os.ModeCharDevice != 0
}
