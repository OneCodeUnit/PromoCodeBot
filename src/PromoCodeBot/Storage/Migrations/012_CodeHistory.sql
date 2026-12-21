-- Для кода из старой подборки или архива сайта могут быть неизвестны награды.
ALTER TABLE promo_codes RENAME TO previous_codes;
CREATE TABLE promo_codes (
    pair_id TEXT NOT NULL REFERENCES pairs (id),
    code_key TEXT COLLATE NOCASE NOT NULL,
    code TEXT NOT NULL,
    region TEXT,
    rewards TEXT NOT NULL CHECK (declared_expired = 1 OR json_array_length(rewards) > 0),
    sections INTEGER NOT NULL CHECK (sections IN (1, 2, 3)),
    note TEXT,
    declared_expired INTEGER NOT NULL CHECK (declared_expired IN (0, 1)),
    expires_utc INTEGER,
    expires_offset_minutes INTEGER,
    appearance_batch_id INTEGER,
    position INTEGER NOT NULL CHECK (position >= 0),
    source_date_added TEXT,
    CHECK ((expires_utc IS NULL) = (expires_offset_minutes IS NULL)),
    PRIMARY KEY (pair_id, code_key),
    FOREIGN KEY (pair_id, appearance_batch_id) REFERENCES batches (pair_id, id)
);
INSERT INTO promo_codes SELECT * FROM previous_codes;
DROP TABLE previous_codes;

-- Старые версии удаляли строки при замене каталога. Восстанавливаем уцелевшие ключи.
INSERT INTO promo_codes (pair_id, code_key, code, rewards, sections, declared_expired, position)
SELECT b.pair_id, k.value, k.value, '[]', 1, 1, 0
FROM batches b, json_each(b.code_keys) k WHERE k.type = 'text'
ON CONFLICT (pair_id, code_key) DO NOTHING;

UPDATE promo_codes SET appearance_batch_id = NULL WHERE declared_expired = 1;
CREATE INDEX current_promo_codes ON promo_codes (pair_id, position) WHERE declared_expired = 0;
CREATE INDEX promo_code_batches ON promo_codes (pair_id, appearance_batch_id) WHERE appearance_batch_id IS NOT NULL;
