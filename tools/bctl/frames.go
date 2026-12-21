package main

// The daemon reads at most JsonRpcProtocol.MaxFrameChars UTF-16 units in one frame and drops the connection past it.
// bctl holds its own frames to the same limit.

// maxRequestChars is the longest request, in UTF-16 units, bctl sends (a test narrows it).
var maxRequestChars = 128 * 1024 * 1024

// maxReplyBytes is the longest line bctl reads, from the daemon or from an MCP client: a 128M-unit frame is at most
// three UTF-8 bytes a unit (a test narrows it).
var maxReplyBytes = 3 * 128 * 1024 * 1024
