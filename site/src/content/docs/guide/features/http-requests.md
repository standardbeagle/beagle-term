---
title: HTTP requests
description: Turn a curl command into an editable request panel, send requests from the host your terminal runs on, and script them with bctl http.
---

When you test an API with `curl`, small tweaks mean editing one long, quoted command over and over. `bctl` is BeagleTerm's command-line tool, and every BeagleTerm terminal has it. Put `bctl http` in front of a URL or `curl` command to open an editable request panel instead.

```bash
bctl http http://localhost:3000/api/items
```

That command opens the panel as a new tab over your terminal with the request filled in. Nothing is sent until you press **Send** or `Enter` in the URL field. The **Console** tab holds the desktop's command bar and its terminals. Click **Console** or the terminal tab next to the panel to return to your terminal. **Move** on the panel's tab puts the panel beside your terminal or in another desktop.

There's no menu entry for a new panel, so open one with `bctl http`.

## Editing and resending a request

![Opening a failing curl line with bctl http, fixing quoted stock in the Body tab after status 422, and clicking Send for 201](film:api-call)

`bctl http` takes `curl`'s arguments. Paste a command from API docs or **Copy as cURL** after `bctl http`.

Something has to listen on port 3000 for the example below. Otherwise, **Send** answers `Connection refused`.

```bash
bctl http curl -X POST http://localhost:3000/api/items --json '{"name": "chair", "stock": "4"}'
```

Press **Send**. The demo API used for this example answers `422` with the error `stock must be a number`. Your own API answers in its own words. Open the **Body** tab, change `"4"` to `4`, and press **Send** again. This time the demo API answers `201`. You fixed the body in a text field instead of editing the long, quoted command line in the shell.

If `bctl http` doesn't know an option, it refuses the command and names that option. Leave that option out.

## Requests from the terminal's host

Requests run from your terminal's host, not the machine showing the window. A session server is the program that holds your sessions on a host. In an SSH session with a session server on a remote computer, `localhost` is that remote computer. You can reach a service listening only on that computer without a tunnel. See [Remoting](../../features/remoting/).

## Use a request again

**History** and **Collections** are buttons under the request. **History** keeps up to 200 requests from your terminal's host until that host's session server restarts. Click a line in **History** to load that request again.

**Collections** saves requests under a name on that host. Click **Collections**, type a name and a collection, and press **Save**. Click a saved name to load that request.

## Environments

Environments let you run the same request against your computer and a test server. A placeholder like `{{base}}` in a URL is filled in from the environment you pick.

The panel can't create an environment yet, so write `environments.json` in the `http-client` folder of BeagleTerm's data folder on your terminal's host. That folder is `~/.config/beagleterm/http-client/` unless you moved the data folder. On Windows, use `.config\beagleterm\http-client` in your user folder.

```json
{
  "version": 1,
  "items": [
    {
      "name": "dev",
      "variables": [
        {
          "name": "base",
          "value": "http://localhost:3000",
          "enabled": true
        }
      ]
    }
  ]
}
```

Once an environment exists, an environment list appears on the URL line. You can also pass an environment with `--env`:

```bash
bctl http --env dev "{{base}}/api/items"
```

Keep passwords and tokens out of this file. Store each one in [Secrets](../../features/secrets/) and set the variable to `{{secret:NAME}}`. When you pick an environment, the panel names the variables to move.

## Secrets

When a request contains `{{secret:NAME}}`, BeagleTerm puts the stored secret's value in when the request is sent. The panel and its history keep the `{{…}}` text.

Store the secret in [Secrets](../../features/secrets/) first. Then put `{{secret:WEATHER_API_KEY}}` in a header, the **Auth** tab, the URL, or the body.

## Reloading the window

After a reload, the panel comes back with its request and sends nothing. Typed passwords and tokens must be entered again. Use `{{secret:NAME}}` to avoid re-entering them. See [Persistence](../../features/persistence/).

## From scripts

Add `--send` to send a request at once. That flag prints the body in your terminal and opens the panel with the response. For scripts, `--send --json` prints the request and response as JSON and opens no panel:

```bash
bctl http --send --json http://localhost:3000/api/items
```

Put `bctl`'s own flags (`--send`, `--json`, `--env`) before the URL or command. While `--send` and `--json` also work as the very last arguments of the command, anywhere else after the URL `--json` is `curl`'s flag and takes a value. See [bctl](../../reference/bctl/).

With `--send`, `bctl http` returns `curl`'s exit codes. Passing `curl`'s `-f` flag treats a status of 400 or more as an error.

| Exit code | Meaning |
| --- | --- |
| `6` | The host wasn't found. |
| `7` | The connection was refused. |
| `22` | The status was 400 or more with `-f`. |
| `28` | The request timed out. |

## Limits

- The panel supports `http` and `https` only.
- Redirects aren't followed unless you turn on **Follow redirects (-L)** on the **Options** tab.
- A request with no answer ends after 100 seconds. Set a shorter timeout under **Timeout (s)** on the **Options** tab. A longer timeout still ends at 100 seconds.
- Responses can be up to 10 MB. The panel shows the first 1 MB.
- File uploads, client certificates, WebSockets, and image previews aren't supported.
