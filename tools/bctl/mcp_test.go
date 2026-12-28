package main

import (
	"bufio"
	"bytes"
	"encoding/base64"
	"encoding/json"
	"net"
	"path/filepath"
	"strconv"
	"strings"
	"sync"
	"testing"
)

// runMCP feeds the lines to a server whose daemon is the fake at sock and returns the replies by id.
func runMCP(t *testing.T, sock string, lines ...string) map[string]map[string]any {
	t.Helper()
	return runMCPEnv(t, sock, nil, lines...)
}

// runMCPEnv is runMCP with the terminal's environment (the Program Question endpoint) set to getenv.
func runMCPEnv(t *testing.T, sock string, getenv func(string) string, lines ...string) map[string]map[string]any {
	t.Helper()
	var out bytes.Buffer
	s := newMCPServer(func(string) (*Client, error) { return Connect(sock) }, &out)
	s.getenv = getenv
	s.serve(strings.NewReader(strings.Join(lines, "\n") + "\n"))
	replies := map[string]map[string]any{}
	for _, l := range strings.Split(strings.TrimSpace(out.String()), "\n") {
		if l == "" {
			continue
		}
		var m map[string]any
		if err := json.Unmarshal([]byte(l), &m); err != nil {
			t.Fatalf("server wrote a non-JSON line %q", l)
		}
		b, _ := json.Marshal(m["id"])
		replies[string(b)] = m
	}
	return replies
}

func toolText(t *testing.T, r map[string]any) (string, bool) {
	t.Helper()
	res := r["result"].(map[string]any)
	content := res["content"].([]any)[0].(map[string]any)
	isErr, _ := res["isError"].(bool)
	return content["text"].(string), isErr
}

func call(id int, name, args string) string {
	return `{"jsonrpc":"2.0","id":` + strconv.Itoa(id) + `,"method":"tools/call","params":{"name":"` + name + `","arguments":` + args + `}}`
}

func TestMCPHandshakeAndToolList(t *testing.T) {
	sock := serveMany(t, func(map[string]any) []string { return nil })
	r := runMCP(t, sock,
		`{"jsonrpc":"2.0","id":1,"method":"initialize","params":{"protocolVersion":"2025-03-26"}}`,
		`{"jsonrpc":"2.0","method":"notifications/initialized"}`,
		`{"jsonrpc":"2.0","id":2,"method":"tools/list"}`,
		`{"jsonrpc":"2.0","id":3,"method":"ping"}`,
		`{"jsonrpc":"2.0","id":4,"method":"nope"}`,
	)
	if v := r["1"]["result"].(map[string]any)["protocolVersion"]; v != "2025-03-26" {
		t.Fatalf("must echo a supported client version, got %v", v)
	}
	if len(r) != 4 {
		t.Fatalf("a notification must get no reply; got %d replies", len(r))
	}
	names := map[string]bool{}
	for _, x := range r["2"]["result"].(map[string]any)["tools"].([]any) {
		tool := x.(map[string]any)
		names[tool["name"].(string)] = true
		if tool["inputSchema"].(map[string]any)["type"] != "object" {
			t.Errorf("%v has no object schema", tool["name"])
		}
	}
	for _, want := range []string{"terminal_list", "terminal_read", "terminal_send", "terminal_key", "terminal_wait", "terminal_kill", "run_command", "operation_wait", "checks_get", "check_report"} {
		if !names[want] {
			t.Errorf("missing tool %s", want)
		}
	}
	if r["4"]["error"].(map[string]any)["code"].(float64) != -32601 {
		t.Fatal("unknown method must be -32601")
	}
}

func TestMCPTerminalSendTypesBase64AndEnter(t *testing.T) {
	var mu sync.Mutex
	var got map[string]any
	sock := serveMany(t, func(req map[string]any) []string {
		mu.Lock()
		got = req["params"].(map[string]any)
		mu.Unlock()
		return reply(req, `{}`)
	})
	r := runMCP(t, sock, call(1, "terminal_send", `{"id":"p1","text":"yes","enter":true}`))
	if _, isErr := toolText(t, r["1"]); isErr {
		t.Fatalf("send failed: %v", r["1"])
	}
	raw, _ := base64.StdEncoding.DecodeString(got["data"].(string))
	if string(raw) != "yes\r" {
		t.Fatalf("typed %q", raw)
	}
}

func TestMCPHeldTerminalExplainsTheOverride(t *testing.T) {
	sock := serveMany(t, func(req map[string]any) []string {
		b, _ := json.Marshal(req["id"])
		return []string{`{"jsonrpc":"2.0","id":` + string(b) + `,"error":{"code":-32001,"message":"another client holds this session","data":{"holderClientId":"c-9"}}}`}
	})
	r := runMCP(t, sock, call(1, "terminal_send", `{"id":"p1","text":"x"}`))
	text, isErr := toolText(t, r["1"])
	if !isErr || !strings.Contains(text, "c-9") || !strings.Contains(text, "force") {
		t.Fatalf("refusal must be a tool error naming the holder and the override, got %q (isError=%v)", text, isErr)
	}
}

func TestMCPReadAndMissingScreen(t *testing.T) {
	sock := serveMany(t, func(req map[string]any) []string {
		return reply(req, `{"previews":{"p1":{"lines":["x"],"screen":{"lines":["$ ls","a b",""]}}}}`)
	})
	r := runMCP(t, sock, call(1, "terminal_read", `{"id":"p1"}`), call(2, "terminal_read", `{"id":"gone"}`))
	if text, isErr := toolText(t, r["1"]); isErr || text != "$ ls\na b" {
		t.Fatalf("read: %q err=%v", text, isErr)
	}
	if _, isErr := toolText(t, r["2"]); !isErr {
		t.Fatal("a terminal with no screen must be a tool error")
	}
}

func TestMCPValidationErrorsAreToolErrors(t *testing.T) {
	sock := serveMany(t, func(map[string]any) []string { return nil })
	r := runMCP(t, sock,
		call(1, "terminal_key", `{"id":"p1","keys":["ctrl-"]}`),
		call(2, "terminal_wait", `{"id":"p1"}`),
		call(3, "no_such_tool", `{}`),
	)
	for _, id := range []string{"1", "2", "3"} {
		if _, isErr := toolText(t, r[id]); !isErr {
			t.Errorf("call %s should be a tool error", id)
		}
	}
}

func TestMCPRunCommandStartsThroughTheDaemon(t *testing.T) {
	var mu sync.Mutex
	var methods []string
	sock := serveMany(t, func(req map[string]any) []string {
		m := req["method"].(string)
		mu.Lock()
		methods = append(methods, m)
		mu.Unlock()
		switch m {
		case "sm.connect":
			return reply(req, `{"sessionManagerId":"sm1"}`)
		case "process.spawn":
			p := req["params"].(map[string]any)
			if p["command"] != "make" || p["args"].([]any)[0] != "test" {
				t.Errorf("spawn params %v", p)
			}
			// Headless: no job-control parent, or an honoured stop freezes it for good.
			if p["jobControl"] != false {
				t.Errorf("an operation must ask for no job control: %v", p["jobControl"])
			}
			return reply(req, `{"processId":"p7"}`)
		}
		return reply(req, `{}`)
	})
	r := runMCP(t, sock, call(1, "run_command", `{"command":["make","test"]}`))
	text, isErr := toolText(t, r["1"])
	if isErr || !strings.Contains(text, `"operationId":"op-p7"`) {
		t.Fatalf("got %q err=%v", text, isErr)
	}
	if strings.Join(methods, ",") != "sm.connect,process.spawn" {
		t.Fatalf("calls %v", methods)
	}
}

// run_command asks for a re-run only when the agent did, and operation_wait hands a cut-off operation over with its note.
func TestMCPRunCommandRerunAndCutOff(t *testing.T) {
	var mu sync.Mutex
	rerun := map[string]any{}
	sock := serveMany(t, func(req map[string]any) []string {
		switch req["method"].(string) {
		case "sm.connect":
			return reply(req, `{"sessionManagerId":"sm1"}`)
		case "process.spawn":
			p := req["params"].(map[string]any)
			mu.Lock()
			rerun[p["command"].(string)] = p["rerun"]
			mu.Unlock()
			return reply(req, `{"processId":"p7"}`)
		case "operation.wait":
			return reply(req, `{"operationId":"op-p7","state":"cut-off","done":true,"exitCode":null,"note":"Start it again."}`)
		}
		return reply(req, `{}`)
	})
	r := runMCP(t, sock,
		call(1, "run_command", `{"command":["watcher"],"rerun":true}`),
		call(2, "run_command", `{"command":["build"]}`),
		call(3, "operation_wait", `{"id":"op-p7"}`))
	for _, id := range []string{"1", "2"} {
		if text, isErr := toolText(t, r[id]); isErr {
			t.Fatalf("call %s: %s", id, text)
		}
	}
	mu.Lock()
	defer mu.Unlock()
	if rerun["watcher"] != true || rerun["build"] != nil {
		t.Fatalf("rerun sent: %v", rerun)
	}
	if text, isErr := toolText(t, r["3"]); isErr || !strings.Contains(text, `"state":"cut-off"`) || !strings.Contains(text, "Start it again.") {
		t.Fatalf("cut-off: %q err=%v", text, isErr)
	}
}

// serveMany is serve for a client that dials once per call: it accepts connections until the test ends.
func serveMany(t *testing.T, reply func(req map[string]any) []string) string {
	t.Helper()
	sock := filepath.Join(shortTempDir(t), "m.sock")
	l, err := net.Listen("unix", sock)
	if err != nil {
		t.Fatalf("listen: %v", err)
	}
	t.Cleanup(func() { l.Close() })
	go func() {
		for {
			conn, err := l.Accept()
			if err != nil {
				return
			}
			go func() {
				defer conn.Close()
				r := bufio.NewReader(conn)
				for {
					line, err := r.ReadBytes('\n')
					if err != nil {
						return
					}
					var req map[string]any
					if json.Unmarshal(line, &req) != nil {
						continue
					}
					for _, out := range reply(req) {
						conn.Write([]byte(out + "\n"))
					}
				}
			}()
		}
	}()
	return sock
}

// A command's secrets travel as names: the daemon resolves them from its own leases.
func TestMCPRunCommandPassesSecretNamesNeverValues(t *testing.T) {
	var spawn map[string]any
	var mu sync.Mutex
	sock := serveMany(t, func(req map[string]any) []string {
		switch req["method"].(string) {
		case "sm.connect":
			return reply(req, `{"sessionManagerId":"sm1"}`)
		case "process.spawn":
			mu.Lock()
			spawn = req["params"].(map[string]any)
			mu.Unlock()
			return reply(req, `{"processId":"p8"}`)
		}
		return reply(req, `{}`)
	})
	r := runMCP(t, sock, call(1, "run_command", `{"command":["python","eval.py"],"secrets":["OPENAI_API_KEY"]}`))
	if _, isErr := toolText(t, r["1"]); isErr {
		t.Fatal("run_command failed")
	}
	mu.Lock()
	defer mu.Unlock()
	got, _ := spawn["secrets"].([]any)
	if len(got) != 1 || got[0] != "OPENAI_API_KEY" {
		t.Fatalf("spawn secrets = %v", spawn["secrets"])
	}
	// The mark of who started it is all that env may hold: anything more could be a secret's value.
	env, _ := spawn["env"].(map[string]any)
	if len(env) != 1 || env[startedByEnv] != "agent" {
		t.Fatalf("env may hold only %s=agent, never a secret: %v", startedByEnv, spawn["env"])
	}
}
