-- A phone closed just after sending its log lines sends them again when next opened: keep one of each.
DELETE FROM logs WHERE id NOT IN (SELECT MIN(id) FROM logs GROUP BY device, at, kind, text);
CREATE UNIQUE INDEX IF NOT EXISTS logs_once ON logs (device, at, kind, text);
