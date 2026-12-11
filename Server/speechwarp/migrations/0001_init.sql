-- Devices running the app, the lines they log, and commands waiting for them.
CREATE TABLE devices (
  id TEXT PRIMARY KEY,
  name TEXT,
  platform TEXT,
  app_version TEXT,
  first_seen INTEGER NOT NULL,
  last_seen INTEGER NOT NULL
);

CREATE TABLE logs (
  id INTEGER PRIMARY KEY AUTOINCREMENT,
  device TEXT NOT NULL,
  at INTEGER NOT NULL,      -- when it happened on the device, ms since 1970
  received INTEGER NOT NULL,
  kind TEXT NOT NULL,       -- "console", "error", "event", "metric", "diagnostic"
  text TEXT NOT NULL
);
CREATE INDEX logs_device_at ON logs (device, at);
CREATE INDEX logs_kind_at ON logs (kind, at);

CREATE TABLE commands (
  id INTEGER PRIMARY KEY AUTOINCREMENT,
  device TEXT NOT NULL,     -- a device id, or "*" for every device
  command TEXT NOT NULL,    -- "upload-files", "ping"
  args TEXT,
  created INTEGER NOT NULL,
  done INTEGER,             -- when the device reported it done
  result TEXT
);
CREATE INDEX commands_device ON commands (device, done);
