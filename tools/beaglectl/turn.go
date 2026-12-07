package main

import (
	"encoding/json"
	"fmt"
	"io"
	"os"
)

// beaglectl turn hook <event>: Claude Code's UserPromptSubmit, PostToolUse and Stop hooks report the agent's
// turn to the daemon (turn.report), which keeps it for the project view: the prompt the user submitted, the files
// the turn's tools wrote, and when the agent stopped. The daemon files the turn under the project the terminal
// stands in and links it to the checks and operations that ran meanwhile (docs/features/project-view.md).
//
// Like every hook it always exits 0 and prints nothing: a turn report must never fail or delay the agent's turn.
// Outside a BeagleTerm terminal (no token) it does nothing at all.

// turn.* proves the reporting terminal with its token, like notice.* (notice_cli.go).
func init() { callerTokenMethods = append(callerTokenMethods, "turn.") }

// turnHookEvents maps `beaglectl turn hook <event>` to the turn.report event it sends.
var turnHookEvents = map[string]string{
	"user-prompt-submit": "prompt",
	"post-tool-use":      "tool",
	"stop":               "stop",
}

// turnHookInput is the part of a hook's stdin a turn report reads.
type turnHookInput struct {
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

// turnHook runs `beaglectl turn hook <event>` and returns the exit code, which is always 0.
func turnHook(args []string, in io.Reader, errOut io.Writer, getenv func(string) string, connect func() (hookCaller, error)) int {
	event := ""
	if len(args) == 1 {
		event = turnHookEvents[args[0]]
	}
	if event == "" {
		fmt.Fprintln(errOut, "beaglectl: usage: beaglectl turn hook user-prompt-submit|post-tool-use|stop (reads the hook's JSON on stdin)")
		return 0
	}
	if getenv(ProcessTokenEnv) == "" {
		return 0
	}
	raw, _ := io.ReadAll(io.LimitReader(in, 4<<20))
	params := turnReportParams(event, raw)
	if params == nil {
		return 0
	}
	c, err := connect()
	if err != nil {
		return 0
	}
	defer c.Close()
	_, _ = c.Call("turn.report", params)
	return 0
}

func cmdTurn(args []string) {
	if len(args) == 0 || args[0] != "hook" {
		fatal("turn requires a subcommand\nUsage: beaglectl turn hook user-prompt-submit|post-tool-use|stop (for the agent plugin's hooks)")
	}
	os.Exit(turnHook(args[1:], os.Stdin, os.Stderr, os.Getenv, func() (hookCaller, error) { return ConnectDaemon() }))
}
