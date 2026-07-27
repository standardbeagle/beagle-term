#!/bin/bash
# Mock AI CLI for AiSessionManager tests.
# Reads lines from stdin and echoes them to stdout.
# Exits when stdin closes (EOF) or receives "exit" command.

while IFS= read -r line; do
    if [[ "$line" == "exit" ]]; then
        exit 0
    fi
    echo "echo: $line"
done
