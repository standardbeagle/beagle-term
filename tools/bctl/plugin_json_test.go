package main

import (
	"bytes"
	"encoding/json"
	"fmt"
	"io"
	"io/fs"
	"strings"
	"testing"
)

// A JSON object with the same key twice is valid to encoding/json, which keeps the LAST value, so a merge that leaves
// two "SessionStart" entries in hooks.json silently drops every hook in the first one (#68 + #69 did exactly that:
// the mailbox's session-start hook vanished). Every JSON file the plugin ships is checked with a decoder that
// refuses a repeated key at any depth.
func TestPluginJSON_HasNoDuplicateKeys(t *testing.T) {
	checked := 0
	err := fs.WalkDir(agentPluginFS, agentPluginRoot, func(p string, d fs.DirEntry, err error) error {
		if err != nil || d.IsDir() || !strings.HasSuffix(p, ".json") {
			return err
		}
		raw, err := agentPluginFS.ReadFile(p)
		if err != nil {
			return err
		}
		if err := noDuplicateKeys(raw); err != nil {
			t.Errorf("%s: %v", p, err)
		}
		checked++
		return nil
	})
	if err != nil {
		t.Fatal(err)
	}
	if checked == 0 {
		t.Fatal("no plugin JSON files found to check")
	}
}

func TestNoDuplicateKeys_FindsARepeatAtAnyDepth(t *testing.T) {
	for doc, want := range map[string]string{
		`{"hooks": {"SessionStart": [1], "Stop": [], "SessionStart": [2]}}`: `"SessionStart" twice in $.hooks`,
		`[{"a": 1}, {"b": {"c": 1, "c": 2}}]`:                               `"c" twice in $[1].b`,
		`{"a": 1, "b": {"a": 2}, "c": [{"a": 3}, {"a": 4}]}`:                "",
	} {
		err := noDuplicateKeys([]byte(doc))
		if want == "" && err != nil || want != "" && (err == nil || !strings.Contains(err.Error(), want)) {
			t.Errorf("%s: got %v, want %q", doc, err, want)
		}
	}
	if noDuplicateKeys([]byte(`{"a": `)) == nil {
		t.Error("truncated JSON must fail")
	}
}

// noDuplicateKeys walks one JSON document token by token and fails on a key repeated within the same object.
func noDuplicateKeys(raw []byte) error {
	dec := json.NewDecoder(bytes.NewReader(raw))
	if err := walkJSON(dec, "$"); err != nil {
		return err
	}
	if _, err := dec.Token(); err != io.EOF {
		return fmt.Errorf("trailing data after the document")
	}
	return nil
}

func walkJSON(dec *json.Decoder, path string) error {
	tok, err := dec.Token()
	if err != nil {
		return err
	}
	switch tok {
	case json.Delim('{'):
		seen := map[string]bool{}
		for dec.More() {
			kt, err := dec.Token()
			if err != nil {
				return err
			}
			key, _ := kt.(string)
			if seen[key] {
				return fmt.Errorf("%q twice in %s", key, path)
			}
			seen[key] = true
			if err := walkJSON(dec, path+"."+key); err != nil {
				return err
			}
		}
		_, err = dec.Token() // '}'
		return err
	case json.Delim('['):
		for i := 0; dec.More(); i++ {
			if err := walkJSON(dec, fmt.Sprintf("%s[%d]", path, i)); err != nil {
				return err
			}
		}
		_, err = dec.Token() // ']'
		return err
	}
	return nil
}
