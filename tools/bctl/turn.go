package main

import (
	"encoding/json"
	"fmt"
	"io"
	"os"
	"strings"
)

// bctl turn hook <event>: Claude Code's UserPromptSubmit, PostToolUse and Stop hooks report the agent's
// turn to the daemon (turn.report), which keeps it for the project view: the prompt the user submitted, the files
// the turn's tools wrote, and when the agent stopped. The daemon files the turn under the project the terminal
// stands in and links it to the checks and operations that ran meanwhile (docs/features/project-view.md).
//
// A stop also carries the agent's last message. When that ended on a question to the user, the daemon answers with a
// nudge (it decides: Posts/TextQuestion.cs) and the hook hands it to the agent, which then posts the question as a
// card. Once per turn (stop_hook_active), only for a terminal session (a `claude -p` run's output is its result), and
// not with BEAGLE_QUESTION_NUDGE=off.
//
// Like every hook it always exits 0: a turn report must never fail the agent's turn.
// Outside a BeagleTerm terminal (no token) it does nothing at all.

// turn.* proves the reporting terminal with its token, like notice.* (notice_cli.go).
func init() { callerTokenMethods = append(callerTokenMethods, "turn.") }

// turnHookEvents maps `bctl turn hook <event>` to the turn.report event it sends.
var turnHookEvents = map[string]string{
	"user-prompt-submit": "prompt",
	"post-tool-use":      "tool",
	"stop":               "stop",
}

// turnHookInput is the part of a hook's stdin a turn report reads.
type turnHookInput struct {
	AgentID        string `json:"agent_id"`
	StopHookActive bool   `json:"stop_hook_active"`
	LastMessage    string `json:"last_assistant_message"`

	Prompt    string `json:"prompt"`
	ToolName  string `json:"tool_name"`
	ToolInput struct {
		FilePath     string `json:"file_path"`
		NotebookPath string `json:"notebook_path"`
	} `json:"tool_input"`
}

// turnFilesWritten is the file a tool call wrote, by the tools that write files; nil for every other tool.
func turnFilesWritten(in turnHookInput) []string {
	switch in.ToolName {
	case "Edit", "MultiEdit", "Write":
		if in.ToolInput.FilePath != "" {
			return []string{in.ToolInput.FilePath}
		}
	case "NotebookEdit":
		if in.ToolInput.NotebookPath != "" {
			return []string{in.ToolInput.NotebookPath}
		}
	}
	return nil
}

// turnReportParams is what `turn hook <event>` sends for a hook's stdin, or nil when there is nothing to report
// (a tool that wrote no file).
func turnReportParams(event string, raw []byte) map[string]any {
	var in turnHookInput
	_ = json.Unmarshal(raw, &in)
	switch event {
	case "prompt":
		return map[string]any{"event": "prompt", "prompt": in.Prompt}
	case "tool":
		files := turnFilesWritten(in)
		if len(files) == 0 {
			return nil
		}
		return map[string]any{"event": "tool", "files": files}
	case "stop":
		return map[string]any{"event": "stop"}
	}
	return nil
}

// QuestionNudgeEnv set to "off" keeps the daemon from asking an agent to post its closing question as a card.
const QuestionNudgeEnv = "BEAGLE_QUESTION_NUDGE"

// maxSaidBytes bounds the closing message sent with a stop; the question is at its end.
const maxSaidBytes = 8 << 10

// addClosingMessage adds what the nudge is decided from to a stop's report, when this session can take one.
func addClosingMessage(params map[string]any, raw []byte, getenv func(string) string) {
	var in turnHookInput
	_ = json.Unmarshal(raw, &in)
	if in.StopHookActive || in.AgentID != "" || in.LastMessage == "" ||
		getenv("CLAUDE_CODE_ENTRYPOINT") != "cli" || strings.EqualFold(getenv(QuestionNudgeEnv), "off") {
		return
	}
	params["said"] = closingTail(in.LastMessage)
	params["canContinue"] = true
}

// closingTail is the end of a closing message, at most maxSaidBytes of it.
func closingTail(said string) string {
	if len(said) > maxSaidBytes {
		return strings.ToValidUTF8(said[len(said)-maxSaidBytes:], "")
	}
	return said
}

// turnHook runs `bctl turn hook <event>` and returns the exit code, which is always 0.
func turnHook(args []string, in io.Reader, out, errOut io.Writer, getenv func(string) string, connect func() (hookCaller, error)) int {
	event := ""
	if len(args) == 1 {
		event = turnHookEvents[args[0]]
	}
	if event == "" {
		fmt.Fprintln(errOut, "bctl: usage: bctl turn hook user-prompt-submit|post-tool-use|stop (reads the hook's JSON on stdin)")
		return 0
	}
	if getenv(ProcessTokenEnv) == "" {
		return 0
	}
	raw, err := readHookInput(in, hookInputLimit)
	if err != nil {
		fmt.Fprintf(errOut, "bctl: turn hook %s: %v; not reported\n", event, err)
		return 0
	}
	params := turnReportParams(event, raw)
	if params == nil {
		return 0
	}
	if event == "stop" {
		addClosingMessage(params, raw, getenv)
	}
	c, err := connect()
	if err != nil {
		return 0
	}
	defer c.Close()
	reply, err := c.Call("turn.report", params)
	if err != nil || event != "stop" {
		return 0
	}
	var r struct {
		Nudge string `json:"nudge"`
	}
	if json.Unmarshal(reply, &r) != nil || r.Nudge == "" {
		return 0
	}
	if b, err := json.Marshal(map[string]any{"decision": "block", "reason": r.Nudge}); err == nil {
		fmt.Fprintln(out, string(b))
	}
	return 0
}

func cmdTurn(args []string) {
	if len(args) == 0 || args[0] != "hook" {
		fatal("turn requires a subcommand\nUsage: bctl turn hook user-prompt-submit|post-tool-use|stop (for the agent plugin's hooks)")
	}
	os.Exit(turnHook(args[1:], os.Stdin, os.Stdout, os.Stderr, os.Getenv, func() (hookCaller, error) { return ConnectDaemon() }))
}
