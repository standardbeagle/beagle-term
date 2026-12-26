package main

import (
	gohtml "html"
	"regexp"
	"strings"
)

// The files a page names, found the way a browser reads them: in tags, not in scripts or comments.

// pageAttr is one attribute of a tag: its name in lower case, and where its value stands in the page (quotes included).
type pageAttr struct {
	name       string
	start, end int
	value      string
}

// cssURL is a file a stylesheet names.
var cssURL = regexp.MustCompile(`(?i)\burl\(\s*("[^"]*"|'[^']*'|[^\s"')]*)\s*\)`)

// loads names the attributes that make a tag load something else than a picture.
var loads = map[string]string{"script": "src", "link": "href", "iframe": "src", "video": "src", "audio": "src", "source": "src", "embed": "src", "object": "data"}

// rewritePictures puts what picture returns in the place of every picture the page names, and tells other each file it names that is no
// picture. picture returns ok false to leave the name as it is.
func rewritePictures(page string, picture func(src string) (string, bool), other func(src string)) string {
	var out strings.Builder
	done := 0
	put := func(start, end int, s string) {
		out.WriteString(page[done:start])
		out.WriteString(s)
		done = end
	}
	css := func(text string) string {
		return cssURL.ReplaceAllStringFunc(text, func(m string) string {
			src := strings.Trim(cssURL.FindStringSubmatch(m)[1], `"'`)
			if data, ok := picture(src); ok {
				return "url(" + data + ")"
			}
			return m
		})
	}
	for at := 0; at < len(page); {
		lt := strings.IndexByte(page[at:], '<')
		if lt < 0 {
			break
		}
		at += lt
		if strings.HasPrefix(page[at:], "<!--") {
			end := strings.Index(page[at+4:], "-->")
			if end < 0 {
				break
			}
			at += 4 + end + 3
			continue
		}
		name, attrs, end := readTag(page, at)
		if name == "" {
			at++
			continue
		}
		for _, a := range attrs {
			switch {
			case name == "img" && a.name == "src", name == "video" && a.name == "poster", name == "image" && (a.name == "href" || a.name == "xlink:href"):
				if data, ok := picture(strings.TrimSpace(a.value)); ok {
					put(a.start, a.end, `"`+data+`"`)
				}
			case (name == "img" || name == "source") && a.name == "srcset":
				put(a.start, a.end, `"`+gohtml.EscapeString(srcset(a.value, picture))+`"`)
			case a.name == "style" && strings.Contains(strings.ToLower(a.value), "url("):
				put(a.start, a.end, `"`+gohtml.EscapeString(css(a.value))+`"`)
			case loads[name] == a.name && a.value != "" && !strings.HasPrefix(a.value, "data:") && !strings.HasPrefix(a.value, "#"):
				other(a.value)
			}
		}
		at = end
		switch name {
		case "script", "style", "textarea", "title", "xmp", "noscript":
			// Text up to its own end tag, whatever is in it.
			stop := indexFold(page, "</"+name, at)
			if name == "style" {
				put(at, stop, css(page[at:stop]))
			}
			at = stop
		}
	}
	out.WriteString(page[done:])
	return out.String()
}

// indexFold finds the lower-case ASCII word from at on, in any case; the page's end when it is not there.
func indexFold(page, word string, at int) int {
	for i := at; i+len(word) <= len(page); i++ {
		if page[i] == word[0] && strings.EqualFold(page[i:i+len(word)], word) {
			return i
		}
	}
	return len(page)
}

func isSpace(c byte) bool { return c == ' ' || c == '\t' || c == '\n' || c == '\r' || c == '\f' }

// readTag reads the start tag at page[at] ('<'): its name in lower case ("" when it is none), its attributes, and where it ends.
func readTag(page string, at int) (name string, attrs []pageAttr, end int) {
	i := at + 1
	for i < len(page) && !isSpace(page[i]) && page[i] != '>' && page[i] != '/' {
		i++
	}
	name = strings.ToLower(page[at+1 : i])
	if name == "" || name[0] < 'a' || name[0] > 'z' {
		return "", nil, at + 1
	}
	for i < len(page) {
		for i < len(page) && (isSpace(page[i]) || page[i] == '/') {
			i++
		}
		if i >= len(page) {
			break
		}
		if page[i] == '>' {
			return name, attrs, i + 1
		}
		from := i
		for i < len(page) && !isSpace(page[i]) && page[i] != '>' && page[i] != '/' && (page[i] != '=' || i == from) {
			i++
		}
		a := pageAttr{name: strings.ToLower(page[from:i])}
		j := i
		for j < len(page) && isSpace(page[j]) {
			j++
		}
		if j >= len(page) || page[j] != '=' {
			continue
		}
		for j++; j < len(page) && isSpace(page[j]); j++ {
		}
		if j >= len(page) {
			break
		}
		a.start = j
		if q := page[j]; q == '"' || q == '\'' {
			close := strings.IndexByte(page[j+1:], q)
			if close < 0 {
				break
			}
			a.end = j + 1 + close + 1
			a.value = gohtml.UnescapeString(page[j+1 : a.end-1])
		} else {
			for j < len(page) && !isSpace(page[j]) && page[j] != '>' {
				j++
			}
			a.end = j
			a.value = gohtml.UnescapeString(page[a.start:j])
		}
		attrs = append(attrs, a)
		i = a.end
	}
	return "", nil, at + 1
}

// srcset puts the pictures of a srcset in place, each with its descriptor.
func srcset(value string, picture func(string) (string, bool)) string {
	var out []string
	for rest := value; ; {
		rest = strings.TrimLeft(rest, " \t\n\r\f,")
		if rest == "" {
			return strings.Join(out, ", ")
		}
		cut := strings.IndexAny(rest, " \t\n\r\f")
		if cut < 0 {
			cut = len(rest)
		}
		src, size := rest[:cut], ""
		rest = rest[cut:]
		if bare := strings.TrimRight(src, ","); bare != src {
			src = bare
		} else {
			size, rest, _ = strings.Cut(rest, ",")
		}
		if data, ok := picture(src); ok {
			src = data
		}
		out = append(out, strings.TrimSpace(src+" "+strings.TrimSpace(size)))
	}
}
