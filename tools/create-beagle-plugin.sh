#!/usr/bin/env bash
set -euo pipefail

# create-beagle-plugin.sh - Scaffold a new BeagleTerm plugin project.
#
# Usage:
#   ./tools/create-beagle-plugin.sh <plugin-name> [target-directory]
#
# Arguments:
#   plugin-name       Name for the plugin (kebab-case recommended)
#   target-directory  Where to create the plugin folder (default: current directory)
#
# Example:
#   ./tools/create-beagle-plugin.sh my-custom-widget
#   ./tools/create-beagle-plugin.sh my-custom-widget ~/projects

print_usage() {
  echo "Usage: $0 <plugin-name> [target-directory]"
  echo ""
  echo "Arguments:"
  echo "  plugin-name       Name for the plugin (kebab-case recommended)"
  echo "  target-directory  Where to create the plugin folder (default: .)"
  echo ""
  echo "Example:"
  echo "  $0 my-custom-widget"
  echo "  $0 my-custom-widget ~/projects"
}

if [ $# -lt 1 ]; then
  print_usage
  exit 1
fi

PLUGIN_NAME="$1"
TARGET_DIR="${2:-.}"

# Validate plugin name: only lowercase alphanumeric and hyphens
if [[ ! "$PLUGIN_NAME" =~ ^[a-z][a-z0-9-]*$ ]]; then
  echo "Error: Plugin name must be kebab-case (lowercase letters, numbers, hyphens)."
  echo "       Example: my-custom-widget"
  exit 1
fi

PLUGIN_DIR="$TARGET_DIR/$PLUGIN_NAME"

if [ -d "$PLUGIN_DIR" ]; then
  echo "Error: Directory already exists: $PLUGIN_DIR"
  exit 1
fi

# Convert kebab-case to PascalCase for the widget component name
WIDGET_NAME=$(echo "$PLUGIN_NAME" | sed -r 's/(^|-)([a-z])/\U\2/g')

echo "Creating BeagleTerm plugin: $PLUGIN_NAME"
echo "  Directory: $PLUGIN_DIR"
echo "  Widget component: ${WIDGET_NAME}Widget"
echo ""

mkdir -p "$PLUGIN_DIR/src"

# --- manifest.kdl ---
cat > "$PLUGIN_DIR/manifest.kdl" << MANIFEST_EOF
plugin {
  name "$PLUGIN_NAME"
  version "0.1.0"
  author "Your Name"
  description "A BeagleTerm plugin"
  license "MIT"

  widgets {
    widget "${PLUGIN_NAME}" {
      component "dist/widget.js"
      title "$PLUGIN_NAME"
      description "Widget provided by $PLUGIN_NAME"
    }
  }

  beagleterm {
    min-version "1.0.0"
  }
}
MANIFEST_EOF

# --- package.json ---
cat > "$PLUGIN_DIR/package.json" << PKG_EOF
{
  "name": "${PLUGIN_NAME}",
  "version": "0.1.0",
  "private": true,
  "type": "module",
  "scripts": {
    "dev": "vite build --watch",
    "build": "vite build"
  },
  "devDependencies": {
    "@sveltejs/vite-plugin-svelte": "^5.0.0",
    "@tsconfig/svelte": "^5.0.0",
    "svelte": "^5.0.0",
    "typescript": "^5.6.0",
    "vite": "^6.0.0"
  }
}
PKG_EOF

# --- vite.config.ts ---
cat > "$PLUGIN_DIR/vite.config.ts" << 'VITE_EOF'
import { defineConfig } from 'vite';
import { svelte } from '@sveltejs/vite-plugin-svelte';

export default defineConfig({
  plugins: [svelte({ compilerOptions: { css: 'injected' } })],
  build: {
    lib: {
      entry: 'src/Widget.svelte',
      formats: ['es'],
      fileName: 'widget'
    },
    outDir: 'dist',
    rollupOptions: {
      external: []
    }
  }
});
VITE_EOF

# --- tsconfig.json ---
cat > "$PLUGIN_DIR/tsconfig.json" << 'TS_EOF'
{
  "extends": "@tsconfig/svelte/tsconfig.json",
  "compilerOptions": {
    "target": "ESNext",
    "module": "ESNext",
    "moduleResolution": "bundler",
    "strict": true,
    "noEmit": true
  },
  "include": ["src/**/*"]
}
TS_EOF

# --- src/Widget.svelte ---
cat > "$PLUGIN_DIR/src/Widget.svelte" << SVELTE_EOF
<script lang="ts">
  interface PluginAPI {
    send(type: string, payload: unknown): void;
    on(type: string, handler: (payload: unknown) => void): () => void;
    getTheme(): Record<string, string>;
    showNotification(severity: string, title: string, message: string): void;
  }

  interface Props {
    data: Record<string, unknown>;
    api: PluginAPI;
  }

  let { data, api }: Props = \$props();
</script>

<div class="widget-root">
  <h3 class="widget-title">$PLUGIN_NAME</h3>
  <pre class="widget-data">{JSON.stringify(data, null, 2)}</pre>
</div>

<style>
  .widget-root {
    border: 1px solid var(--border-color, #333);
    border-radius: 6px;
    padding: 8px 12px;
    background-color: var(--bg-secondary, #1e1e2e);
    font-size: 0.85em;
    font-family: var(--font-mono, monospace);
  }

  .widget-title {
    margin: 0 0 8px 0;
    font-size: 1em;
    font-weight: 600;
    color: var(--fg-primary, #cdd6f4);
  }

  .widget-data {
    margin: 0;
    font-size: 0.9em;
    color: var(--fg-secondary, #a6adc8);
    white-space: pre-wrap;
    word-break: break-all;
    max-height: 200px;
    overflow-y: auto;
  }
</style>
SVELTE_EOF

echo "Plugin scaffolded successfully."
echo ""
echo "Next steps:"
echo "  1. cd $PLUGIN_DIR"
echo "  2. pnpm install"
echo "  3. Edit src/Widget.svelte to build your widget"
echo "  4. pnpm run build"
echo "  5. Copy the plugin folder to ~/.beagleterm/plugins/"
echo ""
echo "For development with live rebuild:"
echo "  pnpm run dev"
echo ""
echo "See docs/plugin-development.md for the full guide."
