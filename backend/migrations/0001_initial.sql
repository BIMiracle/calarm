CREATE TABLE users (
    id TEXT PRIMARY KEY, username TEXT NOT NULL UNIQUE,
    password_hash TEXT NOT NULL, is_admin INTEGER NOT NULL DEFAULT 0,
    created_at INTEGER NOT NULL
);
CREATE TABLE invites (
    hash TEXT PRIMARY KEY, label TEXT NOT NULL, is_admin INTEGER NOT NULL DEFAULT 0,
    expires_at INTEGER NOT NULL, used_at INTEGER
);
CREATE TABLE devices (
    id TEXT PRIMARY KEY, user_id TEXT NOT NULL REFERENCES users(id),
    name TEXT NOT NULL, last_seen INTEGER NOT NULL, revoked_at INTEGER,
    UNIQUE(id,user_id)
);
CREATE TABLE sessions (
    access_hash TEXT PRIMARY KEY, refresh_hash TEXT NOT NULL UNIQUE,
    user_id TEXT NOT NULL REFERENCES users(id), device_id TEXT NOT NULL REFERENCES devices(id),
    expires_at INTEGER NOT NULL, refresh_expires_at INTEGER NOT NULL
);
CREATE INDEX sessions_device ON sessions(device_id);
CREATE TABLE reminders (
    id TEXT PRIMARY KEY, user_id TEXT NOT NULL REFERENCES users(id),
    payload TEXT NOT NULL, version INTEGER NOT NULL, deleted_at INTEGER
);
CREATE INDEX reminders_user ON reminders(user_id);
CREATE TABLE changes (
    cursor INTEGER PRIMARY KEY AUTOINCREMENT, user_id TEXT NOT NULL REFERENCES users(id),
    entity_type TEXT NOT NULL, entity_id TEXT NOT NULL, payload TEXT NOT NULL,
    created_at INTEGER NOT NULL
);
CREATE INDEX changes_user_cursor ON changes(user_id,cursor);
CREATE TABLE mutations (
    user_id TEXT NOT NULL REFERENCES users(id), id TEXT NOT NULL,
    request_hash TEXT NOT NULL, response TEXT NOT NULL, created_at INTEGER NOT NULL,
    PRIMARY KEY(user_id,id)
);
CREATE TABLE holiday_snapshots (
    year INTEGER PRIMARY KEY, payload TEXT NOT NULL, updated_at INTEGER NOT NULL
);
CREATE TABLE calendar_months (
    month TEXT PRIMARY KEY, payload TEXT NOT NULL, updated_at INTEGER NOT NULL
);
CREATE TABLE occurrences (
    id TEXT PRIMARY KEY, user_id TEXT NOT NULL REFERENCES users(id),
    reminder_id TEXT NOT NULL REFERENCES reminders(id), rule_version INTEGER NOT NULL,
    local_date TEXT NOT NULL, due_at INTEGER NOT NULL, deadline INTEGER NOT NULL,
    mode TEXT NOT NULL, state TEXT NOT NULL DEFAULT 'waiting',
    title TEXT NOT NULL, routing TEXT NOT NULL
);
CREATE INDEX occurrences_due ON occurrences(state,due_at,deadline);
CREATE TABLE deliveries (
    id TEXT PRIMARY KEY, occurrence_id TEXT NOT NULL REFERENCES occurrences(id),
    user_id TEXT NOT NULL REFERENCES users(id), device_id TEXT NOT NULL REFERENCES devices(id),
    due_at INTEGER NOT NULL, expires_at INTEGER NOT NULL, sequence INTEGER NOT NULL,
    state TEXT NOT NULL DEFAULT 'pending', kind TEXT NOT NULL,
    UNIQUE(occurrence_id,device_id,sequence)
);
CREATE INDEX deliveries_device ON deliveries(device_id,state,expires_at);
