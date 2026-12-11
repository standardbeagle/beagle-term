package main

import (
	"runtime/debug"
	"testing"
)

func TestModuleVersion(t *testing.T) {
	cases := map[string]string{
		"v1.4.0":                             "1.4.0",
		"v0.0.0-20261211120000-abcdef123456": "0.0.0-20261211120000-abcdef123456",
		"(devel)":                            "",
		"":                                   "",
	}
	for in, want := range cases {
		got := moduleVersion(func() (*debug.BuildInfo, bool) {
			return &debug.BuildInfo{Main: debug.Module{Version: in}}, true
		})
		if got != want {
			t.Errorf("moduleVersion(%q) = %q, want %q", in, got, want)
		}
	}
	if got := moduleVersion(func() (*debug.BuildInfo, bool) { return nil, false }); got != "" {
		t.Errorf("no build info: got %q", got)
	}
}
