package main

import (
	"errors"
	"os"
	"reflect"
	"strings"
	"testing"
)

func TestDesktopLayoutCalls(t *testing.T) {
	cwd, err := os.Getwd()
	if err != nil {
		t.Fatal(err)
	}
	cases := []struct {
		name   string
		sub    string
		args   []string
		method string
		params map[string]any
	}{
		{"save names the file after the desktop", "save", []string{"Fleet"}, "desktop.saveLayout",
			map[string]any{"desktopId": "bbbb2222", "name": "fleet", "replace": false}},
		{"save with its flags", "save", []string{"main", "--name", "dev", "--path=/repo", "--replace"}, "desktop.saveLayout",
			map[string]any{"desktopId": "aaaa1111", "name": "dev", "path": "/repo", "replace": true}},
		{"open looks in the current directory", "open", []string{"dev"}, "desktop.openLayout",
			map[string]any{"name": "dev", "path": cwd, "another": false}},
		{"open another copy", "open", []string{"dev", "--another", "--path", "/repo"}, "desktop.openLayout",
			map[string]any{"name": "dev", "path": "/repo", "another": true}},
		{"layouts", "layouts", []string{"--path", "/repo"}, "desktop.layouts", map[string]any{"path": "/repo"}},
	}
	for _, tc := range cases {
		t.Run(tc.name, func(t *testing.T) {
			f := &fakeDesktopDaemon{}
			if _, err := runDesktop(t, f, tc.sub, tc.args...); err != nil {
				t.Fatal(err)
			}
			if len(f.calls) != 1 || f.calls[0]["method"] != tc.method || !reflect.DeepEqual(f.calls[0]["params"], tc.params) {
				t.Fatalf("calls = %v, want %s %v", f.calls, tc.method, tc.params)
			}
		})
	}
}

func TestDesktopLayoutRefusesWhatItCannotDo(t *testing.T) {
	for _, tc := range []struct {
		sub  string
		args []string
		want string
	}{
		{"save", nil, "usage"},
		{"save", []string{"win"}, "WINBOX"},
		{"save", []string{"buildhost2"}, "more than one"},
		{"save", []string{"nothing"}, "no desktop matches"},
		{"open", nil, "usage"},
		{"open", []string{"dev", "--name", "x"}, "--name is for save"},
		{"open", []string{"dev", "--replace"}, "does not take"},
		{"layouts", []string{"dev"}, "usage"},
	} {
		f := &fakeDesktopDaemon{}
		_, err := runDesktop(t, f, tc.sub, tc.args...)
		if err == nil || !strings.Contains(err.Error(), tc.want) || len(f.calls) != 0 {
			t.Errorf("%s %v: err = %v, calls = %v; want an error with %q and no call", tc.sub, tc.args, err, f.calls, tc.want)
		}
	}
}

func TestDesktopOpenPrintsEveryErrorOfABrokenFile(t *testing.T) {
	f := &fakeDesktopDaemon{err: `{"code":-32602,"message":"Nothing was opened.","data":{"reason":"broken","errors":["dev.layout.kdl:3: one","dev.layout.kdl:9: two"]}}`}
	_, err := runDesktop(t, f, "open", "dev")
	var rpcErr *RPCError
	if !errors.As(err, &rpcErr) {
		t.Fatal(err)
	}
	if msg := describeDesktopError(rpcErr); !strings.Contains(msg, ":3: one") || !strings.Contains(msg, ":9: two") {
		t.Errorf("message = %q", msg)
	}
}

func TestLayoutName(t *testing.T) {
	for in, want := range map[string]string{"Web shop": "web-shop", "  ..API/v2 ": "api-v2", "☃": "desktop", strings.Repeat("a", 80): strings.Repeat("a", 64)} {
		if got := layoutName(in); got != want {
			t.Errorf("layoutName(%q) = %q, want %q", in, got, want)
		}
	}
}
