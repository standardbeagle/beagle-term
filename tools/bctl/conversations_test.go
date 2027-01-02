package main

import (
	"bytes"
	"errors"
	"slices"
	"strings"
	"testing"
)

const conversationsAnswer = `{"complete":true,"problems":[],"instance":"default","conversations":[
 {"provider":"claude","conversation":"c-1","earlier":["c-0"],"process":"p1","folder":"/work/app","desktop":"d1","detached":true,"state":"process-gone","instance":"default"},
 {"provider":"codex","conversation":null,"earlier":[],"process":"p2","folder":"/work/x","desktop":null,"detached":null,"state":"running","instance":"default"}],
 "unseen":[{"process":"p3","kind":"pty","host":"ssh://basebox","desktop":"d1","detached":true,"instance":"default"},
 {"process":"p4","kind":"pty","host":"basebox","desktop":null,"detached":null,"instance":"default"}]}`

func conversationsOf(answer string, err error, args ...string) (code int, out, errOut string, asked int) {
	c := &scriptedCaller{results: map[string]string{"conversations.list": answer}}
	if err != nil {
		c.errs = map[string]error{"conversations.list": err}
	}
	var o, e bytes.Buffer
	code = runConversations(c, args, &o, &e)
	return code, o.String(), e.String(), len(c.calls)
}

func TestConversations_JSONIsTheAnswerAsItCame(t *testing.T) {
	code, out, _, _ := conversationsOf(conversationsAnswer, nil, "--json")
	if code != 0 || strings.TrimSpace(out) != conversationsAnswer {
		t.Fatalf("exit %d: %s", code, out)
	}
}

func TestConversations_TextNamesEachOneAndWhatIsNotSeen(t *testing.T) {
	code, out, _, _ := conversationsOf(conversationsAnswer, nil, "list")
	if code != 0 {
		t.Fatalf("exit %d", code)
	}
	for _, want := range []string{"c-1", "process gone", "d1 (detached)", "not known", "/work/x", "unseen: pty p3 on ssh://basebox (desktop d1)", "unseen: pty p4 on basebox (desktop -)"} {
		if !strings.Contains(out, want) {
			t.Errorf("no %q in:\n%s", want, out)
		}
	}
}

func TestConversations_AnIncompleteListFails_AndIsStillPrinted(t *testing.T) {
	incomplete := strings.Replace(conversationsAnswer, `"complete":true,"problems":[]`, `"complete":false,"problems":["a record can't be read"]`, 1)
	for _, answer := range []string{incomplete, `{"conversations":[]}`} {
		code, out, errOut, _ := conversationsOf(answer, nil, "--json")
		if code == 0 || strings.TrimSpace(out) != answer || !strings.Contains(errOut, "not complete") {
			t.Errorf("exit %d, %s, said: %s", code, out, errOut)
		}
	}
	if _, _, errOut, _ := conversationsOf(incomplete, nil); !strings.Contains(errOut, "a record can't be read") {
		t.Errorf("why is not said: %s", errOut)
	}
}

func TestConversations_AnOldServerAFailureAndAWrongWordFail(t *testing.T) {
	if code, _, errOut, _ := conversationsOf("", &RPCError{Code: -32601, Message: "Method not found"}); code == 0 || !strings.Contains(errOut, "too old") {
		t.Errorf("exit %d: %s", code, errOut)
	}
	if code, out, _, _ := conversationsOf("", errors.New("gone"), "--json"); code == 0 || out != "" {
		t.Errorf("exit %d: %s", code, out)
	}
	if code, _, _, asked := conversationsOf(conversationsAnswer, nil, "closed"); code == 0 || asked != 0 {
		t.Errorf("exit %d, asked %d", code, asked)
	}
}

func TestConversations_TheMCPToolGivesTheAnswerAlsoWhenIncomplete(t *testing.T) {
	answer := map[string]any{"complete": false, "problems": []any{"a record can't be read"}, "conversations": []any{}, "unseen": []any{}}
	path, cleanup := mockServer(t, func(req map[string]any) map[string]any {
		return map[string]any{"jsonrpc": "2.0", "id": req["id"], "result": answer}
	})
	defer cleanup()
	c, err := Connect(path)
	if err != nil {
		t.Fatal(err)
	}
	defer c.Close()
	raw, list, err := askConversations(c)
	if err != nil || list.Complete == nil || *list.Complete || !bytes.Contains(raw, []byte("a record can't be read")) {
		t.Fatalf("%v: %s", err, raw)
	}
	if !slices.ContainsFunc(mcpTools(), func(tool mcpTool) bool { return tool.Name == "conversation_list" }) {
		t.Fatal("conversation_list is not offered")
	}
}
