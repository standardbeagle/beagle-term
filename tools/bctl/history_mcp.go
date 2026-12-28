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
	plan := func(more map[string]map[string]any) map[string]map[string]any {
		all := map[string]map[string]any{
			"path": str("Absolute path of the repository, or a folder in it, on the host."),
			"onto": str("Branch, tag or commit to put the commits on. Default: the repository's main branch. Give the reply's " +
				"mergeBase to keep the branch where it is."),
			"steps": {"type": "array", "items": hashes, "description": "The commits to end up with, oldest first; each is the list " +
				"of full hashes it is made of: the first gives the message, the others are folded into it, played in the order they have on the branch. Every row must be in " +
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
		}
		for k, v := range more {
			all[k] = v
		}
		return all
	}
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
			"in-progress (finish the rebase or merge first), merge-commits, too-long, git-too-old, cannot-split (only the user's own " +
			"draft can split commits) or failed.",
		InputSchema: schema(plan(nil), "path"),
		Annotations: readOnly,
		handler: func(s *mcpServer, a map[string]any) (string, error) {
			params, err := historyPlan(a)
			if err != nil {
				return "", err
			}
			return s.withClient(a, func(c *Client) (string, error) { return historyDraft(c, params) })
		},
	}, {
		Name: "history_propose",
		Description: "Offer the user a clean-up of their branch. Work it out with history_draft first, then give the same plan " +
			"here with a title and a reason for each change. Changes neither the repository nor the user's own draft: the " +
			"history view in BeagleTerm shows it as your proposal, and only the user can take it over, change it or dismiss it. To " +
			"have it applied, ask the user with history_apply. A new proposal for the same branch replaces the one before. The user is not notified: tell them, " +
			"for example with notice_post, and ask them how it went, because you are not told either. Leave the branch's commits " +
			"as they are meanwhile. A plan that still stops at a conflict is kept too, and shown as such.\n" +
			"Returns {proposal, result}: the proposal's id, and what history_draft returns for the plan. No proposal: it was " +
			"not kept, and result.refusal says why. A plan that changes nothing is an error.",
		InputSchema: schema(plan(map[string]map[string]any{
			"title": str("What the proposal is for, in one line of at most 150 characters."),
			"reasons": {"type": "array", "items": map[string]any{"type": "object", "properties": map[string]any{"hash": hash, "text": hash},
				"required": []string{"hash", "text"}},
				"description": "Why, for each commit you fold, move, reword, drop or answer a conflict for: its full hash, and one line of at most 500 characters."},
		}), "path", "title"),
		Annotations: map[string]any{"readOnlyHint": false, "destructiveHint": false},
		handler: func(s *mcpServer, a map[string]any) (string, error) {
			params, err := historyPlan(a, "reasons")
			if err != nil {
				return "", err
			}
			params["title"] = strArg(a, "title")
			return s.withClient(a, func(c *Client) (string, error) {
				return historyCall(c, "git.history.propose", "history_propose", params)
			})
		},
	}, {
		Name: "history_apply",
		Description: "Ask the user to let you apply your proposal, in place of git rebase -i. The question appears on your terminal " +
			"in BeagleTerm with the result: every new message, what is left out, each conflict answer in full and the files that " +
			"differ (up to 30 by name). This call waits for the answer, at most ten minutes; ending the call takes the question " +
			"back. Allow applies the result that was shown, once; only a commit-msg hook of the user can still edit a changed " +
			"message. After declined or no-answer, do not ask again unless the user tells you to.\n" +
			"Returns {branch, before, after, restorePoint, commitsBefore, commitsAfter} when it was applied: before and after are the " +
			"branch's commits, and the user can go back to before in the refs panel. leftOut: a commit that somebody made at " +
			"that moment and that is not on the branch now; tell the user. stack: other branches on these commits that moved along, " +
			"as the question said; notMoved: those that were to and did not, so tell the user. notWritten: files that git could not update.\n" +
			"Otherwise refusal, with message when git or a hook said why. Three of them need the user at once, and you should " +
			"repair nothing yourself: outcome-unknown (look at where the branch is), stopped-halfway (look at git status) and " +
			"stack-halfway (the branches in message moved without this one). " +
			"After any other the branch is as it was. The user's answer: declined, no-answer. Not shown to the user: could-not-ask " +
			"(too many open questions; try later), no-window (BeagleTerm is not open; try when the user is back), too-long-to-ask (the user can apply it in the history view), open-question (a " +
			"conflict has no answer yet), nothing-to-apply. Changed since, so look and propose again: branch-moved, base-moved, " +
			"stack-changed (the branches in message moved), draft-changed (another branch is checked out), files-changed (a changed file was saved), result-changed (git's settings now give another result), " +
			"proposal-gone (the user took it over or dismissed it, or a newer one replaced it). In the way, for you or the user to " +
			"settle first: git-refused (often uncommitted changes), brings-back (a file the user deleted), submodule-goes, path-too-long (Windows without core.longpaths), staged-in-part, filter-changes and rest-in-the-way (only when the user put changed files in, or some of their changes), case-clash (names in message differ only in case), branch-case (checked out as Feature, is feature), " +
			"other-worktree (the branch is open there too), no-branch, no-identity (user.name or user.email), hook-refused, " +
			"signing-failed, cannot-keep (an author or message git would change).",
		InputSchema: schema(map[string]map[string]any{
			"path":     str("Absolute path of the repository, or a folder in it, on the host."),
			"proposal": str("The id that history_propose returned."),
		}, "path", "proposal"),
		Annotations: map[string]any{"readOnlyHint": false, "destructiveHint": true},
		waits: func(s *mcpServer, a map[string]any, gone <-chan struct{}) (string, error) {
			params, err := historyPlan(map[string]any{"path": a["path"]})
			if err != nil {
				return "", err
			}
			params["proposal"] = strArg(a, "proposal")
			return s.withClient(a, func(c *Client) (string, error) {
				// The session server takes the question back when its connection ends.
				done := make(chan struct{})
				defer close(done)
				go func() {
					select {
					case <-gone:
						c.Abandon()
					case <-done:
					}
				}()
				return historyCall(c, "git.history.requestapply", "history_apply", params)
			})
		},
	}}
}

// historyPlan is the request for a tool call: what was given, and nothing in place of what was not.
func historyPlan(a map[string]any, more ...string) (map[string]any, error) {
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
	for _, k := range append([]string{"steps", "dropped", "messages", "answers"}, more...) {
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
	return historyCall(c, "git.history.try", "history_draft", params)
}

func historyCall(c caller, method, tool string, params map[string]any) (string, error) {
	r, err := c.Call(method, params)
	var rpc *RPCError
	if errors.As(err, &rpc) && rpc.Code == -32601 {
		return "", errors.New("this host's session server is too old for " + tool + "; update BeagleTerm there")
	}
	if err != nil {
		// The server's name for the argument that is called path here.
		return "", errors.New(strings.ReplaceAll(err.Error(), "'cwd'", "'path'"))
	}
	return string(r), nil
}
