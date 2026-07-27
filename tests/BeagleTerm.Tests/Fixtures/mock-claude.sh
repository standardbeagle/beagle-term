#!/bin/bash
# Mock Claude CLI that simulates the stream-json protocol.
# Used by integration tests to avoid needing real API keys.
#
# Behavior matches real Claude CLI:
#   - With --input-format stream-json: ignores --print value, reads prompts from stdin
#   - Without --input-format stream-json: uses --print value as the prompt
#   - Outputs system init JSON, then assistant message, then result
#   - With stream-json input, loops reading stdin for follow-up messages

set -euo pipefail

SESSION_ID="mock-$(date +%s)-$$"
MODEL="mock-claude-test"
HAS_STREAM_INPUT=false
PRINT_PROMPT=""

# Parse args
while [[ $# -gt 0 ]]; do
    case $1 in
        --verbose)
            shift
            ;;
        --print)
            PRINT_PROMPT="$2"
            shift 2
            ;;
        --input-format|--output-format)
            if [[ "$1" == "--input-format" && "$2" == "stream-json" ]]; then
                HAS_STREAM_INPUT=true
            fi
            shift 2
            ;;
        --model)
            MODEL="$2"
            shift 2
            ;;
        *)
            shift
            ;;
    esac
done

# Emit system init
cat <<EOF
{"type":"system","subtype":"init","session_id":"$SESSION_ID","model":"$MODEL","tools":["Read","Write","Bash"],"mcp_servers":[],"permissionMode":"default"}
EOF

# Helper to emit an assistant response
emit_response() {
    local prompt="$1"
    local response="Echo: $prompt"

    cat <<EOF
{"type":"assistant","message":{"model":"$MODEL","id":"msg_mock_$(date +%s)","type":"message","role":"assistant","content":[{"type":"text","text":"$response"}],"stop_reason":"end_turn","usage":{"input_tokens":10,"output_tokens":5}},"session_id":"$SESSION_ID"}
EOF

    cat <<EOF
{"type":"result","subtype":"success","is_error":false,"duration_ms":100,"duration_api_ms":80,"num_turns":1,"result":"$response","session_id":"$SESSION_ID","total_cost_usd":0.001,"usage":{"input_tokens":10,"output_tokens":5}}
EOF
}

# Read a stream-json user message from stdin and extract content
read_stream_json_message() {
    while IFS= read -r line; do
        [[ -z "$line" ]] && continue
        if echo "$line" | grep -q '"type"[[:space:]]*:[[:space:]]*"user"'; then
            content=$(echo "$line" | sed -n 's/.*"content"[[:space:]]*:[[:space:]]*"\([^"]*\)".*/\1/p')
            if [[ -n "$content" ]]; then
                echo "$content"
                return 0
            fi
        fi
    done
    return 1
}

if [[ "$HAS_STREAM_INPUT" == "true" ]]; then
    # Stream-json mode: read ALL prompts from stdin (including initial)
    while content=$(read_stream_json_message); do
        emit_response "$content"
    done
else
    # One-shot mode: use --print value
    if [[ -n "$PRINT_PROMPT" ]]; then
        emit_response "$PRINT_PROMPT"
    fi
fi
