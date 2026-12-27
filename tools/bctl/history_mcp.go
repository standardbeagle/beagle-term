package main

import (
	"errors"
	"fmt"
	"strings"
)

// history_draft: an agent works out a rebase without doing it (docs/features/git-integration.md, For agents). The plan
// travels with every call and the session server keeps none of it, so there is no draft to own, find again or clean up.

func historyMCPTools() []mcpTool {
	hash := map[string]any{"type": "string"}
	hashes := map[string]any{"type": "array", "items": hash}
	return []mcpTool{{
		Name: "history_draft",
		Description: "See what an interactive rebase would do, without doing it: fold, reorder, reword or drop commits, or move " +
			"the branch to a new base, and get the resulting commits, conflicts and changed files as data. The repository " +
			"stays as it is (in a partial clone git may download files it is missing) and nothing is kept: to improve the " +
			"plan, call again with the whole new plan. Call first with only path to read the commits.\n" +
			"Returns {branch, head, onto, ontoHash, mergeBase, commitCount, rows, steps, conflicts, files, fileCount, unusedAnswers}.\n" +
			"rows: the commits now, oldest first: {hash, subject, message, author, outcome, onRemote, questions}. outcome is " +
			"same, replayed or known (all fine), conflict, unknown (comes after a conflict), already-there (the new base has " +
			"it), empty (nothing is left of it) or dropped. onRemote: others may have that commit already.\n" +
			"steps: the commits after, oldest first, each as the hashes it is made of.\n" +
			"conflicts: true when a rebase would stop and ask; the open questions are in the row with outcome conflict.\n" +
			"files: what differs from the files now, at most 500, with fileCount for all of them. [] means the branch ends with " +
			"exactly the same files, which can be so although conflicts is true. Absent: a conflict leaves it open.\n" +
			"unusedAnswers: answers you gave that decided nothing, because no such question came up.\n" +
			"When it cannot be worked out there is a refusal and no rows: no-commits, unknown-base, nothing-in-common, " +
			"in-progress (finish the rebase or merge first), merge-commits, too-long, git-too-old or failed.",
		InputSchema: schema(map[string]map[string]any{
			"path": str("Absolute path of the repository, or a folder in it, on the host."),
			"onto": str("Branch, tag or commit to put the commits on. Default: the repository's main branch. Give the reply's " +
				"mergeBase to keep the branch where it is."),
			"steps": {"type": "array", "items": hashes, "description": "The commits to end up with, oldest first; each is the list " +
				"of full hashes it is made of: the first gives the message, the others are folded into it. Every row must be in " +
				"steps or in dropped. Omit to keep all that are not dropped, as they are."},
			"dropped": {"type": "array", "items": hash, "description": "Full hashes of the commits to leave out."},
			"messages": {"type": "array", "items": map[string]any{"type": "object", "properties": map[string]any{"hash": hash, "text": hash},
				"required": []string{"hash", "text"}},
				"description": "New messages, whole (title, empty line, body), each for the first hash of a step."},
			"answers": {"type": "array", "items": map[string]any{"type": "object"}, "description": "Answers to conflicts. Copy path, " +
				"base, belowHash and commitHash from the row's question; one that is missing there is missing here. Add take: " +
				"\"below\" (the file as the steps before leave it), \"commit\" (this commit's version) or \"text\", with the whole file " +
				"in text. text needs a question with merged, the file with git's conflict marks; without merged only a side can " +
				"be chosen. canAnswer false: only another plan avoids this one. A plan with other steps can ask other questions."},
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
		// The server's name for the argument that is called path here.
		return "", errors.New(strings.ReplaceAll(err.Error(), "'cwd'", "'path'"))
	}
	return string(r), nil
}
