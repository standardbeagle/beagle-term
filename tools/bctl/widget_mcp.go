package main

import "fmt"

// The published-widget MCP tools (docs/features/surfaces.md § Published widgets): widget_publish and
// widget_remove, the MCP form of `bctl widget publish|remove`. Same RPCs, same owner rule: the
// terminal the agent runs in, proven by its token.

const widgetDocumentHelp = "The widget, validated by BeagleTerm (refused with the reason when it does not fit; unknown fields dropped). " +
	"table: {kind:\"table\", title?, caption?, columns:[{key, label?, align?: left|right|center}], " +
	"rows:[{id?, status?: ok|info|warn|error|muted, cells:{<column key>: string|number|boolean|null}}]}. " +
	"list: {kind:\"list\", title?, caption?, items:[{id?, label, detail?, badge?, status?}]}. " +
	"chart: {kind:\"chart\", title?, type: line|area|bar|scatter|pie, x?:{label}, y?:{label}, series:[{name, points:[[x,y],…]}]}. " +
	"Optional actions:[{id, label, effect?}] as for surface_post. Limits: 24 columns, 500 rows or items, " +
	"12 series x 2000 points, 500 chars a cell, 256 KiB."

func widgetMCPTools() []mcpTool {
	asProp := str("Your own address (%N or processId). Only when not running inside a BeagleTerm terminal.")
	return []mcpTool{
		{
			Name: "widget_publish",
			Description: "Publish a live table, list or chart into the BeagleTerm window under a name, above your terminal's " +
				"output: e.g. a dev tool's incidents, proxies or processes. Publish the same name again whenever the data " +
				"changes; it is replaced in place. It is yours (your terminal's); when you exit it stays, marked ended, " +
				"until the user dismisses it. Remove it with widget_remove. For a one-off result use surface_post instead.",
			InputSchema: schema(map[string]map[string]any{
				"name":     str("The widget's name, stable across publishes (letters, digits, - _ . :; up to 64), e.g. agnt.incidents."),
				"document": {"type": "object", "description": widgetDocumentHelp},
				"as":       asProp,
			}, "name", "document"),
			handler: func(s *mcpServer, a map[string]any) (string, error) {
				name, err := requireStr(a, "name")
				if err != nil {
					return "", err
				}
				doc, ok, err := objArg(a, "document")
				if err != nil {
					return "", err
				}
				if !ok {
					return "", fmt.Errorf("document is required")
				}
				return surfaceCall(s, a, "surface.publish", map[string]any{
					"as": strArg(a, "as"), "name": name, "carrier": "mcp", "document": doc})
			},
		},
		{
			Name:        "widget_remove",
			Description: "Remove a widget you published with widget_publish.",
			InputSchema: schema(map[string]map[string]any{
				"name": str("The widget's name."),
				"as":   asProp,
			}, "name"),
			handler: func(s *mcpServer, a map[string]any) (string, error) {
				name, err := requireStr(a, "name")
				if err != nil {
					return "", err
				}
				return surfaceCall(s, a, "surface.close", map[string]any{"as": strArg(a, "as"), "id": name})
			},
		},
	}
}
