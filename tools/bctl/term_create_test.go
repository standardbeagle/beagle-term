package main

import (
	"bytes"
	"encoding/base64"
	"encoding/json"
	"errors"
	"strings"
	"testing"
)

func TestParseCreateArgs(t *testing.T) {
	o, err := parseCreateArgs([]string{"--readonly", "--title", "web", "--desktop=Dev", "--cols", "100", "--rows=30", "--close-on-eof", "--from-stdin"})
	if err != nil {
		t.Fatal(err)
	}
	if !o.readonly || !o.fromStdin || !o.closeOnEOF || o.title != "web" || o.desktop != "Dev" || o.cols != 100 || o.rows != 30 {
		t.Fatalf("parsed %+v", o)
	}
	p := createParams(o, "sm1")
	if p["sessionManagerId"] != "sm1" || p["onEnd"] != "close" || p["title"] != "web" || p["desktop"] != "Dev" || p["cols"] != 100 || p["rows"] != 30 {
		t.Fatalf("params %v", p)
	}
	keep := createParams(createOptions{readonly: true, fromStdin: true}, "sm1")
	if keep["onEnd"] != "keep" {
		t.Fatalf("default end must keep the screen: %v", keep)
	}
	if _, ok := keep["title"]; ok {
		t.Fatalf("an unset title is not sent: %v", keep)
	}

	for _, bad := range [][]string{
		{"--from-stdin"}, // not --readonly: term create makes nothing else
		{"--readonly"},   // no feed: it would end the moment this exits
		{"--readonly", "--from-stdin", "--cols", "0"}, // a size must be positive
		{"--readonly", "--from-stdin", "--title"},     // a flag missing its value
		{"--readonly", "--from-stdin", "extra"},       // nothing positional
	} {
		if _, err := parseCreateArgs(bad); err == nil {
			t.Errorf("parseCreateArgs(%v) should fail", bad)
		}
	}
}

// feedRecorder answers process.feed calls and records what was sent.
type feedRecorder struct {
	chunks [][]byte
	eof    bool
	fail   error
}

func (f *feedRecorder) Call(method string, params any) (json.RawMessage, error) {
	if method != "process.feed" {
		return nil, errors.New("unexpected " + method)
	}
	p := params.(map[string]any)
	if f.fail != nil {
		return nil, f.fail
	}
	if d, ok := p["data"].(string); ok {
		b, err := base64.StdEncoding.DecodeString(d)
		if err != nil {
			return nil, err
		}
		f.chunks = append(f.chunks, b)
	}
	if p["eof"] == true {
		f.eof = true
	}
	return json.RawMessage(`{"ended":false}`), nil
}

func TestFeedStreamSendsBoundedChunksInOrderThenTheEnd(t *testing.T) {
	input := bytes.Repeat([]byte("0123456789abcdef"), feedChunkBytes/16*2+10) // a bit over two chunks
	rec := &feedRecorder{}
	sent, err := feedStream(rec, "p1", bytes.NewReader(input))
	if err != nil {
		t.Fatal(err)
	}
	if sent != int64(len(input)) || !rec.eof {
		t.Fatalf("sent %d of %d, eof=%v", sent, len(input), rec.eof)
	}
	var got []byte
	for _, c := range rec.chunks {
		if len(c) > feedChunkBytes {
			t.Fatalf("a chunk of %d bytes is over the daemon's limit", len(c))
		}
		got = append(got, c...)
	}
	if !bytes.Equal(got, input) {
		t.Fatal("the bytes did not arrive in order")
	}
}

func TestFeedStreamStopsWhenTheTerminalWasClosed(t *testing.T) {
	rec := &feedRecorder{fail: &RPCError{Code: -32602, Message: "The feed has ended", Data: json.RawMessage(`{"reason":"ended"}`)}}
	_, err := feedStream(rec, "p1", strings.NewReader("more output"))
	if !errors.Is(err, errFeedEnded) {
		t.Fatalf("got %v, want errFeedEnded", err)
	}
}
