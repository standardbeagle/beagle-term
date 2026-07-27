// Package beagleterm provides a Go client for the BeagleTerm Terminal Socket Protocol.
//
// The protocol is JSON-RPC 2.0 over newline-delimited Unix domain sockets.
// Child processes connect to interact with the terminal host for iframe display,
// background tasks, and pub/sub events.
package beagleterm

import (
	"encoding/json"
	"fmt"
)

// JSON-RPC 2.0 version string.
const jsonrpcVersion = "2.0"

// Standard JSON-RPC 2.0 error codes.
const (
	ErrParseError     = -32700
	ErrInvalidRequest = -32600
	ErrMethodNotFound = -32601
	ErrInvalidParams  = -32602
	ErrInternalError  = -32603
)

// Custom BeagleTerm error codes.
const (
	ErrAuthRequired = -32000
	ErrAuthFailed   = -32001
)

// Request represents a JSON-RPC 2.0 request message.
type Request struct {
	Jsonrpc string          `json:"jsonrpc"`
	Method  string          `json:"method"`
	Params  json.RawMessage `json:"params,omitempty"`
	ID      int64           `json:"id"`
}

// Response represents a JSON-RPC 2.0 response message.
type Response struct {
	Jsonrpc string          `json:"jsonrpc"`
	Result  json.RawMessage `json:"result,omitempty"`
	Error   *RPCError       `json:"error,omitempty"`
	ID      int64           `json:"id"`
}

// Notification represents a JSON-RPC 2.0 notification (no ID, no response expected).
type Notification struct {
	Jsonrpc string          `json:"jsonrpc"`
	Method  string          `json:"method"`
	Params  json.RawMessage `json:"params,omitempty"`
}

// RPCError represents a JSON-RPC 2.0 error object.
type RPCError struct {
	Code    int             `json:"code"`
	Message string          `json:"message"`
	Data    json.RawMessage `json:"data,omitempty"`
}

// Error implements the error interface for RPCError.
func (e *RPCError) Error() string {
	if len(e.Data) > 0 {
		return fmt.Sprintf("rpc error %d: %s (data: %s)", e.Code, e.Message, string(e.Data))
	}
	return fmt.Sprintf("rpc error %d: %s", e.Code, e.Message)
}

// marshalRequest serializes a JSON-RPC 2.0 request with the given method, params, and ID.
func marshalRequest(method string, params any, id int64) ([]byte, error) {
	req := Request{
		Jsonrpc: jsonrpcVersion,
		Method:  method,
		ID:      id,
	}

	if params != nil {
		p, err := json.Marshal(params)
		if err != nil {
			return nil, fmt.Errorf("marshaling params for %q: %w", method, err)
		}
		req.Params = p
	}

	data, err := json.Marshal(req)
	if err != nil {
		return nil, fmt.Errorf("marshaling request for %q: %w", method, err)
	}
	return data, nil
}

// rawMessage is a helper that represents an incoming JSON-RPC message on the wire.
// It is used for initial parsing to determine whether the message is a response or notification.
type rawMessage struct {
	Jsonrpc string          `json:"jsonrpc"`
	ID      *int64          `json:"id,omitempty"`
	Method  string          `json:"method,omitempty"`
	Result  json.RawMessage `json:"result,omitempty"`
	Error   *RPCError       `json:"error,omitempty"`
	Params  json.RawMessage `json:"params,omitempty"`
}

// isResponse returns true if the raw message is a JSON-RPC response (has an ID and no method).
func (m *rawMessage) isResponse() bool {
	return m.ID != nil && m.Method == ""
}

// isNotification returns true if the raw message is a JSON-RPC notification (has a method and no ID).
func (m *rawMessage) isNotification() bool {
	return m.Method != "" && m.ID == nil
}
