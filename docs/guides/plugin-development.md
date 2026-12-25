---
id: plugin-development-guide
title: Creating Your First Plugin
sidebar_label: First Plugin Tutorial
---

# Creating Your First Plugin

This guide walks you through creating a simple weather widget plugin.

## Prerequisites

- Node.js 18+
- pnpm (or npm)
- BeagleTerm installed

## Step 1: Scaffold the Plugin

```bash
./tools/create-beagle-plugin.sh weather-widget
cd weather-widget
pnpm install
```

## Step 2: Define the Manifest

Edit `manifest.kdl`:

```kdl
plugin {
  name "weather-widget"
  version "1.0.0"
  author "Your Name"
  description "Displays weather information"

  widgets {
    widget "weather" {
      component "dist/widget.js"
      title "Weather"
      description "Current weather conditions"
    }
  }
}
```

## Step 3: Create the Widget Component

The scaffold creates `src/Widget.svelte`, and its Vite config builds only that entry to `dist/widget.js`. Edit `src/Widget.svelte`:

```svelte
<script lang="ts">
  interface Props {
    data: {
      temperature: number;
      condition: string;
      humidity: number;
      location: string;
    };
    api: {
      send(type: string, payload: unknown): void;
      on(type: string, handler: (payload: unknown) => void): () => void;
      getTheme(): Record<string, string>;
      showNotification(severity: string, title: string, message: string): void;
    };
  }

  let { data, api }: Props = $props();

  const conditionEmoji = $derived(
    data.condition === 'sunny' ? '☀️' :
    data.condition === 'cloudy' ? '☁️' :
    data.condition === 'rainy' ? '🌧️' : '❓'
  );
</script>

<div class="weather-widget">
  <div class="location">{data.location}</div>
  <div class="main">
    <span class="emoji">{conditionEmoji}</span>
    <span class="temp">{data.temperature}°F</span>
  </div>
  <div class="details">
    <span class="humidity">💧 {data.humidity}%</span>
    <span class="condition">{data.condition}</span>
  </div>
</div>

<style>
  .weather-widget {
    background: var(--bg-secondary, #1e1e2e);
    border: 1px solid var(--border-color, #333);
    border-radius: 8px;
    padding: 12px 16px;
    font-family: var(--font-mono, monospace);
  }

  .location {
    font-size: 0.75em;
    color: var(--fg-muted, #888);
    text-transform: uppercase;
    letter-spacing: 0.05em;
  }

  .main {
    display: flex;
    align-items: center;
    gap: 8px;
    margin: 8px 0;
  }

  .emoji {
    font-size: 2em;
  }

  .temp {
    font-size: 1.5em;
    font-weight: 600;
  }

  .details {
    display: flex;
    gap: 12px;
    font-size: 0.85em;
    color: var(--fg-muted, #888);
  }
</style>
```

## Step 4: Build the Plugin

```bash
pnpm run build
```

## Step 5: Install the Plugin

```bash
mkdir -p ~/.beagleterm/plugins/weather-widget/dist
cp manifest.kdl ~/.beagleterm/plugins/weather-widget/
cp dist/*.js ~/.beagleterm/plugins/weather-widget/dist/
```

## Step 6: Test It

Create a PowerShell function to test:

```powershell
function Get-Weather {
    [CmdletBinding()]
    param(
        [string]$Location = "San Francisco"
    )

    [PSCustomObject]@{
        PSTypeName = 'BeagleWeather'
        __BeagleWidget = 'weather'
        Location = $Location
        Temperature = 72
        Condition = 'sunny'
        Humidity = 45
    }
}

Get-Weather
```

Run `Get-Weather` in BeagleTerm to inspect the returned object. It appears as an ordinary row because an output object opens a widget panel only when it also has a `RepoPath` property, and `Get-Weather` does not include one.

## Next Steps

- Add API calls to fetch real weather data
- Add refresh button
- Support multiple locations
- Add forecast display

See the [Plugin Development](/plugins/development) guide for advanced features.
