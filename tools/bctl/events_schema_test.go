package main

import (
	"encoding/json"
	"fmt"
	"os"
	"path/filepath"
	"regexp"
	"strings"
	"testing"
)

// The daemon's events are held to tests/fixtures/event-schema.v1.json (EventSchemaTests in C#, over
// what the producers really emit); here the examples are validated with the same subset and must be
// read by the CLI. Only the keywords the fixture's $comment lists are implemented.

func loadEventSchema(t *testing.T) map[string]any {
	t.Helper()
	raw, err := os.ReadFile(filepath.Join("..", "..", "tests", "fixtures", "event-schema.v1.json"))
	if err != nil {
		t.Fatal(err)
	}
	var s map[string]any
	if err := json.Unmarshal(raw, &s); err != nil {
		t.Fatal(err)
	}
	return s
}

func schemaIsType(ty string, v any) bool {
	switch ty {
	case "object":
		_, ok := v.(map[string]any)
		return ok
	case "array":
		_, ok := v.([]any)
		return ok
	case "string":
		_, ok := v.(string)
		return ok
	case "integer":
		f, ok := v.(float64)
		return ok && f == float64(int64(f))
	case "number":
		_, ok := v.(float64)
		return ok
	case "boolean":
		_, ok := v.(bool)
		return ok
	case "null":
		return v == nil
	}
	panic("the fixture uses a type the validator does not know: " + ty)
}

func validateSchema(schema map[string]any, v any, path string, errs *[]string) {
	add := func(f string, a ...any) { *errs = append(*errs, path+": "+fmt.Sprintf(f, a...)) }
	enc := func(x any) string { b, _ := json.Marshal(x); return string(b) }
	if c, ok := schema["const"]; ok && enc(c) != enc(v) {
		add("is %s, must be %s", enc(v), enc(c))
	}
	if en, ok := schema["enum"].([]any); ok {
		found := false
		for _, x := range en {
			found = found || enc(x) == enc(v)
		}
		if !found {
			add("%s is not one of the enum", enc(v))
		}
	}
	if t, ok := schema["type"]; ok {
		types := []string{}
		if list, isList := t.([]any); isList {
			for _, x := range list {
				types = append(types, x.(string))
			}
		} else {
			types = append(types, t.(string))
		}
		match := false
		for _, ty := range types {
			match = match || schemaIsType(ty, v)
		}
		if !match {
			add("%s is not %s", enc(v), strings.Join(types, "|"))
			return
		}
	}
	if v == nil {
		return
	}
	if p, ok := schema["pattern"].(string); ok {
		if s, isStr := v.(string); isStr && !regexp.MustCompile(p).MatchString(s) {
			add("%q does not match %s", s, p)
		}
	}
	if m, ok := schema["minimum"].(float64); ok {
		if f, isNum := v.(float64); isNum && f < m {
			add("below %v", m)
		}
	}
	if obj, ok := v.(map[string]any); ok {
		if req, has := schema["required"].([]any); has {
			for _, r := range req {
				if _, present := obj[r.(string)]; !present {
					add("missing %q", r)
				}
			}
		}
		props, _ := schema["properties"].(map[string]any)
		for name, val := range obj {
			if sub, has := props[name].(map[string]any); has {
				validateSchema(sub, val, path+"."+name, errs)
			} else if ap, has := schema["additionalProperties"].(bool); has && !ap {
				add("unexpected %q", name)
			}
		}
	}
	if arr, ok := v.([]any); ok {
		if items, has := schema["items"].(map[string]any); has {
			for i, item := range arr {
				validateSchema(items, item, fmt.Sprintf("%s[%d]", path, i), errs)
			}
		}
	}
}

func eventSchemaErrors(schema map[string]any, e any) []string {
	var errs []string
	validateSchema(schema, e, "$", &errs)
	if obj, ok := e.(map[string]any); ok {
		if ty, isStr := obj["type"].(string); isStr {
			if ds, has := schema["dataByType"].(map[string]any)[ty].(map[string]any); has {
				validateSchema(ds, obj["data"], "$.data", &errs)
			}
		}
	}
	return errs
}

func TestEventSchema_ExamplesValidate_AndTheCLIReadsThem(t *testing.T) {
	schema := loadEventSchema(t)
	examples := schema["examples"].([]any)
	if len(examples) == 0 {
		t.Fatal("no examples")
	}
	for _, ex := range examples {
		if errs := eventSchemaErrors(schema, ex); len(errs) > 0 {
			t.Errorf("example invalid: %v", errs)
		}
		raw, _ := json.Marshal(ex)
		obj := ex.(map[string]any)
		if line := eventLine(raw); !strings.Contains(line, obj["type"].(string)) {
			t.Errorf("eventLine dropped the type: %q", line)
		}
	}
}

func TestEventSchema_TheValidatorRejectsWhatItShould(t *testing.T) {
	schema := loadEventSchema(t)
	var bad any
	_ = json.Unmarshal([]byte(`{"v":2,"id":"x","at":-1,"source":{},"type":"nope","subject":{"paneId":"3","extra":1},"data":null}`), &bad)
	errs := strings.Join(eventSchemaErrors(schema, bad), "\n")
	for _, needle := range []string{"$.v", "$.id", "$.at", "daemonInstanceId", "$.type", "$.subject.paneId", `"extra"`} {
		if !strings.Contains(errs, needle) {
			t.Errorf("no error for %s in:\n%s", needle, errs)
		}
	}
}

func TestEventSchema_EveryTypeHasADataShape(t *testing.T) {
	schema := loadEventSchema(t)
	types := schema["properties"].(map[string]any)["type"].(map[string]any)["enum"].([]any)
	data := schema["dataByType"].(map[string]any)
	if len(types) != len(data) {
		t.Fatalf("%d types, %d data shapes", len(types), len(data))
	}
	for _, ty := range types {
		if _, ok := data[ty.(string)]; !ok {
			t.Errorf("type %s has no data shape", ty)
		}
	}
}
