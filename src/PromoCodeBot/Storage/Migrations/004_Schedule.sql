CREATE TABLE schedule_settings (
    id INTEGER PRIMARY KEY CHECK (id = 1),
    jitter_seed BLOB NOT NULL CHECK (length(jitter_seed) = 32)
);
INSERT INTO schedule_settings (id, jitter_seed) VALUES (1, randomblob(32));
