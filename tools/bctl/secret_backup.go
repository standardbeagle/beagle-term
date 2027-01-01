package main

import (
	"bufio"
	"encoding/base64"
	"encoding/json"
	"errors"
	"fmt"
	"io"
	"os"
	"path/filepath"
	"sort"
	"strings"
	"time"
)

// bctl secret backup-status / restore / backup-hook — the vault's backups (docs/design/secrets/SPEC.md §4.4, §4.5).
//
// The vault and its backups belong to the local daemon (the computer that runs BeagleTerm). On a WSL or
// SSH host, `restore` decrypts there and the secrets go to the window for approval exactly like
// `secret set`; `backup-status` and `backup-hook` answer "not here", because a hook runs commands on the
// user's own computer and a host may not even ask for one. A restore from a terminal of the local daemon is
// approved in the window too.

// maxBackupBytes mirrors SecretBackupFile.MaxBytes: a bigger file is refused before it is read.
const maxBackupBytes = 16 * 1024 * 1024

// backupInput is where restore reads the recovery key and conflict choices from; tests replace it.
type backupInput struct {
	getenv     func(string) (string, bool)
	readFile   func(path string) ([]byte, error)
	stdinIsTTY bool
	promptKey  func(prompt string) (string, error)
	promptLine func(prompt string) (string, error)
}

func defaultBackupInput() backupInput {
	st, err := os.Stdin.Stat()
	return backupInput{
		getenv:     os.LookupEnv,
		readFile:   readBoundedFile,
		stdinIsTTY: err == nil && st.Mode()&os.ModeCharDevice != 0,
		promptKey:  promptHidden,
		promptLine: func(prompt string) (string, error) {
			fmt.Fprint(os.Stderr, prompt)
			line, err := bufio.NewReader(os.Stdin).ReadString('\n')
			if err != nil && line == "" {
				return "", err
			}
			return strings.TrimSpace(line), nil
		},
	}
}

func readBoundedFile(path string) ([]byte, error) {
	info, err := os.Stat(path)
	if err != nil {
		return nil, err
	}
	if info.IsDir() {
		return nil, fmt.Errorf("%s is a folder, not a backup file", path)
	}
	if info.Size() > maxBackupBytes {
		return nil, fmt.Errorf("%s is too large to be a BeagleTerm backup", path)
	}
	return os.ReadFile(path)
}

type backupStatus struct {
	State    string `json:"state"`
	Instance string `json:"instance"`
	Machine  string `json:"machine"`
	Recovery *struct {
		ShortID   string `json:"shortId"`
		CreatedAt string `json:"createdAt"`
	} `json:"recovery"`
	Folder             *string `json:"folder"`
	LastSuccessAt      *string `json:"lastSuccessAt"`
	LastFile           *string `json:"lastFile"`
	LastFailureAt      *string `json:"lastFailureAt"`
	LastFailureMessage *string `json:"lastFailureMessage"`
	Hook               *struct {
		Command        string   `json:"command"`
		Secrets        []string `json:"secrets"`
		TimeoutSeconds int      `json:"timeoutSeconds"`
	} `json:"hook"`
	HookState *struct {
		LastSuccessAt *string `json:"lastSuccessAt"`
		LastFailureAt *string `json:"lastFailureAt"`
		LastOutcome   *string `json:"lastOutcome"`
		LastMessage   *string `json:"lastMessage"`
		LastExitCode  *int    `json:"lastExitCode"`
	} `json:"hookState"`
}

// rpcFail prints an RPC refusal (its message is written for the user) and returns code.
func rpcFail(errOut io.Writer, err error, code int) int {
	var rpcErr *RPCError
	if errors.As(err, &rpcErr) {
		if rpcErr.Code == -32601 {
			fmt.Fprintln(errOut, "bctl: this BeagleTerm's session server is older than secret backups; update it")
			return 1
		}
		fmt.Fprintf(errOut, "bctl: %s\n", rpcErr.Message)
		return code
	}
	fmt.Fprintf(errOut, "bctl: %v\n", err)
	return 1
}

func runBackupStatus(c caller, args []string, out, errOut io.Writer) int {
	raw, err := c.Call("secret.backup.status", map[string]any{})
	if err != nil {
		return rpcFail(errOut, err, 1)
	}
	if hasFlag(args, "--json") {
		fmt.Fprintln(out, string(raw))
		return 0
	}
	var st backupStatus
	if err := json.Unmarshal(raw, &st); err != nil {
		return rpcFail(errOut, err, 1)
	}
	if st.Recovery != nil {
		fmt.Fprintf(out, "recovery key   Key %s, made %s\n", st.Recovery.ShortID, shortDate(st.Recovery.CreatedAt))
	} else {
		fmt.Fprintln(out, "recovery key   NOT SET: no backup can be written (Settings > Secrets > Set up recovery key)")
	}
	if st.Folder != nil {
		fmt.Fprintf(out, "folder         %s\n", *st.Folder)
	} else {
		fmt.Fprintln(out, "folder         not chosen (Settings > Secrets > Backup folder)")
	}
	if st.LastSuccessAt != nil {
		fmt.Fprintf(out, "last backup    %s  %s\n", *st.LastSuccessAt, deref(st.LastFile))
	} else {
		fmt.Fprintln(out, "last backup    none yet")
	}
	if st.LastFailureAt != nil {
		fmt.Fprintf(out, "FAILING        since %s: %s\n", *st.LastFailureAt, deref(st.LastFailureMessage))
	}
	if st.Hook != nil {
		fmt.Fprintf(out, "after backup   %s\n", st.Hook.Command)
		if len(st.Hook.Secrets) > 0 {
			fmt.Fprintf(out, "  with         %s\n", strings.Join(st.Hook.Secrets, ", "))
		}
		if h := st.HookState; h != nil && h.LastOutcome != nil {
			if *h.LastOutcome == "ok" {
				fmt.Fprintf(out, "  last run     ok at %s\n", deref(h.LastSuccessAt))
			} else {
				fmt.Fprintf(out, "  LAST RUN     FAILED at %s: %s\n", deref(h.LastFailureAt), deref(h.LastMessage))
			}
		}
	}
	fmt.Fprintf(out, "state          %s (instance %s, machine %s)\n", st.State, st.Instance, st.Machine)
	if st.State == "failing" || st.State == "no-recovery-key" || st.State == "stale" {
		return 2
	}
	return 0
}

func shortDate(iso string) string {
	if t, err := time.Parse(time.RFC3339, iso); err == nil {
		return userFormats().day(t)
	}
	return iso
}

type restoreItem struct {
	Name            string  `json:"name"`
	Status          string  `json:"status"`
	BackupUpdatedAt string  `json:"backupUpdatedAt"`
	LocalUpdatedAt  *string `json:"localUpdatedAt"`
	Newer           *string `json:"newer"`
}

type restorePreview struct {
	From struct {
		Instance  string `json:"instance"`
		Machine   string `json:"machine"`
		CreatedAt string `json:"createdAt"`
		ShortID   string `json:"shortId"`
	} `json:"from"`
	HasVault bool          `json:"hasVault"`
	Secrets  []restoreItem `json:"secrets"`
}

const restoreUsage = "usage: bctl secret restore <file> [--keep newer|local|backup] [--key-from-env VAR] [--replace]"

func runSecretRestore(c caller, args []string, in backupInput, out, errOut io.Writer) int {
	fail := func(code int, format string, a ...any) int {
		return failSaidWith(code, errOut, "bctl: ", format, a...)
	}
	keep, args := takeStringFlag(args, "--keep")
	keyEnv, args := takeStringFlag(args, "--key-from-env")
	replace := hasFlag(args, "--replace")
	args = dropFlag(args, "--replace")
	if keep != "" && keep != "newer" && keep != "local" && keep != "backup" {
		return fail(1, "--keep is newer, local or backup")
	}
	if len(args) != 1 || strings.HasPrefix(args[0], "-") {
		return fail(1, restoreUsage)
	}
	path := args[0]
	data, err := in.readFile(path)
	if err != nil {
		return fail(1, "secret restore: %v", err)
	}
	content := base64.StdEncoding.EncodeToString(data)

	var st secretStatus
	if raw, err := c.Call("secret.status", map[string]any{}); err == nil {
		if json.Unmarshal(raw, &st) != nil {
			st = secretStatus{}
		}
	}

	var key string
	if keyEnv != "" {
		v, ok := in.getenv(keyEnv)
		if !ok || v == "" {
			return fail(2, "secret restore: %s is not set in this environment", keyEnv)
		}
		key = v
	} else {
		if !st.HasVault {
			fmt.Fprintln(errOut, "bctl: this host keeps no vault. The backup is opened HERE, so you are typing your recovery key on this host;\n"+
				"  the secrets then go to the BeagleTerm window for you to approve, allowed on that computer and this host.")
		}
		if key, err = in.promptKey("Recovery key (not shown): "); err != nil {
			return fail(1, "secret restore: %v", err)
		}
	}

	if !st.HasVault {
		fmt.Fprintln(errOut, "bctl: approve storing them in the BeagleTerm window…")
		params := map[string]any{"content": content, "recoveryKey": key}
		if replace {
			params["replace"] = true
		}
		raw, err := c.Call("secret.restore", params)
		if err != nil {
			var rpcErr *RPCError
			if errors.As(err, &rpcErr) {
				switch rpcErr.Reason() {
				case "exists":
					var d struct {
						Names []string `json:"names"`
					}
					_ = json.Unmarshal(rpcErr.Data, &d)
					return fail(3, "already in the vault: %s (pass --replace to overwrite)", strings.Join(d.Names, ", "))
				case "declined", "dismissed", "unanswered":
					return fail(4, "%s", rpcErr.Message)
				}
			}
			return rpcFail(errOut, err, 1)
		}
		var res struct {
			Stored []string `json:"stored"`
		}
		_ = json.Unmarshal(raw, &res)
		for _, n := range res.Stored {
			fmt.Fprintf(out, "restored %s\n", n)
		}
		return 0
	}

	raw, err := c.Call("secret.restore.inspect", map[string]any{"content": content, "recoveryKey": key})
	if err != nil {
		return rpcFail(errOut, err, 1)
	}
	var preview restorePreview
	if err := json.Unmarshal(raw, &preview); err != nil {
		return fail(1, "secret restore: %v", err)
	}
	fmt.Fprintf(errOut, "backup of %d secret(s) from %s (%s), written %s, Key %s\n",
		len(preview.Secrets), preview.From.Machine, preview.From.Instance, preview.From.CreatedAt, preview.From.ShortID)

	choices := map[string]string{}
	var undecided []restoreItem
	for _, s := range preview.Secrets {
		if s.Status == "conflict" {
			undecided = append(undecided, s)
		}
	}
	sort.Slice(undecided, func(i, j int) bool { return undecided[i].Name < undecided[j].Name })
	onConflict := "ask"
	switch {
	case keep != "":
		onConflict = keep
	case len(undecided) > 0 && in.stdinIsTTY:
		for _, s := range undecided {
			newer := deref(s.Newer)
			def := "b"
			if newer == "local" {
				def = "l"
			}
			for {
				ans, err := in.promptLine(fmt.Sprintf("%s differs: keep the [b]ackup's (changed %s) or [l]ocal (changed %s)? newer is %s [%s] ",
					s.Name, s.BackupUpdatedAt, deref(s.LocalUpdatedAt), newer, def))
				if err != nil {
					return fail(1, "secret restore: %v", err)
				}
				if ans == "" {
					ans = def
				}
				if ans == "b" || ans == "backup" {
					choices[s.Name] = "backup"
					break
				}
				if ans == "l" || ans == "local" {
					choices[s.Name] = "local"
					break
				}
			}
		}
	case len(undecided) > 0:
		names := make([]string, 0, len(undecided))
		for _, s := range undecided {
			names = append(names, s.Name)
		}
		return fail(3, "these differ from this computer's: %s; nothing was restored. Run on a terminal to choose each, "+
			"or pass --keep newer|local|backup", strings.Join(names, ", "))
	}

	params := map[string]any{"content": content, "recoveryKey": key, "onConflict": onConflict}
	if len(choices) > 0 {
		params["choices"] = choices
	}
	if st.AsksUser {
		fmt.Fprintln(errOut, "bctl: approve the restore in the BeagleTerm window…")
	}
	raw, err = c.Call("secret.restore", params)
	if err != nil {
		var rpcErr *RPCError
		if errors.As(err, &rpcErr) {
			switch rpcErr.Reason() {
			case "conflicts":
				return rpcFail(errOut, err, 3)
			case "declined", "dismissed", "unanswered":
				return rpcFail(errOut, err, 4)
			}
		}
		return rpcFail(errOut, err, 1)
	}
	var res struct {
		Added     []string `json:"added"`
		Replaced  []string `json:"replaced"`
		KeptLocal []string `json:"keptLocal"`
		Same      []string `json:"same"`
		Recovery  string   `json:"recovery"`
	}
	_ = json.Unmarshal(raw, &res)
	for _, n := range res.Added {
		fmt.Fprintf(out, "added %s\n", n)
	}
	for _, n := range res.Replaced {
		fmt.Fprintf(out, "replaced %s\n", n)
	}
	for _, n := range res.KeptLocal {
		fmt.Fprintf(out, "kept %s (this computer's)\n", n)
	}
	if len(res.Same) > 0 {
		fmt.Fprintf(out, "%d already here and identical\n", len(res.Same))
	}
	switch res.Recovery {
	case "adopted":
		fmt.Fprintln(errOut, "this computer now uses that recovery key, so its backups open with the same key")
	case "kept":
		fmt.Fprintln(errOut, "this computer keeps its own recovery key; its backups need that one")
	case "not-adopted":
		fmt.Fprintln(errOut, "the recovery key could not be saved here; set one up in Settings > Secrets so backups continue")
	}
	return 0
}

const backupHookUsage = `usage: bctl secret backup-hook set <command> [--secret NAME]... [--timeout 5m]
       bctl secret backup-hook show | clear | test | log`

func runBackupHook(c caller, args []string, out, errOut io.Writer) int {
	if len(args) == 0 {
		fmt.Fprintln(errOut, backupHookUsage)
		return 1
	}
	switch args[0] {
	case "set":
		secrets, rest := takeAllFlag(args[1:], "--secret")
		timeout, rest := takeStringFlag(rest, "--timeout")
		if len(rest) == 0 {
			fmt.Fprintln(errOut, backupHookUsage)
			return 1
		}
		params := map[string]any{"command": strings.Join(rest, " "), "secrets": secrets}
		if secrets == nil {
			params["secrets"] = []string{}
		}
		if timeout != "" {
			d, err := time.ParseDuration(timeout)
			if err != nil || d <= 0 {
				fmt.Fprintln(errOut, "bctl: --timeout is a duration like 90s, 5m or 1h")
				return 1
			}
			params["timeoutSeconds"] = int(d.Seconds())
		}
		sayTheUserIsAsked(c, "the command", true, errOut)
		if _, err := c.Call("secret.backup.hook.set", params); err != nil {
			var rpcErr *RPCError
			if errors.As(err, &rpcErr) {
				var d struct {
					Reason string `json:"reason"`
				}
				_ = json.Unmarshal(rpcErr.Data, &d)
				switch d.Reason {
				case "declined", "dismissed", "unanswered":
					return rpcFail(errOut, err, 4)
				}
			}
			return rpcFail(errOut, err, 1)
		}
		fmt.Fprintf(out, "after each backup: %s\n", params["command"])
		return 0
	case "clear":
		if _, err := c.Call("secret.backup.hook.clear", map[string]any{}); err != nil {
			return rpcFail(errOut, err, 1)
		}
		fmt.Fprintln(out, "no command runs after backups now")
		return 0
	case "show":
		raw, err := c.Call("secret.backup.status", map[string]any{})
		if err != nil {
			return rpcFail(errOut, err, 1)
		}
		var st backupStatus
		_ = json.Unmarshal(raw, &st)
		if st.Hook == nil {
			fmt.Fprintln(out, "no command runs after backups")
			return 0
		}
		fmt.Fprintf(out, "command   %s\nsecrets   %s\ntimeout   %ds\n", st.Hook.Command, strings.Join(st.Hook.Secrets, ", "), st.Hook.TimeoutSeconds)
		if h := st.HookState; h != nil && h.LastOutcome != nil {
			fmt.Fprintf(out, "last run  %s (%s)\n", deref(h.LastMessage), *h.LastOutcome)
		}
		return 0
	case "test":
		fmt.Fprintln(errOut, "bctl: running the hook against the newest backup (BEAGLE_BACKUP_REASON=test)…")
		raw, err := c.Call("secret.backup.hook.test", map[string]any{})
		if err != nil {
			return rpcFail(errOut, err, 1)
		}
		var r struct {
			Run struct {
				OK      bool   `json:"ok"`
				Message string `json:"message"`
			} `json:"run"`
		}
		_ = json.Unmarshal(raw, &r)
		if !r.Run.OK {
			fmt.Fprintf(errOut, "bctl: the hook failed: %s (bctl secret backup-hook log)\n", r.Run.Message)
			return 2
		}
		fmt.Fprintln(out, "the hook ran and exited 0")
		return 0
	case "log":
		raw, err := c.Call("secret.backup.hook.log", map[string]any{})
		if err != nil {
			return rpcFail(errOut, err, 1)
		}
		var r struct {
			Log  string `json:"log"`
			Path string `json:"path"`
		}
		_ = json.Unmarshal(raw, &r)
		if r.Path != "" {
			fmt.Fprintf(errOut, "%s\n", filepath.Clean(r.Path))
		}
		fmt.Fprint(out, r.Log)
		return 0
	}
	fmt.Fprintln(errOut, backupHookUsage)
	return 1
}
