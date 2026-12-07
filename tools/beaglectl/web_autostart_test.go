package main

import (
	"os"
	"path/filepath"
	"reflect"
	"strings"
	"testing"
)

func TestAtLoginIsTakenOffTheStartArguments(t *testing.T) {
	found, rest := takeFlag([]string{"--port", "6001", "--at-login", "--allow-host", "box:8443"}, "--at-login")
	if !found || !reflect.DeepEqual(rest, []string{"--port", "6001", "--allow-host", "box:8443"}) {
		t.Fatalf("found=%v rest=%v", found, rest)
	}
	if found, _ := takeFlag([]string{"--port", "6001"}, "--at-login"); found {
		t.Fatal("found a flag that is not there")
	}
}

func TestTheExitEventIsNamedThroughTheTargetsSession(t *testing.T) {
	if got := webExitEventName(4242, 1, 1); got != `Local\beagle-web.4242.Exit` {
		t.Fatalf("same session: %s", got)
	}
	// A deploy over ssh runs in session 0 and the host in the user's session.
	if got := webExitEventName(4242, 1, 0); got != `Session\1\beagle-web.4242.Exit` {
		t.Fatalf("another session: %s", got)
	}
}

func TestTheAutostartEntryIsNamedPerInstance(t *testing.T) {
	if webAutostartName("") != "BeagleTermWeb" || webAutostartName("default") != "BeagleTermWeb" {
		t.Fatal("the default instance's entry is BeagleTermWeb")
	}
	if got := webAutostartName("work"); got != "BeagleTermWeb-"+normalizeInstance("work") {
		t.Fatalf("named: %s", got)
	}
	if webAutostartName("a") == webAutostartName("b") {
		t.Fatal("two instances share an entry")
	}
}

func TestOnWindowsTheEntryStartsTheAddonThroughTheAppsHiddenConsole(t *testing.T) {
	dir := filepath.Join("C:", "opt", "beagle-term")
	gui := filepath.Join(dir, "BeagleTerm.exe")
	web := webTarget{file: filepath.Join(dir, "beagle-web.exe")}
	launch := []string{"--port", "5290", "--allow-host", "box.tail1.ts.net:8443"}
	none := func(string) string { return "" }
	hasGui := func(p string) bool { return p == gui }

	if got := webAutostartArgv("windows", dir, none, web, launch, hasGui); !reflect.DeepEqual(got, append([]string{gui, "--serve"}, launch...)) {
		t.Fatalf("with the app: %v", got)
	}
	if got := webAutostartArgv("windows", dir, none, web, launch, func(string) bool { return false }); !reflect.DeepEqual(got, append([]string{web.file}, launch...)) {
		t.Fatalf("add-on alone: %v", got)
	}
	beagleWeb := func(k string) string {
		if k == "BEAGLE_WEB" {
			return `D:\web\beagle-web.dll`
		}
		return ""
	}
	dll := webTarget{file: "dotnet", args: []string{`D:\web\beagle-web.dll`}}
	if got := webAutostartArgv("windows", dir, beagleWeb, dll, launch, hasGui); !reflect.DeepEqual(got, append([]string{"dotnet", `D:\web\beagle-web.dll`}, launch...)) {
		t.Fatalf("BEAGLE_WEB names it elsewhere: %v", got)
	}
	if got := webAutostartArgv("linux", "/opt/bt", none, webTarget{file: "/opt/bt/beagle-web"}, launch, func(string) bool { return true }); got[0] != "/opt/bt/beagle-web" {
		t.Fatalf("linux runs the add-on: %v", got)
	}
}

func TestWindowsCommandLineQuotesWhatCommandLineToArgvWouldSplit(t *testing.T) {
	cases := map[string]string{
		`C:\opt\beagle-term\BeagleTerm.exe`:        `C:\opt\beagle-term\BeagleTerm.exe`,
		`C:\Users\Jo Doe\.local\opt\BeagleTerm.exe`: `"C:\Users\Jo Doe\.local\opt\BeagleTerm.exe"`,
		``:                                          `""`,
		`say "hi"`:                                  `"say \"hi\""`,
		`C:\dir with space\`:                        `"C:\dir with space\\"`,
		`a\"b`:                                      `"a\\\"b"`,
	}
	for in, want := range cases {
		if got := windowsQuoteArg(in); got != want {
			t.Errorf("%q: got %s, want %s", in, got, want)
		}
	}
	if got := windowsCommandLine([]string{`C:\a b\BeagleTerm.exe`, "--serve", "--port", "5290"}); got != `"C:\a b\BeagleTerm.exe" --serve --port 5290` {
		t.Fatalf("joined: %s", got)
	}
}

func TestDesktopExecQuotesReservedCharacters(t *testing.T) {
	got := desktopExec([]string{"/opt/beagle term/beagle-web", "--port", "5290", "--allow-host", "box:8443", "100%", `a"b`, `c\d`})
	want := `"/opt/beagle term/beagle-web" --port 5290 --allow-host box:8443 100%% "a\\"b" "c\\\\d"`
	if got != want {
		t.Fatalf("got  %s\nwant %s", got, want)
	}
}

func TestTheAutostartEntryRoundTripsOnAndOff(t *testing.T) {
	for _, goos := range []string{"linux", "darwin"} {
		t.Run(goos, func(t *testing.T) {
			home := t.TempDir()
			store := newFileAutostartStore(goos, home, "")
			name := webAutostartName("")
			argv := []string{"/opt/bt/beagle-web", "--port", "5290", "--allow-host", "box.tail1.ts.net:8443"}

			if _, ok, err := store.Get(name); ok || err != nil {
				t.Fatalf("before: ok=%v err=%v", ok, err)
			}
			if err := store.Set(name, argv); err != nil {
				t.Fatal(err)
			}
			if !strings.HasPrefix(store.Where(name), home) {
				t.Fatalf("entry outside the user's home: %s", store.Where(name))
			}
			command, ok, err := store.Get(name)
			if !ok || err != nil {
				t.Fatalf("after on: ok=%v err=%v", ok, err)
			}
			// The recorded arguments are the ones it was started with, in order.
			if command != strings.Join(argv, " ") {
				t.Fatalf("recorded %q", command)
			}
			if err := store.Set(name, append(argv[:2:2], "6001")); err != nil {
				t.Fatal(err)
			}
			if command, _, _ := store.Get(name); !strings.HasSuffix(command, "--port 6001") {
				t.Fatalf("a second on replaces the entry: %q", command)
			}
			entries, _ := os.ReadDir(filepath.Dir(store.Where(name)))
			if len(entries) != 1 {
				t.Fatalf("left %d files (a temp file behind?)", len(entries))
			}

			if removed, err := store.Delete(name); !removed || err != nil {
				t.Fatalf("off: removed=%v err=%v", removed, err)
			}
			if _, ok, _ := store.Get(name); ok {
				t.Fatal("still on after off")
			}
			if removed, err := store.Delete(name); removed || err != nil {
				t.Fatalf("a second off: removed=%v err=%v", removed, err)
			}
		})
	}
}

func TestXdgConfigHomeMovesTheLinuxEntry(t *testing.T) {
	cfg := filepath.Join(t.TempDir(), "cfg")
	store := newFileAutostartStore("linux", "/home/nobody", cfg)
	if got := store.Where("BeagleTermWeb"); got != filepath.Join(cfg, "autostart", "BeagleTermWeb.desktop") {
		t.Fatalf("got %s", got)
	}
}
