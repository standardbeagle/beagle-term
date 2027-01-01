package main

import (
	"errors"
	"os"
)

// The branches of a project whose work is not merged, as `bctl branches` (branches.go).

func branchesMCPTools() []mcpTool {
	project := str("A project key, name or path inside a checkout. Default: the project of your working directory.")
	branch := str("The branch's name, as branch_list gives it.")
	run := func(verb string, required ...string) func(s *mcpServer, a map[string]any) (string, error) {
		return func(s *mcpServer, a map[string]any) (string, error) {
			for _, name := range required {
				if _, err := requireStr(a, name); err != nil {
					return "", err
				}
			}
			p := strArg(a, "project")
			if p == "" {
				wd, err := os.Getwd()
				if err != nil {
					return "", err
				}
				p = wd
			}
			return s.withClient(a, func(c *Client) (string, error) {
				r, err := branchesCall(c, verb, p, strArg(a, "branch"), strArg(a, "tip"), strArg(a, "reason"))
				return string(r), err
			})
		}
	}
	return []mcpTool{
		{
			Name: "branch_list",
			Description: "The branches of a project whose work is not merged: commits, the branch they belong on (target; none: main), files not committed, pull request, who made it, and standing: " +
				"leftover (untouched for a day, so no new item of the project starts until it is merged or dropped), proposed, at-work or untold. " +
				"Dropped ones with their reason too. A branch that only keeps pictures or videos and shares no commit with main is left out.",
			InputSchema: schema(map[string]map[string]any{"project": project}),
			Annotations: readOnly,
			handler:     run("list"),
		},
		{
			Name:        "branch_merge",
			Description: "Queue an agent, before all other items of the project, that merges a left-over branch into main, or into the branch it is for. For a branch of your own: push it and follow its pull request yourself.",
			InputSchema: schema(map[string]map[string]any{"branch": branch, "project": project}, "branch"),
			handler:     run("merge", "branch"),
		},
		{
			Name: "branch_drop",
			Description: "Give up a branch's work, on record with the reason: its worktree, the branch and its copy on the remote go at once, and a copy of the commits and changed files is kept for 90 days, without what git ignores. " +
				"Only when main has the same by another way or it is of no use any more. Refused while another agent works on it.",
			InputSchema: schema(map[string]map[string]any{
				"branch":  branch,
				"reason":  str("Why its work is not wanted (up to 500 characters)."),
				"tip":     str("The commit you looked at: refused if the branch has moved on. Default: the one it is at."),
				"project": project,
			}, "branch", "reason"),
			Annotations: destructive,
			handler:     run("drop", "branch", "reason"),
		},
		{
			Name: "merged_cleanup_list",
			Description: "The merged branches this host's session server knows of, whether each goes by itself and why not, and what it removed: worktree, branch and the copy on the remote. " +
				"Returns {mode, limit, counts, items:[{repository, branch, tip, worktree, verdict: due|stays|unproven, why}], records:[{id, branch, tip, worktree, at, state: going|gone|broughtBack, notPushedBack}]}. Changes nothing.",
			InputSchema: schema(map[string]map[string]any{}),
			Annotations: readOnly,
			handler: func(s *mcpServer, a map[string]any) (string, error) {
				return s.withClient(a, func(c *Client) (string, error) {
					r, err := c.Call("mergedCleanup.list", map[string]any{})
					if err != nil {
						return "", errors.New(mergedCleanupRefusalText(err))
					}
					return string(r), nil
				})
			},
		},
	}
}
