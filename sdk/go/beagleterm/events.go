package beagleterm

import (
	"context"
	"encoding/json"
	"fmt"
)

// eventPublishParams is the parameter struct for event.publish.
type eventPublishParams struct {
	Topic string `json:"topic"`
	Data  any    `json:"data,omitempty"`
}

// eventSubscribeParams is the parameter struct for event.subscribe / event.unsubscribe.
type eventSubscribeParams struct {
	Topic string `json:"topic"`
}

// Publish publishes an event to all other subscribed clients on the given topic.
// The data parameter is optional and must be JSON-serializable if provided.
func (c *Client) Publish(ctx context.Context, topic string, data any) error {
	if topic == "" {
		return fmt.Errorf("beagleterm: event topic must not be empty")
	}

	params := &eventPublishParams{Topic: topic, Data: data}
	_, err := c.call(ctx, "event.publish", params)
	if err != nil {
		return fmt.Errorf("beagleterm: event.publish: %w", err)
	}
	return nil
}

// Subscribe subscribes to events on the given topic and registers a handler
// that will be called for each received event.delivery notification on that topic.
// The handler receives the raw JSON data payload from the event.
// The handler is called in its own goroutine and must not block for extended periods.
//
// Calling Subscribe again with the same topic replaces the handler.
func (c *Client) Subscribe(ctx context.Context, topic string, handler func(data json.RawMessage)) error {
	if topic == "" {
		return fmt.Errorf("beagleterm: event topic must not be empty")
	}

	params := &eventSubscribeParams{Topic: topic}
	_, err := c.call(ctx, "event.subscribe", params)
	if err != nil {
		return fmt.Errorf("beagleterm: event.subscribe: %w", err)
	}

	// Register the handler in the per-topic map.
	c.eventHandlersMu.Lock()
	c.eventTopicHandlers[topic] = handler
	c.eventHandlersMu.Unlock()

	// Ensure the event.delivery dispatcher is installed.
	c.installEventDispatcherOnce.Do(func() {
		c.onNotification("event.delivery", c.dispatchEvent)
	})

	return nil
}

// Unsubscribe unsubscribes from events on the given topic and removes the handler.
func (c *Client) Unsubscribe(ctx context.Context, topic string) error {
	if topic == "" {
		return fmt.Errorf("beagleterm: event topic must not be empty")
	}

	params := &eventSubscribeParams{Topic: topic}
	_, err := c.call(ctx, "event.unsubscribe", params)
	if err != nil {
		return fmt.Errorf("beagleterm: event.unsubscribe: %w", err)
	}

	c.eventHandlersMu.Lock()
	delete(c.eventTopicHandlers, topic)
	c.eventHandlersMu.Unlock()

	return nil
}

// dispatchEvent is the notification handler for event.delivery.
// It extracts the topic and routes to the appropriate per-topic handler.
func (c *Client) dispatchEvent(params json.RawMessage) {
	var envelope struct {
		Topic string          `json:"topic"`
		Data  json.RawMessage `json:"data"`
	}
	if err := json.Unmarshal(params, &envelope); err != nil {
		return
	}

	c.eventHandlersMu.RLock()
	handler, ok := c.eventTopicHandlers[envelope.Topic]
	c.eventHandlersMu.RUnlock()

	if ok {
		handler(envelope.Data)
	}
}
