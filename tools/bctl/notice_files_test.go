package main

import (
	"encoding/json"
	"reflect"
	"strings"
	"testing"
)

func TestNoticePost_AsksForAFile_AndSaysSoWhenTheServerIsTooOld(t *testing.T) {
	c := &fakeCaller{answers: map[string][]string{"notice.post": {`{"notice":{"id":"n-1","question":{"files":[".pdf","image/*"]}}}`, `{"notice":{"id":"n-2","question":{}}}`}}}
	code, _, errOut := runNoticeTest(t, c, noticeTestEnv("", nil), "post", "--title", "Which plan?", "--want-file", ".pdf", "--want-file", "image/*", "--no-free-text")
	if code != 0 || strings.Contains(errOut, noticeFilesTooOld) {
		t.Fatalf("exit %d err %q", code, errOut)
	}
	q, _ := c.last("notice.post")["question"].(map[string]any)
	if !reflect.DeepEqual(q["files"], []any{".pdf", "image/*"}) || q["freeText"] != false {
		t.Fatalf("question %#v", q)
	}
	code, _, errOut = runNoticeTest(t, c, noticeTestEnv("", nil), "post", "--title", "Which plan?", "--want-file", "any")
	if code != 0 || !strings.Contains(errOut, noticeFilesTooOld) {
		t.Fatalf("exit %d err %q", code, errOut)
	}
	q, _ = c.last("notice.post")["question"].(map[string]any)
	if !reflect.DeepEqual(q["files"], []any{}) {
		t.Fatalf("any kind is an empty list: %#v", q)
	}
	c.answers["notice.post"] = []string{"ERR:A question needs options, or freeText"}
	code, _, errOut = runNoticeTest(t, c, noticeTestEnv("", nil), "post", "--title", "Which plan?", "--want-file", "any", "--no-free-text")
	if code == 0 || !strings.Contains(errOut, noticeFilesTooOld) {
		t.Fatalf("an older server's refusal must say why: exit %d err %q", code, errOut)
	}
	before := len(c.calls)
	if code, _, _ := runNoticeTest(t, c, noticeTestEnv("", nil), "post", "--title", "t", "--want-file", "pdf"); code == 0 || len(c.calls) != before {
		t.Fatal("a bad kind must be refused before anything is sent")
	}
}

func TestQuestionArg_FilesIsTrueAKindOrAList(t *testing.T) {
	for in, want := range map[string]*[]string{
		`{}`: nil, `{"files":false}`: nil, `{"files":true}`: {}, `{"files":".pdf"}`: {".pdf"}, `{"files":[".pdf","image/*"]}`: {".pdf", "image/*"},
	} {
		var raw map[string]any
		if err := json.Unmarshal([]byte(in), &raw); err != nil {
			t.Fatal(err)
		}
		q, err := questionArg(raw)
		if err != nil || !reflect.DeepEqual(q.Files, want) {
			t.Errorf("%s: %v %v", in, q, err)
		}
	}
	if _, err := questionArg(map[string]any{"files": []any{"pdf"}}); err == nil {
		t.Error("a bad kind must be refused")
	}
	// The protocol round cannot ask for a file, so such a question is posted as a notice.
	if (noticePost{Title: "t", Question: &noticeQuestion{Files: &[]string{}}}).questionOnly() {
		t.Error("asked as a round, which has no files")
	}
}
