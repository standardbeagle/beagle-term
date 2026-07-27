package beagleterm

import (
	"context"
	"encoding/json"
	"fmt"
)

// iframeRequestParams is the parameter struct for iframe.request.
type iframeRequestParams struct {
	Mode    string `json:"mode"`
	Content string `json:"content,omitempty"`
	URL     string `json:"url,omitempty"`
	Title   string `json:"title,omitempty"`
}

// iframePostMessageParams is the parameter struct for iframe.postMessage.
type iframePostMessageParams struct {
	Data any `json:"data"`
}

// RequestIframeSrcDoc requests an iframe overlay with inline HTML content.
// The title parameter is optional and may be empty.
func (c *Client) RequestIframeSrcDoc(ctx context.Context, content, title string) error {
	if content == "" {
		return fmt.Errorf("beagleterm: iframe srcdoc content must not be empty")
	}

	params := &iframeRequestParams{
		Mode:    "srcdoc",
		Content: content,
		Title:   title,
	}

	_, err := c.call(ctx, "iframe.request", params)
	if err != nil {
		return fmt.Errorf("beagleterm: iframe.request (srcdoc): %w", err)
	}
	return nil
}

// RequestIframeSrc requests an iframe overlay pointing to a localhost URL.
// The title parameter is optional and may be empty.
func (c *Client) RequestIframeSrc(ctx context.Context, url, title string) error {
	if url == "" {
		return fmt.Errorf("beagleterm: iframe src URL must not be empty")
	}

	params := &iframeRequestParams{
		Mode:  "src",
		URL:   url,
		Title: title,
	}

	_, err := c.call(ctx, "iframe.request", params)
	if err != nil {
		return fmt.Errorf("beagleterm: iframe.request (src): %w", err)
	}
	return nil
}

// ReleaseIframe releases (closes) the iframe overlay.
func (c *Client) ReleaseIframe(ctx context.Context) error {
	_, err := c.call(ctx, "iframe.release", nil)
	if err != nil {
		return fmt.Errorf("beagleterm: iframe.release: %w", err)
	}
	return nil
}

// PostMessageToIframe sends a postMessage to the iframe content.
// The data parameter must be JSON-serializable.
func (c *Client) PostMessageToIframe(ctx context.Context, data any) error {
	params := &iframePostMessageParams{Data: data}
	_, err := c.call(ctx, "iframe.postMessage", params)
	if err != nil {
		return fmt.Errorf("beagleterm: iframe.postMessage: %w", err)
	}
	return nil
}

// OnIframeMessage registers a callback that is invoked when the iframe sends
// a postMessage to the host. The callback receives the raw JSON data.
// Only one handler may be registered at a time; calling this again replaces the previous handler.
// The handler is called in its own goroutine and must not block.
func (c *Client) OnIframeMessage(handler func(data json.RawMessage)) {
	c.onNotification("iframe.message", func(params json.RawMessage) {
		// params is {"data": ...}, extract the data field.
		var envelope struct {
			Data json.RawMessage `json:"data"`
		}
		if err := json.Unmarshal(params, &envelope); err != nil {
			return
		}
		handler(envelope.Data)
	})
}
