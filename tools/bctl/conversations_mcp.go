package main

import "bytes"

// The MCP tool of `bctl conversations` (conversations.go).

func conversationMCPTools() []mcpTool {
	return []mcpTool{{
		Name: "conversation_list",
		Description: "Every agent conversation an open terminal or chat of this host shows or can resume, whether or not it runs. Returns " +
			"{complete, problems, conversations:[{provider, conversation (null: not known, look in folder), earlier, process, folder, desktop, " +
			"detached, state: running|process-gone|ended-by-user, instance}], unseen:[{process, kind, host, desktop, detached, instance}]}. Take a conversation " +
			"for closed only when complete is true and it can't be one of unseen (panels on other computers).",
		InputSchema: schema(map[string]map[string]any{}),
		Annotations: readOnly,
		handler: func(s *mcpServer, a map[string]any) (string, error) {
			return s.withClient(a, func(c *Client) (string, error) {
				raw, _, err := askConversations(c)
				return string(bytes.TrimSpace(raw)), err
			})
		},
	}}
}
