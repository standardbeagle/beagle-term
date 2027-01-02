package main

import (
	"bytes"
	"errors"
	"path/filepath"
)

// The proof's MCP tools, as `bctl proof` (proof.go). Accepting and sending back are the user's, so no tool offers them.

func proofMCPTools() []mcpTool {
	id := str("The backlog item (bl_…) you work on; your first prompt names it.")
	kind := map[string]any{"type": "string", "enum": proofKinds, "description": "video: .mp4 or .webm; presentation, report: one .html file; " +
		"press-release: .md with the facts and their evidence, from which another model writes the text."}
	return []mcpTool{
		{
			Name: "proof_add",
			Description: "Hand in a file that proves a finished backlog item, before you say that it is done: a video of it in use, a presentation, " +
				"an executive report or the facts for a press release. The real product at the finished commit, with made-up data and nothing " +
				"private in it. Replaces what was handed in of that kind. Returns {proof} with its stage and what is still missing.",
			InputSchema: schema(map[string]map[string]any{
				"id": id, "kind": kind,
				"file":   str("The file's whole path on the computer this tool runs on. Pictures beside an .html file are put into it."),
				"shows":  str("What it shows, in one line (up to 300 characters)."),
				"commit": str("The commit it was made at. Default: the one checked out in the file's folder."),
			}, "id", "kind", "file", "shows"),
			handler: func(s *mcpServer, a map[string]any) (string, error) {
				file := strArg(a, "file")
				if !filepath.IsAbs(file) {
					return "", errors.New("file must be a whole path")
				}
				commit := strArg(a, "commit")
				if commit == "" {
					commit = commitHere(filepath.Dir(file))
				}
				return s.withClient(a, func(c *Client) (string, error) {
					raw, note, err := addProof(c, strArg(a, "id"), strArg(a, "kind"), file, strArg(a, "shows"), commit)
					return withNote(string(bytes.TrimSpace(raw)), note, err)
				})
			},
		},
		{
			Name: "proof_skip",
			Description: "Say why a kind of proof does not apply to a backlog item or can't be made. The user sees the reason. " +
				"Returns {proof} with what is still missing.",
			InputSchema: schema(map[string]map[string]any{"id": id, "kind": kind, "why": str("The reason, in one line (up to 300 characters).")}, "id", "kind", "why"),
			handler: func(s *mcpServer, a map[string]any) (string, error) {
				return proofCall(s, a, "proof.skip", map[string]any{"id": strArg(a, "id"), "kind": strArg(a, "kind"), "why": strArg(a, "why")})
			},
		},
		{
			Name: "proof_list",
			Description: "What finished backlog items show for themselves. Returns {proofs: [{id, title, stage: open|missing|handedIn|accepted|sentBack, " +
				"missing, pieces, reasons, comment}]}; comment is what the user said when they sent it back. Changes nothing.",
			InputSchema: schema(map[string]map[string]any{"id": str("Only this item's."), "project": str("Only this project's, by its key.")}),
			Annotations: readOnly,
			handler: func(s *mcpServer, a map[string]any) (string, error) {
				params := map[string]any{}
				for _, name := range []string{"id", "project"} {
					if v := strArg(a, name); v != "" {
						params[name] = v
					}
				}
				return proofCall(s, a, "proof.list", params)
			},
		},
	}
}

func proofCall(s *mcpServer, a map[string]any, method string, params map[string]any) (string, error) {
	return s.withClient(a, func(c *Client) (string, error) {
		raw, err := c.Call(method, params)
		if err != nil {
			return "", errors.New(proofRefusalText(err))
		}
		return string(bytes.TrimSpace(raw)), nil
	})
}
