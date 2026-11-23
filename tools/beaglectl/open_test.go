package main

import (
	"strings"
	"testing"
)

func TestLooksLikeURL_TellsAnAddressFromACommand(t *testing.T) {
	for arg, want := range map[string]bool{
		"https://example.com":    true,
		"http://localhost:5173/": true,
		"file:///tmp/x.html":     true, // refused later, with a message, rather than "unknown command"
		"open":                   false,
		"browser":                false,
		"localhost:3000":         false,
	} {
		if got := looksLikeURL(arg); got != want {
			t.Errorf("looksLikeURL(%q) = %v, want %v", arg, got, want)
		}
	}
}

func TestValidOpenURL_OnlyHttpAndHttps(t *testing.T) {
	for _, ok := range []string{"https://example.com", "http://127.0.0.1:8080/cb?code=x", "http://[::1]:3000"} {
		if err := validOpenURL(ok); err != nil {
			t.Errorf("validOpenURL(%q) = %v, want nil", ok, err)
		}
	}
	for _, bad := range []string{"", "file:///etc/passwd", "javascript:alert(1)", "localhost:3000", "https://",
		"https://example.com/?q=" + strings.Repeat("a", maxOpenURL)} {
		if err := validOpenURL(bad); err == nil {
			t.Errorf("validOpenURL(%q) = nil, want an error", bad)
		}
	}
}

func TestParseOpenArgs(t *testing.T) {
	target, address, err := parseOpenArgs([]string{"https://example.com"})
	// No flag: the window's setting decides, so the CLI names no target of its own.
	if err != nil || target != "default" || address != "https://example.com" {
		t.Fatalf("bare address: %q %q %v", target, address, err)
	}
	target, _, err = parseOpenArgs([]string{"--panel", "http://localhost:5173"})
	if err != nil || target != "panel" {
		t.Fatalf("--panel: %q %v", target, err)
	}
	target, _, err = parseOpenArgs([]string{"http://localhost:5173", "--system"})
	if err != nil || target != "system" {
		t.Fatalf("--system: %q %v", target, err)
	}
	if target, _, err = parseOpenArgs([]string{"--system", "--system", "https://a.example"}); err != nil || target != "system" {
		t.Fatalf("a repeated flag is harmless: %q %v", target, err)
	}
	if _, _, err := parseOpenArgs([]string{"--panel", "--system", "https://a.example"}); err == nil {
		t.Fatal("--panel with --system must be refused")
	}
	if _, _, err := parseOpenArgs([]string{"https://a.example", "https://b.example"}); err == nil {
		t.Fatal("two addresses must be refused")
	}
	if _, _, err := parseOpenArgs([]string{"--new-window", "https://a.example"}); err == nil {
		t.Fatal("an unknown flag must be refused")
	}
	if _, _, err := parseOpenArgs(nil); err == nil {
		t.Fatal("no address must be refused")
	}
}
