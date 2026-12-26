package main

import (
	"errors"
	"fmt"
)

// history_draft: an agent works out a rebase without doing it (docs/features/git-integration.md, For agents). The plan
// travels with every call and the session server keeps none of it, so there is no draft to own, find again or clean up.

func historyMCPTools() []mcpTool {
	hash := map[string]any{"type": "string"}
	hashes := map[string]any{"type": "array", "items": hash}
	return []mcpTool{{
		Name: "history_draft",
		Description: "See what an interactive rebase would do, without doing it: fold, reorder, reword or drop commits, or move " +
			"the branch to a new base, and get the resulting commits, conflicts and changed files as data. Nothing in the " +
			"repository changes and nothing is kept; to improve the plan, call again with the whole new plan. Call first " +
			"with only path to read the commits. Returns {branch, head, onto, ontoHash, commitCount, rows:[{hash, subject, " +
			"message, author, outcome, onRemote, questions}] (the commits now, oldest first), steps (the commits after), " +
			"files, fileCount}. files is what differs from the files now: [] means exactly the same files; absent means a " +
			"conflict leaves it open. outcome: same, replayed, known (all fine), conflict, unknown (after a conflict), " +
			"already-there, empty (no commit is left of it), dropped. onRemote: others may have that commit already. " +
			"refusal instead of rows: no-commits, unknown-base, nothing-in-common, in-progress, merge-commits, too-long, " +
			"git-too-old, failed.",
		InputSchema: schema(map[string]map[string]any{
			"path": str("Absolute path of the repository, or a folder in it, on the host."),
			"onto": str("Branch, tag or commit to put the commits on. Default: the repository's main branch. The rows' own base " +
				"(git merge-base) keeps the branch where it is."),
			"steps": {"type": "array", "items": hashes, "description": "The commits to end up with, oldest first; each is the list " +
				"of full hashes it is made of: the first gives the message, the others are folded into it. Every row must be in " +
				"steps or in dropped. Omit for the branch as it is."},
			"dropped": {"type": "array", "items": hash, "description": "Full hashes of the commits to leave out."},
			"messages": {"type": "array", "items": map[string]any{"type": "object", "properties": map[string]any{"hash": hash, "text": hash},
				"required": []string{"hash", "text"}},
				"description": "New messages, whole (title, empty line, body), each for the first hash of a step."},
			"answers": {"type": "array", "items": map[string]any{"type": "object"}, "description": "Answers to conflicts: copy path, " +
				"base, belowHash and commitHash (those that are there) from the row's question and add take: \"below\" (the file as the " +
				"steps before it leave it), \"commit\" (this commit's own version) or \"text\" with the whole file in text. The question's " +
				"merged is the file with git's conflict marks. canAnswer false: this one can only be avoided, by another plan."},
		}, "path"),
		Annotations: readOnly,
		handler: func(s *mcpServer, a map[string]any) (string, error) {
			params, err := historyPlan(a)
			if err != nil {
				return "", err
			}
			return s.withClient(a, func(c *Client) (string, error) { return historyDraft(c, params) })
		},
	}}
}

// historyPlan is the request for a tool call: what was given, and nothing in place of what was not.
func historyPlan(a map[string]any) (map[string]any, error) {
	path, err := mcpPath(a)
	if err != nil {
		return nil, err
	}
	if path == "" {
		return nil, fmt.Errorf("path is required")
	}
	params := map[string]any{"cwd": path}
	if onto := strArg(a, "onto"); onto != "" {
		params["onto"] = onto
	}
	for _, k := range []string{"steps", "dropped", "messages", "answers"} {
		v, given, err := objArg(a, k)
		if err != nil {
			return nil, err
		}
		if given {
			params[k] = v
		}
	}
	return params, nil
}

func historyDraft(c caller, params map[string]any) (string, error) {
	r, err := c.Call("git.history.try", params)
	var rpc *RPCError
	if errors.As(err, &rpc) && rpc.Code == -32601 {
		return "", errors.New("this host's session server is too old for history_draft; update BeagleTerm there")
	}
	if err != nil {
		return "", err
	}
	return string(r), nil
}
