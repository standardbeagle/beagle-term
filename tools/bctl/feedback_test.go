package main

import (
	"net/url"
	"strings"
	"testing"
)

func TestFeedbackPayloadCarriesTheTextForTheWindow(t *testing.T) {
	p, err := windowCommandPayload("feedback", []string{"the", "tab", "froze"})
	if err != nil {
		t.Fatal(err)
	}
	if p["cmd"] != "feedback" || p["text"] != "the tab froze" {
		t.Fatalf("payload = %v", p)
	}
	empty, _ := windowCommandPayload("feedback", nil)
	if _, has := empty["text"]; has {
		t.Fatalf("no text should send no text field: %v", empty)
	}
}

func TestFeedbackTextIsBounded(t *testing.T) {
	long := strings.Repeat("é", feedbackMaxChars+50)
	p, _ := windowCommandPayload("feedback", []string{long})
	if got := len([]rune(p["text"].(string))); got != feedbackMaxChars {
		t.Fatalf("text kept %d characters, want %d", got, feedbackMaxChars)
	}
}

func TestFeedbackIssueLinkIsPrefilled(t *testing.T) {
	link := feedbackIssueLink("Scrolling is slow\nwhen the output is long")
	u, err := url.Parse(link)
	if err != nil || !strings.HasPrefix(link, feedbackIssuesURL+"?") {
		t.Fatalf("link = %q", link)
	}
	if u.Query().Get("title") != "Scrolling is slow" || !strings.Contains(u.Query().Get("body"), "when the output is long") {
		t.Fatalf("query = %v", u.Query())
	}
}
