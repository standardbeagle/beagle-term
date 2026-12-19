# BeagleTerm telemetry collector

A Cloudflare Worker with a D1 database that receives BeagleTerm's **opt-in** usage statistics and
feedback. What the app sends, and what it never sends, is in
[docs/privacy/telemetry.md](../../docs/privacy/telemetry.md). Both the app and this Worker validate
every payload against the same schema file,
[docs/privacy/telemetry-schema.v1.json](../../docs/privacy/telemetry-schema.v1.json). Anything the
file doesn't name is refused.

**This repository does not deploy it.** Nothing here creates Cloudflare resources or DNS records. The
app's release build keeps `TelemetryPolicy.DefaultCollectorLive = false`, so sending is a no-op until
someone completes the steps below and flips that flag in a release.

## Endpoints

| Method and path | Auth | What it does |
|---|---|---|
| `POST /v1/batch` | none | Stores one install's day of counts. The body is validated against the schema. The Worker refuses a body over 32 KB (413), an unknown field, key or value (400), a day outside the last 15 days (400), and more than 20 requests an hour from one install id (429). A resend of the same day replaces the earlier one. |
| `POST /v1/feedback` | none | Stores a feedback message the user wrote and reviewed. It carries no install id. The body is limited to 24 KB, and the Worker accepts at most 300 messages an hour in total. |
| `DELETE /v1/install/<id>` | none | Deletes every raw row of that install id and subtracts its share from the aggregates. An unknown id answers `deleted: 0`. Deletes are limited to 600 an hour in total. |
| `GET /v1/aggregates?kind=installs\|features\|perf\|errors&from=YYYY-MM-DD&to=YYYY-MM-DD` | `Authorization: Bearer $ADMIN_TOKEN` | Returns aggregate rows: a number of installs per day, version, OS and dimension, with no install ids. The range is at most 92 days and at most 10,000 rows. |
| `GET /v1/health` | none | Returns `{ ok, schema }`. |

The app treats any 4xx answer other than 408 or 429 as final, and drops that batch. It treats 408,
429, 5xx and network failures as retryable, three times at most.

## Data and retention

- `batches` holds one row per install per day (raw). It's deleted after **90 days** by the daily cron
  (`17 3 * * *`), and at once by `DELETE /v1/install/<id>`.
- `feedback` (raw) is deleted after **90 days**. Copy anything worth keeping into an issue.
- `agg_*` tables hold counts of installs, and the sum of each count range's lower bound, per day,
  version and OS. They're **kept**, and they hold no install id.
- `rate` holds fixed-window counters keyed by `batch:<install id>`, `feedback` or `delete`. Counters
  are swept after a day, and a delete removes the install's counter.

The Worker never reads the client's address, user agent or any header beyond `Content-Type`,
`Content-Length` and, for `/v1/aggregates`, `Authorization`. It doesn't log requests: `observability`
is off in `wrangler.toml`. **Cloudflare's edge still sees the address in transit**, as for any site
behind it. Don't enable Logpush, Workers Logs or Analytics Engine on this Worker without updating the
privacy page first.

## Develop and test

```sh
pnpm install
pnpm test          # vitest inside workerd (Miniflare) with a local D1, migrated per test file
pnpm typecheck
pnpm dev           # wrangler dev; then pnpm db:migrate:local once
```

The tests include `test/schema.test.ts`, which runs the shared verdicts in
`docs/privacy/telemetry-schema-cases.json`. The app's `TelemetrySchemaTests` runs the same file, so
the two validators can't drift apart. Point a dev build at a local Worker with
`BEAGLE_TELEMETRY=dry-run` (shows the consent flow, sends nothing) or
`BEAGLE_TELEMETRY_URL=http://127.0.0.1:8787` with a release-stamped build.

## Deploy (done by the maintainer, not by CI)

You need a Cloudflare account that holds the `standardbeagle.com` zone, and `wrangler login` (or
`CLOUDFLARE_API_TOKEN` with *Workers Scripts: Edit*, *D1: Edit* and, for the custom domain, *Workers
Routes: Edit* on the zone).

1. Create the database, then copy the printed `database_id` into `wrangler.toml`:

   ```sh
   pnpm wrangler d1 create beagleterm-telemetry
   ```

2. Apply the migrations:

   ```sh
   pnpm db:migrate:remote
   ```

3. Set the admin token. Use at least 16 characters; the endpoint stays closed while the token is
   unset or shorter:

   ```sh
   openssl rand -hex 32 | pnpm wrangler secret put ADMIN_TOKEN
   ```

   Keep the token in a password manager, and in BeagleTerm's Settings › Secrets if you read the
   aggregates from a terminal.

4. Uncomment the `routes` line in `wrangler.toml`
   (`telemetry.dev.standardbeagle.com`, `custom_domain = true`). Wrangler then creates the DNS record
   and certificate on deploy.

5. Deploy:

   ```sh
   pnpm run deploy
   ```

6. Check it:

   ```sh
   curl -s https://telemetry.dev.standardbeagle.com/v1/health
   curl -s -H "Authorization: Bearer $ADMIN_TOKEN" \
     "https://telemetry.dev.standardbeagle.com/v1/aggregates?kind=installs"
   ```

7. Turn it on in the app: set `TelemetryPolicy.DefaultCollectorLive = true`
   (`src/BeagleTerm/App/Telemetry/TelemetryPolicy.cs`) in a release. Until then, a "yes" only logs
   locally what would have been sent ("not-sent-no-collector" in Settings › Privacy › Sent log).

**Secrets and settings summary**

- `ADMIN_TOKEN` (Worker secret) is the bearer for `GET /v1/aggregates`. It's the only secret.
- `database_id` (in `wrangler.toml`) isn't a secret, but it is account-specific.
- The Cloudflare API token, or `wrangler login`, is used on the deploying machine only. Never commit
  it.

## Follow-ups

- **A dashboard.** For now, read the aggregates with `GET /v1/aggregates`, or with
  `wrangler d1 execute beagleterm-telemetry --remote --command "SELECT …"`. A small authenticated
  page charting installs per version and OS, feature use, startup and connect time, and top error
  signatures is the next step.
- **Remote daemon counts.** WSL and SSH daemons' counts aren't collected in v1 (see the privacy
  page).
