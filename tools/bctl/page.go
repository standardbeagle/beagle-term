package main

import (
	"crypto/sha256"
	"encoding/base64"
	"encoding/hex"
	"encoding/json"
	"errors"
	"fmt"
	"net/http"
	"net/url"
	"os"
	"path/filepath"
	"strings"
	"unicode/utf8"
)

// A page for the panel (docs/features/surfaces.md, Pages): a whole HTML document with its pictures, from a file. It goes
// to the daemon in parts over the connection the command already has, so nothing serves it and no address is involved.

const (
	// maxPageBytes is the daemon's bound (PageUploads.MaxPageBytes), pictures included.
	maxPageBytes = 16 * 1024 * 1024
	// pageInlineBytes: a page up to this size travels inside the request, which every daemon takes.
	pageInlineBytes = 256 * 1024
	// oldFrameBytes and oldNoticeBytes are what a daemon from before page.begin takes in one request.
	oldFrameBytes  = 512 * 1024
	oldNoticeBytes = 1024 * 1024
)

func sizeText(n int) string {
	if n < 1024*1024 {
		return fmt.Sprintf("%d KB", (n+1023)/1024)
	}
	return strings.TrimSuffix(fmt.Sprintf("%.1f", float64(n)/(1024*1024)), ".0") + " MB"
}

// readPage reads an HTML file and puts the pictures it names by a relative path into it. missing names what the page asks
// for and the panel cannot load: the panel has no network, and no folder to look in.
func readPage(read func(string) ([]byte, error), path string) (html string, missing []string, err error) {
	b, err := readBounded(read, path, maxPageBytes)
	if err != nil {
		return "", nil, fmt.Errorf("%w. The panel takes a page up to %s, pictures included", err, sizeText(maxPageBytes))
	}
	html = strings.TrimPrefix(string(b), "\ufeff")
	if !utf8.ValidString(html) || strings.ContainsRune(html, 0) {
		return "", nil, fmt.Errorf("%s is not UTF-8 text; save it as UTF-8", path)
	}
	if strings.TrimSpace(html) == "" {
		return "", nil, fmt.Errorf("%s is empty", path)
	}
	dir, total := filepath.Dir(path), len(html)
	var tooLarge error
	named := map[string]bool{}
	miss := func(src string) {
		if !named[src] {
			named[src] = true
			missing = append(missing, src)
		}
	}
	html = rewritePictures(html, func(src string) (string, bool) {
		if src == "" || strings.HasPrefix(src, "#") || strings.HasPrefix(src, "data:") || strings.HasPrefix(src, "blob:") || tooLarge != nil {
			return "", false
		}
		data, ok := pictureData(read, dir, src)
		if !ok {
			miss(src)
			return "", false
		}
		if total += len(data); total > maxPageBytes {
			tooLarge = fmt.Errorf("%s with its pictures is over %s, the most the panel takes; save the pictures smaller (WebP or JPEG at the size shown), or split it into two pages",
				path, sizeText(maxPageBytes))
			return "", false
		}
		return data, true
	}, miss)
	if tooLarge != nil {
		return "", nil, tooLarge
	}
	return html, missing, nil
}

// pictureData is a picture beside the page as a data: address. Only a relative path, and only what is a picture.
func pictureData(read func(string) ([]byte, error), dir, src string) (string, bool) {
	u, err := url.Parse(src)
	if err != nil || u.Scheme != "" || u.Host != "" || u.Path == "" || strings.HasPrefix(u.Path, "/") {
		return "", false
	}
	file := filepath.Join(dir, filepath.FromSlash(u.Path))
	// A pipe or a device never ends, or waits for good.
	if st, err := os.Stat(file); err != nil || !st.Mode().IsRegular() {
		return "", false
	}
	b, err := readBounded(read, file, maxPageBytes)
	if err != nil {
		return "", false
	}
	kind, _, _ := strings.Cut(http.DetectContentType(b), ";")
	if strings.EqualFold(filepath.Ext(u.Path), ".svg") && strings.Contains(string(b), "<svg") {
		kind = "image/svg+xml"
	}
	if !strings.HasPrefix(kind, "image/") {
		return "", false
	}
	return "data:" + kind + ";base64," + base64.StdEncoding.EncodeToString(b), true
}

// missingNote says what will not show, or "".
func missingNote(missing []string) string {
	if len(missing) == 0 {
		return ""
	}
	shown := missing
	if len(shown) > 5 {
		shown = shown[:5]
	}
	names := make([]string, len(shown))
	for i, s := range shown {
		names[i] = clip(s, 80)
	}
	return fmt.Sprintf("the page names %d file(s) the panel cannot load (no network, no folder): %s. Put scripts and styles inline and pictures beside the page",
		len(missing), strings.Join(names, ", "))
}

// setPage puts a page into a frame surface's data.
func setPage(params map[string]any, html string) {
	data := map[string]any{}
	if old, ok := params["data"].(map[string]any); ok {
		for k, v := range old {
			data[k] = v
		}
	}
	data["html"] = html
	params["data"] = data
}

// pageFromFile makes a surface's params show the page in a file. note: what it names that will not show.
func pageFromFile(params map[string]any, path string) (note string, err error) {
	html, missing, err := readPage(os.ReadFile, path)
	if err != nil {
		return "", err
	}
	setPage(params, html)
	return missingNote(missing), nil
}

// withNote adds a note for the agent after a tool's JSON reply.
func withNote(reply string, note string, err error) (string, error) {
	if err != nil || note == "" {
		return reply, err
	}
	return reply + "\nNote: " + note + ".", nil
}

// takeLargePage takes a page too large for one request out of params (a copy): a frame's data.html, or a notice's html.
func takeLargePage(params map[string]any) (map[string]any, string) {
	out := make(map[string]any, len(params)+1)
	for k, v := range params {
		out[k] = v
	}
	if h, ok := out["html"].(string); ok && len(h) > pageInlineBytes {
		delete(out, "html")
		return out, h
	}
	data, ok := out["data"].(map[string]any)
	if !ok {
		return params, ""
	}
	h, ok := data["html"].(string)
	if !ok || len(h) <= pageInlineBytes {
		return params, ""
	}
	rest := make(map[string]any, len(data))
	for k, v := range data {
		if k != "html" {
			rest[k] = v
		}
	}
	out["data"] = rest
	return out, h
}

// callWithPage calls method, sending a large page in params ahead of it in parts. A daemon replaced while it was being
// sent (a live upgrade) has none of the parts: the page is sent once more.
func callWithPage(c caller, method string, params map[string]any) (json.RawMessage, error) {
	rest, html := takeLargePage(params)
	if html == "" {
		return c.Call(method, params)
	}
	for again := false; ; again = true {
		id, err := uploadPage(c, html)
		if err == nil {
			rest["page"] = id
			var raw json.RawMessage
			if raw, err = c.Call(method, rest); err == nil {
				return raw, nil
			}
		}
		if refusalReason(err) == "no-upload" && !again {
			continue
		}
		var rpc *RPCError
		if errors.As(err, &rpc) && rpc.Code == -32601 {
			// A host from before pages in parts: what fits one request there still goes.
			limit := oldFrameBytes
			if _, notice := params["html"]; notice {
				limit = oldNoticeBytes
			}
			if len(html) <= limit {
				return c.Call(method, params)
			}
			return nil, fmt.Errorf("the page is %s, and this host's BeagleTerm is an older one that takes up to %s; update it there, or make the page smaller",
				sizeText(len(html)), sizeText(limit))
		}
		return nil, err
	}
}

func refusalReason(err error) string {
	var rpc *RPCError
	if !errors.As(err, &rpc) {
		return ""
	}
	var d struct {
		Reason string `json:"reason"`
	}
	_ = json.Unmarshal(rpc.Data, &d)
	return d.Reason
}

// uploadPage sends a page in parts and returns the upload's id, which a post then names.
func uploadPage(c caller, html string) (string, error) {
	sum := sha256.Sum256([]byte(html))
	raw, err := c.Call("page.begin", map[string]any{"bytes": len(html), "sha256": hex.EncodeToString(sum[:])})
	if err != nil {
		return "", err
	}
	var begun struct {
		Page      string `json:"page"`
		PartBytes int    `json:"partBytes"`
	}
	if err := json.Unmarshal(raw, &begun); err != nil || begun.Page == "" || begun.PartBytes <= 0 {
		return "", errors.New("unreadable page.begin reply")
	}
	for at := 0; at < len(html); at += begun.PartBytes {
		end := min(at+begun.PartBytes, len(html))
		if _, err := c.Call("page.part", map[string]any{"page": begun.Page, "offset": at,
			"data": base64.StdEncoding.EncodeToString([]byte(html[at:end]))}); err != nil {
			return "", err
		}
	}
	return begun.Page, nil
}
