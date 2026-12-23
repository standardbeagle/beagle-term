package main

import (
	"encoding/json"
	"os"
	"path/filepath"
	"runtime"
	"strings"
	"testing"
)

// TestMain keeps a developer's own paths.conf and location variables out of every test in the
// package, as the C# test assembly's TestPathSettingsIsolation does.
func TestMain(m *testing.M) {
	// A file that does not exist, named in the package directory (go test's working directory): nothing is
	// created, and nothing in the shared temp directory is named (test-hygiene R9).
	absent, err := filepath.Abs("bctl-test-no-paths.conf.absent")
	if err != nil {
		panic(err)
	}
	os.Setenv(pathsFileVariable, absent)
	for _, info := range pathSettingInfos {
		os.Unsetenv(info.Variable)
	}
	// The developer's own session server must not decide what a test reads.
	userFormats = func() viewerFormats { return viewerFormats{Locale: "en-GB", TimeZone: "UTC", HourCycle: "h23"} }
	os.Exit(m.Run())
}

type pathVectors struct {
	Home               string `json:"home"`
	MaxSocketPathBytes int    `json:"maxSocketPathBytes"`
	Settings           []struct {
		Name     string              `json:"name"`
		Env      map[string]string   `json:"env"`
		File     *string             `json:"file"`
		Expected map[string][]string `json:"expected"`
		Problems int                 `json:"problems"`
	} `json:"settings"`
	Sockets []struct {
		Name       string `json:"name"`
		SocketName string `json:"socketName"`
		Input      struct {
			RuntimeRoot   *string `json:"runtimeRoot"`
			XdgRuntimeDir *string `json:"xdgRuntimeDir"`
			TempDir       string  `json:"tempDir"`
			UserTag       string  `json:"userTag"`
			Instance      string  `json:"instance"`
		} `json:"input"`
		Expected *string `json:"expected"`
	} `json:"sockets"`
	InstanceRoot string `json:"instanceRoot"`
	Instances    []struct {
		Name              string `json:"name"`
		Input             string `json:"input"`
		Normalized        string `json:"normalized"`
		ServerDirName     string `json:"serverDirName"`
		InstanceDirectory string `json:"instanceDirectory"`
	} `json:"instances"`
	UserTags []struct {
		Name     string            `json:"name"`
		OS       string            `json:"os"`
		UID      *int              `json:"uid"`
		Env      map[string]string `json:"env"`
		Account  *string           `json:"account"`
		Expected string            `json:"expected"`
	} `json:"userTags"`
}

// The vectors BeagleTerm.Core's PathSettingsTests are held to: the two implementations agree or
// one of them goes red.
func loadPathVectors(t *testing.T) pathVectors {
	t.Helper()
	data, err := os.ReadFile(filepath.Join("..", "..", "tests", "fixtures", "paths-vectors.json"))
	if err != nil {
		t.Fatal(err)
	}
	var v pathVectors
	if err := json.Unmarshal(data, &v); err != nil {
		t.Fatal(err)
	}
	return v
}

func slashes(p string) string { return strings.ReplaceAll(p, `\`, "/") }

func TestPathSettingsMatchTheSharedVectors(t *testing.T) {
	v := loadPathVectors(t)
	const file = "/home/u/.config/beagleterm/paths.conf"
	for _, c := range v.Settings {
		t.Run(c.Name, func(t *testing.T) {
			s := resolvePathSettings(func(k string) string { return c.Env[k] }, file, c.File, v.Home)
			for _, info := range pathSettingInfos {
				got, ok := s.get(info.Key)
				want, expected := c.Expected[info.Key]
				if !expected {
					if ok {
						t.Errorf("%s: expected default, got %+v", info.Key, got)
					}
					continue
				}
				if !ok {
					t.Fatalf("%s: expected %v, got default", info.Key, want)
				}
				source := want[1]
				if strings.HasPrefix(source, "F:") {
					source = file + ":" + source[2:]
				}
				if slashes(got.Value) != want[0] || got.Source != source {
					t.Errorf("%s: got %+v, want %v from %s", info.Key, got, want[0], source)
				}
			}
			if len(s.Problems) != c.Problems {
				t.Errorf("problems: got %d %v, want %d", len(s.Problems), s.Problems, c.Problems)
			}
		})
	}
}

func TestSocketPathsMatchTheSharedVectors(t *testing.T) {
	v := loadPathVectors(t)
	if v.MaxSocketPathBytes != maxSocketPathBytes {
		t.Fatalf("vectors use a %d-byte limit, bctl %d", v.MaxSocketPathBytes, maxSocketPathBytes)
	}
	deref := func(p *string) string {
		if p == nil {
			return ""
		}
		return *p
	}
	for _, c := range v.Sockets {
		t.Run(c.Name, func(t *testing.T) {
			in := socketInputs{deref(c.Input.RuntimeRoot), deref(c.Input.XdgRuntimeDir), c.Input.TempDir, c.Input.UserTag, c.Input.Instance}
			got, err := buildSocketPath(c.SocketName, in)
			if c.Expected == nil {
				if err == nil {
					t.Fatalf("expected no path to fit, got %s", got)
				}
				return
			}
			if err != nil || slashes(got) != *c.Expected {
				t.Fatalf("got %q (%v), want %q", got, err, *c.Expected)
			}
		})
	}
}

// A daemon whose temp dir is too long for its natural socket directory binds in the short bt-
// folder, and its discovery file is there under a digest name; bctl used to look only for
// <natural dir>/local-server.info and so found nothing on exactly those machines.
func TestDiscoverDaemonFindsAShortenedDiscoveryFile(t *testing.T) {
	if runtime.GOOS == "windows" {
		t.Skip("os.TempDir reads TMP/TEMP there; the rule itself is covered by the shared vectors")
	}
	base := shortTempDir(t)
	// 66 bytes and a named instance: neither <tmp>/beagle-term-<account>-<instance> nor its compact form leaves room
	// for a socket, however short the account's name; <tmp>/bt-xxxxxxxx/<digest>.sock is exactly 100.
	const tmpLen = 66
	tmp := filepath.Join(base, strings.Repeat("t", max(1, tmpLen-len(base)-1)))
	if len(tmp) != tmpLen {
		t.Skipf("system temp dir too long (%s)", base)
	}
	t.Setenv("BEAGLE_DAEMON_SOCKET", "")
	t.Setenv("BEAGLETERM_INSTANCE", "longer-name")
	t.Setenv("XDG_RUNTIME_DIR", "")
	t.Setenv("TMPDIR", tmp)

	sock, err := buildSocketPath("local-server", currentSocketInputs(currentPathSettings()))
	if err != nil {
		t.Fatal(err)
	}
	if !strings.HasPrefix(filepath.Base(filepath.Dir(sock)), "bt-") {
		t.Fatalf("expected the short-folder fallback, got %s", sock)
	}
	if err := os.MkdirAll(filepath.Dir(sock), 0o700); err != nil {
		t.Fatal(err)
	}
	info := strings.TrimSuffix(sock, ".sock") + ".info"
	if err := os.WriteFile(info, []byte("/some/where.sock\n123\n"), 0o600); err != nil {
		t.Fatal(err)
	}

	ep, err := DiscoverDaemon()
	if err != nil || ep.SocketPath != "/some/where.sock" {
		t.Fatalf("got %+v, %v", ep, err)
	}
}

func TestPathsFileRuntimeKeyMovesDiscovery(t *testing.T) {
	home := t.TempDir()
	conf := filepath.Join(home, "paths.conf")
	if err := os.WriteFile(conf, []byte("# mine\nruntime = "+home+"/rt\n"), 0o600); err != nil {
		t.Fatal(err)
	}
	t.Setenv(pathsFileVariable, conf)
	t.Setenv("BEAGLETERM_INSTANCE", "dev")

	if got := daemonRuntimeDir(); got != filepath.Join(home, "rt", "dev") {
		t.Fatalf("got %s", got)
	}
}

// Instance names normalise, name their server directory and their per-instance directories exactly
// as BeagleTermPaths does; the relay goes to that server directory and state (control.json) is per
// instance.
func TestInstancesMatchTheSharedVectors(t *testing.T) {
	v := loadPathVectors(t)
	if len(v.Instances) == 0 {
		t.Fatal("no instance vectors")
	}
	for _, c := range v.Instances {
		t.Run(c.Name, func(t *testing.T) {
			if got := normalizeInstance(c.Input); got != c.Normalized {
				t.Errorf("normalizeInstance: %q, want %q", got, c.Normalized)
			}
			if got := normalizeInstance(normalizeInstance(c.Input)); got != normalizeInstance(c.Input) {
				t.Errorf("normalizeInstance is not a fixed point: %q", got)
			}
			if got := serverDirNameFor(c.Input); got != c.ServerDirName {
				t.Errorf("serverDirNameFor: %q, want %q", got, c.ServerDirName)
			}
			if got := slashes(instanceDirectory(v.InstanceRoot, c.Input)); got != c.InstanceDirectory {
				t.Errorf("instanceDirectory: %q, want %q", got, c.InstanceDirectory)
			}
			// relayCommand hands relayScript the normalised name, as ConnectHost does.
			if script := relayScript(normalizeInstance(c.Input)); !strings.Contains(script, "$HOME/"+c.ServerDirName+"/workspace-server ") {
				t.Errorf("relay does not go to %s: %s", c.ServerDirName, script)
			}
		})
	}
}

func TestStateDirectoryIsPerInstance(t *testing.T) {
	s := resolvePathSettings(func(string) string { return "" }, "/none", nil, "/home/u")
	root := stateRoot(s, "", "/home/u")
	if slashes(root) != "/home/u/.local/state/beagle-term" {
		t.Fatalf("root %q", root)
	}
	if got := slashes(stateRoot(s, "/xdg", "/home/u")); got != "/xdg/beagle-term" {
		t.Fatalf("xdg root %q", got)
	}
	t.Setenv("BEAGLETERM_INSTANCE", "E2E")
	t.Setenv("XDG_STATE_HOME", "/xdg")
	t.Setenv("BEAGLE_PATHS_FILE", filepath.Join(t.TempDir(), "missing.conf"))
	t.Setenv("BEAGLE_STATE_DIR", "")
	if got := slashes(getInfoPath()); got != "/xdg/beagle-term/instances/e2e/control.json" {
		t.Fatalf("control.json for a named instance: %q", got)
	}
}

func TestUserTagsMatchTheSharedVectors(t *testing.T) {
	v := loadPathVectors(t)
	if len(v.UserTags) == 0 {
		t.Fatal("no user tag vectors")
	}
	for _, c := range v.UserTags {
		t.Run(c.Name, func(t *testing.T) {
			account, uid := "", -1
			if c.Account != nil {
				account = *c.Account
			}
			if c.UID != nil {
				uid = *c.UID
			}
			if got := userTagFrom(func(k string) string { return c.Env[k] }, account, uid); got != c.Expected {
				t.Errorf("userTagFrom: %q, want %q", got, c.Expected)
			}
		})
	}
}

// The daemon of an earlier build is under beagle-term-<UID> when UID is exported and there is no
// XDG_RUNTIME_DIR. It is still found there after bctl alone was upgraded, after this build's own place.
func TestDiscoverDaemonFindsAnEarlierBuildsDaemonUnderItsUid(t *testing.T) {
	tmp := shortTempDir(t)
	t.Setenv("BEAGLE_DAEMON_SOCKET", "")
	t.Setenv("BEAGLETERM_INSTANCE", "")
	t.Setenv("XDG_RUNTIME_DIR", "")
	t.Setenv("TMPDIR", tmp)
	t.Setenv("TMP", tmp)
	t.Setenv("UID", "4242")
	write := func(dir, socket string) {
		t.Helper()
		if err := os.MkdirAll(dir, 0o700); err != nil {
			t.Fatal(err)
		}
		if err := os.WriteFile(filepath.Join(dir, "local-server.info"), []byte(socket+"\n123\n"), 0o600); err != nil {
			t.Fatal(err)
		}
	}
	legacy := filepath.Join(tmp, "beagle-term-4242")
	if legacy == daemonRuntimeDir() {
		t.Fatal("the exported UID still names the directory")
	}
	write(legacy, "/old.sock")

	if ep, err := DiscoverDaemon(); err != nil || ep.SocketPath != "/old.sock" {
		t.Fatalf("got %+v, %v", ep, err)
	}
	write(daemonRuntimeDir(), "/new.sock")
	if ep, err := DiscoverDaemon(); err != nil || ep.SocketPath != "/new.sock" {
		t.Fatalf("this build's own daemon comes first: got %+v, %v", ep, err)
	}
}

func TestAUidThatIsNotANameIsIgnored(t *testing.T) {
	for _, uid := range []string{"", "..", "x/../../elsewhere", `x\y`} {
		if got := legacyUIDDirs(socketInputs{TempDir: "/nowhere", UserTag: "u"}, uid); len(got) != 0 {
			t.Errorf("%q: %v", uid, got)
		}
	}
}
