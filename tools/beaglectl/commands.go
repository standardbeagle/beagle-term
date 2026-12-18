package main

import (
	"encoding/json"
	"fmt"
	"os"
	"strings"
)

func cmdExec(args []string) {
	remaining, pretty, sessionID := parseFlagsAndArgs(args)
	if len(remaining) == 0 {
		fatal("exec requires a command argument\nUsage: beaglectl exec <command>")
	}

	command := strings.Join(remaining, " ")

	client, err := ConnectAndAuth()
	if err != nil {
		fatal(err.Error())
	}
	defer client.Close()

	params := map[string]any{"command": command}
	if sessionID != "" {
		params["sessionId"] = sessionID
	}

	result, err := client.Call("exec", params)
	if err != nil {
		fatal(err.Error())
	}

	outputJSON(json.RawMessage(result), pretty)
}

func cmdVar(args []string) {
	remaining, pretty, sessionID := parseFlagsAndArgs(args)
	if len(remaining) == 0 {
		fatal("var requires a variable name\nUsage: beaglectl var <name>")
	}

	name := remaining[0]

	client, err := ConnectAndAuth()
	if err != nil {
		fatal(err.Error())
	}
	defer client.Close()

	params := map[string]any{"name": name}
	if sessionID != "" {
		params["sessionId"] = sessionID
	}

	result, err := client.Call("var.get", params)
	if err != nil {
		fatal(err.Error())
	}

	outputJSON(json.RawMessage(result), pretty)
}

func cmdList(args []string) {
	remaining, pretty, _ := parseFlagsAndArgs(args)

	resource := "sessions"
	if len(remaining) > 0 {
		resource = remaining[0]
	}

	var method string
	switch resource {
	case "sessions":
		method = "session.list"
	case "bg":
		method = "bg.list"
	case "jobs":
		method = "job.list"
	default:
		fatal(fmt.Sprintf("unknown resource %q (expected: sessions, bg, jobs)", resource))
	}

	client, err := ConnectAndAuth()
	if err != nil {
		fatal(err.Error())
	}
	defer client.Close()

	result, err := client.Call(method, nil)
	if err != nil {
		fatal(err.Error())
	}

	outputJSON(json.RawMessage(result), pretty)
}

func cmdStatus(args []string) {
	// status set|clear|list: this terminal's status-bar items (status_items.go).
	if statusItemsSubcommand(args) {
		cmdStatusItems(args)
		return
	}
	_, pretty, sessionID := parseFlagsAndArgs(args)

	client, err := ConnectAndAuth()
	if err != nil {
		fatal(err.Error())
	}
	defer client.Close()

	var params map[string]any
	if sessionID != "" {
		params = map[string]any{"sessionId": sessionID}
	}

	result, err := client.Call("status", params)
	if err != nil {
		fatal(err.Error())
	}

	outputJSON(json.RawMessage(result), pretty)
}

func cmdWidget(args []string) {
	if len(args) > 0 && (widgetSubcommands[args[0]] || args[0] == "--help" || args[0] == "-h" || args[0] == "help") {
		if !widgetSubcommands[args[0]] {
			fmt.Fprintln(os.Stderr, widgetUsage)
			return
		}
		cmdWidgetPublish(args)
		return
	}
	remaining, pretty, sessionID := parseFlagsAndArgs(args)
	if len(remaining) == 0 {
		fatal("widget requires an ID argument\nUsage: beaglectl widget <id>, or beaglectl widget publish|remove|list (beaglectl widget --help)")
	}

	id := remaining[0]

	client, err := ConnectAndAuth()
	if err != nil {
		fatal(err.Error())
	}
	defer client.Close()

	params := map[string]any{"id": id}
	if sessionID != "" {
		params["sessionId"] = sessionID
	}

	result, err := client.Call("widget.get", params)
	if err != nil {
		fatal(err.Error())
	}

	outputJSON(json.RawMessage(result), pretty)
}

func cmdSend(args []string) {
	remaining, pretty, _ := parseFlagsAndArgs(args)
	if len(remaining) < 2 {
		fatal("send requires type and json arguments\nUsage: beaglectl send <type> <json>")
	}

	msgType := remaining[0]
	jsonStr := strings.Join(remaining[1:], " ")

	// Validate the JSON data
	var data json.RawMessage
	if err := json.Unmarshal([]byte(jsonStr), &data); err != nil {
		fatal(fmt.Sprintf("invalid JSON data: %v", err))
	}

	client, err := ConnectAndAuth()
	if err != nil {
		fatal(err.Error())
	}
	defer client.Close()

	params := map[string]any{
		"type": msgType,
		"data": data,
	}

	result, err := client.Call("send", params)
	if err != nil {
		fatal(err.Error())
	}

	outputJSON(json.RawMessage(result), pretty)
}
