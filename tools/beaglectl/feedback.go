package main

import (
	"fmt"
	"net/url"
	"os"
	"strings"
)

// feedbackMaxChars is the longest text the feedback form takes (FeedbackBuilder.MaxTextChars).
const feedbackMaxChars = 4000

// feedbackIssuesURL is where a GitHub issue is filed when there is no window to review the message in.
const feedbackIssuesURL = "https://github.com/standardbeagle/beagle-term/issues/new"

// cmdFeedback implements `beaglectl feedback [text...]`: it opens the window's Send feedback form with the text
// filled in. Nothing is sent from here: the person reads the message (and the diagnostics, if they add them) and
// picks the destination in the form. With no window to show it, it prints a pre-filled GitHub issue link instead,
// which also sends nothing until they submit it in their browser.
func cmdFeedback(args []string) {
	payload, err := windowCommandPayload("feedback", args)
	if err != nil {
		fatal(err.Error())
	}
	client, err := ConnectAndAuth()
	if err == nil {
		defer client.Close()
		if _, err = client.Call("send", map[string]any{"type": "window:command", "data": payload}); err == nil {
			fmt.Println("ok: the Send feedback form is open in the BeagleTerm window")
			return
		}
	}
	text, _ := payload["text"].(string)
	fmt.Fprintln(os.Stderr, "No BeagleTerm window to open the form in. File it on GitHub instead (nothing is sent until you submit it there):")
	fmt.Println(feedbackIssueLink(text))
}

// feedbackIssueLink is a new-issue link with the text as its body and its first line as the title.
func feedbackIssueLink(text string) string {
	title := "Feedback"
	if first := strings.TrimSpace(strings.SplitN(text, "\n", 2)[0]); first != "" {
		title = truncateRunes(first, 80)
	}
	q := url.Values{}
	q.Set("labels", "feedback")
	q.Set("title", title)
	q.Set("body", text)
	return feedbackIssuesURL + "?" + q.Encode()
}
