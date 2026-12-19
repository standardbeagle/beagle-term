-- BeagleTerm usage statistics: raw rows (90 days, deletable by install id) and aggregates (kept).
-- Nothing here holds an IP address, a user agent or any request header: the Worker never reads them.

-- One row per install per day. A resend of the same day replaces it (and its share of the aggregates).
CREATE TABLE batches (
  install_id   TEXT    NOT NULL,
  day          TEXT    NOT NULL,
  received_at  INTEGER NOT NULL,          -- unix seconds; drives the 90-day expiry
  version      TEXT    NOT NULL,
  os           TEXT    NOT NULL,
  body         TEXT    NOT NULL,          -- the validated batch, exactly as the schema allowed it
  PRIMARY KEY (install_id, day)
);
CREATE INDEX batches_received ON batches (received_at);

-- Feedback carries no install id: it cannot be joined to statistics, and it expires like raw rows.
CREATE TABLE feedback (
  id           INTEGER PRIMARY KEY AUTOINCREMENT,
  received_at  INTEGER NOT NULL,
  kind         TEXT    NOT NULL,
  body         TEXT    NOT NULL
);
CREATE INDEX feedback_received ON feedback (received_at);

-- Aggregates: counts of installs per (day, dimension), with no install id. A delete subtracts the
-- deleted rows' share, so "delete my data" leaves nothing of the install behind, aggregated or not.
-- events_min sums the lower bound of each reported count range ("at least this many").
CREATE TABLE agg_installs (
  day TEXT NOT NULL, version TEXT NOT NULL, channel TEXT NOT NULL, install TEXT NOT NULL,
  os TEXT NOT NULL, os_version TEXT NOT NULL, arch TEXT NOT NULL,
  installs INTEGER NOT NULL DEFAULT 0,
  PRIMARY KEY (day, version, channel, install, os, os_version, arch)
);

CREATE TABLE agg_features (
  day TEXT NOT NULL, version TEXT NOT NULL, os TEXT NOT NULL, feature TEXT NOT NULL, count_range TEXT NOT NULL,
  installs INTEGER NOT NULL DEFAULT 0, events_min INTEGER NOT NULL DEFAULT 0,
  PRIMARY KEY (day, version, os, feature, count_range)
);

CREATE TABLE agg_perf (
  day TEXT NOT NULL, version TEXT NOT NULL, os TEXT NOT NULL, metric TEXT NOT NULL, duration TEXT NOT NULL,
  installs INTEGER NOT NULL DEFAULT 0, events_min INTEGER NOT NULL DEFAULT 0,
  PRIMARY KEY (day, version, os, metric, duration)
);

CREATE TABLE agg_errors (
  day TEXT NOT NULL, version TEXT NOT NULL, os TEXT NOT NULL, process TEXT NOT NULL,
  type TEXT NOT NULL, frames TEXT NOT NULL,
  installs INTEGER NOT NULL DEFAULT 0, events_min INTEGER NOT NULL DEFAULT 0,
  PRIMARY KEY (day, version, os, process, type, frames)
);

-- Fixed-window request counters. Keys are "batch:<install id>", "delete:<install id>" or "feedback";
-- never an address. Rows older than a day are swept by the cron.
CREATE TABLE rate (
  key          TEXT    NOT NULL,
  window_start INTEGER NOT NULL,
  n            INTEGER NOT NULL,
  PRIMARY KEY (key, window_start)
);
