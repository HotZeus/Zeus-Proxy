CREATE TABLE IF NOT EXISTS codes (
  code TEXT PRIMARY KEY,
  note TEXT NOT NULL DEFAULT '',
  created_at TEXT NOT NULL,
  username TEXT UNIQUE COLLATE NOCASE,
  machine TEXT NOT NULL DEFAULT '',
  activated_at TEXT NOT NULL DEFAULT '',
  last_login_at TEXT NOT NULL DEFAULT '',
  revoked INTEGER NOT NULL DEFAULT 0
);

-- Vends seen by Zeus users (the /find network): one row per vending machine, replaced whenever a user
-- enters that world again. Only world, place, item and price are kept; `by` (who reported it) is never
-- returned by the API.
CREATE TABLE IF NOT EXISTS vends (
  world TEXT NOT NULL,
  x INTEGER NOT NULL,
  y INTEGER NOT NULL,
  item INTEGER NOT NULL,
  price INTEGER NOT NULL,
  seen INTEGER NOT NULL,
  by TEXT NOT NULL DEFAULT '',
  PRIMARY KEY (world, x, y)
);
CREATE INDEX IF NOT EXISTS vends_item ON vends (item, seen);
