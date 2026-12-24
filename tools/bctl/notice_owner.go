package main

import (
	"encoding/json"
	"errors"
	"fmt"
	"io/fs"
	"os"
	"path/filepath"
	"regexp"
	"strings"
)

// `bctl notice post --owner NAME`: a program a timer starts is a new process on every run, so it proves by a secret,
// not by its terminal, that a notice is its own. The session server hands the secret out (notice.owner) and keeps only its
// hash on the notices posted with it; here it is one file per name, made for this user only (on Windows: whoever can read
// the state folder).

var (
	noticeOwnerNameRe   = regexp.MustCompile(`^[A-Za-z0-9][A-Za-z0-9_.-]{0,63}$`)
	noticeOwnerSecretRe = regexp.MustCompile(`^nto_[0-9a-f]{64}$`)
)

// Windows opens a device under these names, whatever the folder and the extension.
var windowsDeviceRe = regexp.MustCompile(`^(con|prn|aux|nul|com[0-9]|lpt[0-9])(\..*)?$`)

// noticeOwnerFile is the file a name's secret is in, the same one on every system: names that differ in case only share it.
func noticeOwnerFile(name string) (string, error) {
	file := strings.ToLower(name)
	if !noticeOwnerNameRe.MatchString(name) || strings.HasSuffix(name, ".") || windowsDeviceRe.MatchString(file) {
		return "", fmt.Errorf("--owner %q: letters, digits, '.', '_' and '-', at most 64, no '.' at the end, and no name Windows keeps for a device", name)
	}
	return file, nil
}

func noticeOwnersDir() string {
	return filepath.Join(stateDir(currentPathSettings()), "notice-owners")
}

// readNoticeOwner is the owner's secret, or "" when it has none yet.
func readNoticeOwner(dir, name string) (string, error) {
	path := filepath.Join(dir, name)
	b, err := os.ReadFile(path)
	if errors.Is(err, fs.ErrNotExist) {
		return "", nil
	}
	if err != nil {
		return "", fmt.Errorf("the owner secret cannot be read: %w", err)
	}
	secret := strings.TrimSpace(string(b))
	if !noticeOwnerSecretRe.MatchString(secret) {
		return "", fmt.Errorf("%s is not an owner secret; move it away to get a new one (notices posted with the old one stay until they are cleared)", path)
	}
	return secret, nil
}

var linkFile = os.Link // a test's file system may have none

// keepNoticeOwner keeps a new secret and returns the one to use: of two first runs at once, the first to write wins and the
// other uses it too. The file appears whole or not at all.
func keepNoticeOwner(dir, name, secret string) (string, error) {
	if err := os.MkdirAll(dir, 0o700); err != nil {
		return "", err
	}
	tmp, err := os.CreateTemp(dir, ".new-*") // mode 600
	if err != nil {
		return "", err
	}
	defer os.Remove(tmp.Name())
	_, err = tmp.WriteString(secret + "\n")
	if err == nil {
		err = tmp.Sync()
	}
	if cerr := tmp.Close(); err == nil {
		err = cerr
	}
	if err != nil {
		return "", err
	}
	path := filepath.Join(dir, name)
	if err := linkFile(tmp.Name(), path); err != nil && !errors.Is(err, fs.ErrExist) {
		// A file system without hard links (exFAT, some network drives). A run that reads in the moment between the two steps
		// finds half a secret and says so; the next one is fine.
		f, err := os.OpenFile(path, os.O_CREATE|os.O_EXCL|os.O_WRONLY, 0o600)
		if err == nil {
			_, err = f.WriteString(secret + "\n")
			if cerr := f.Close(); err == nil {
				err = cerr
			}
			if err != nil {
				os.Remove(path)
			}
		}
		if err != nil && !errors.Is(err, fs.ErrExist) {
			return "", err
		}
	}
	kept, err := readNoticeOwner(dir, name)
	if err == nil && kept == "" {
		err = errors.New("it was removed while it was written")
	}
	return kept, err
}

// noticeOwnerParam is the request's "owner", or nil when there is nothing to prove with: with issue false, when the name has
// no secret here yet; with issue true, when the server is too old to give one out (old is then true).
func noticeOwnerParam(c caller, dir, name string, issue bool) (param map[string]any, old bool, err error) {
	file, err := noticeOwnerFile(name)
	if err != nil {
		return nil, false, err
	}
	secret, err := readNoticeOwner(dir, file)
	if err != nil {
		return nil, false, err
	}
	if secret == "" {
		if !issue {
			return nil, false, nil
		}
		raw, err := c.Call("notice.owner", map[string]any{})
		if rpc := (*RPCError)(nil); errors.As(err, &rpc) && rpc.Code == -32601 {
			return nil, true, nil
		}
		if err != nil {
			return nil, false, errors.New(noticeRefusalText(err))
		}
		var reply struct {
			Secret string `json:"secret"`
		}
		if json.Unmarshal(raw, &reply) != nil || !noticeOwnerSecretRe.MatchString(reply.Secret) {
			return nil, false, errors.New("the session server's reply holds no owner secret")
		}
		if secret, err = keepNoticeOwner(dir, file, reply.Secret); err != nil {
			return nil, false, fmt.Errorf("the owner secret cannot be kept: %w", err)
		}
	}
	return map[string]any{"name": name, "secret": secret}, false, nil
}
