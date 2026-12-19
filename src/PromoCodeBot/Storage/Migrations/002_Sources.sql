ALTER TABLE pairs ADD COLUMN source_id TEXT NOT NULL DEFAULT 'game8';
CREATE UNIQUE INDEX pair_source ON pairs (id, source_id);

CREATE TABLE notification_preferences (
    chat_id INTEGER PRIMARY KEY,
    local_time_ticks INTEGER NOT NULL CHECK (local_time_ticks BETWEEN 0 AND 863999999999)
);

ALTER TABLE delivery_queue ADD COLUMN available_utc INTEGER NOT NULL DEFAULT 0;
UPDATE delivery_queue SET available_utc = next_attempt_utc;
CREATE TABLE IF NOT EXISTS codes_game8 (
    pair_id TEXT NOT NULL,
    source_id TEXT NOT NULL DEFAULT 'game8' CHECK (source_id = 'game8'),
    code_key TEXT COLLATE NOCASE NOT NULL,
    code TEXT NOT NULL,
    region TEXT,
    rewards TEXT NOT NULL CHECK (json_array_length(rewards) > 0),
    sections INTEGER NOT NULL CHECK (sections IN (1, 2, 3)),
    note TEXT,
    declared_expired INTEGER NOT NULL CHECK (declared_expired IN (0, 1)),
    expires_utc INTEGER,
    expires_offset_minutes INTEGER,
    appearance_batch_id INTEGER,
    position INTEGER NOT NULL CHECK (position >= 0),
    CHECK ((expires_utc IS NULL) = (expires_offset_minutes IS NULL)),
    PRIMARY KEY (pair_id, code_key),
    FOREIGN KEY (pair_id, source_id) REFERENCES pairs (id, source_id),
    FOREIGN KEY (pair_id, appearance_batch_id) REFERENCES batches (pair_id, id)
);

INSERT INTO codes_game8 (pair_id, code_key, code, region, rewards, sections, note, declared_expired,
                         expires_utc, expires_offset_minutes, appearance_batch_id, position)
SELECT pair_id, code_key, code, region, rewards, sections, note, declared_expired,
       expires_utc, expires_offset_minutes, appearance_batch_id, position
FROM current_codes;
DROP TABLE current_codes;
