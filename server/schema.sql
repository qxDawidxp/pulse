-- Anonymous, opt-in game performance reports from Pulse.
-- No names, emails or IP addresses are stored. install_id is a random number made by the app
-- so one PC's reports can be counted once per game per day (and deleted on request).
CREATE TABLE IF NOT EXISTS reports (
  id          INTEGER PRIMARY KEY AUTOINCREMENT,
  install_id  TEXT    NOT NULL,
  day         TEXT    NOT NULL,          -- YYYY-MM-DD, no time of day
  os          TEXT,
  cpu         TEXT,
  gpu         TEXT,
  ram_gb      INTEGER,
  vram_gb     INTEGER,
  game        TEXT    NOT NULL,          -- executable name, e.g. RobloxPlayerBeta.exe
  game_name   TEXT,
  minutes     INTEGER,
  cpu_avg     REAL,
  gpu_avg     REAL,
  ram_peak    REAL,
  swap_avg    REAL,
  ping_avg    REAL,
  verdict     TEXT,                      -- smooth | cpu | gpu | ram | thermal | network
  app_version TEXT,
  UNIQUE (install_id, day, game)
);
CREATE INDEX IF NOT EXISTS idx_game_gpu ON reports (game, gpu);
CREATE INDEX IF NOT EXISTS idx_game_ram ON reports (game, ram_gb);
CREATE INDEX IF NOT EXISTS idx_install ON reports (install_id);

-- Feedback and ideas sent with the Feedback button. contact is optional and only there if the person typed it.
CREATE TABLE IF NOT EXISTS feedback (
  id          INTEGER PRIMARY KEY AUTOINCREMENT,
  day         TEXT    NOT NULL,          -- YYYY-MM-DD
  kind        TEXT    NOT NULL,          -- idea | bug | other
  text        TEXT    NOT NULL,
  contact     TEXT,
  os          TEXT,
  app_version TEXT,
  install_id  TEXT
);
CREATE INDEX IF NOT EXISTS idx_feedback_day ON feedback (day);
