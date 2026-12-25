PRAGMA defer_foreign_keys = ON;
CREATE TEMP TABLE game_map(old_id TEXT PRIMARY KEY, game_id TEXT UNIQUE);
INSERT INTO game_map VALUES
    ('zzz-game8','zzz'), ('petit-planet-game8','petit-planet'),
    ('genshin-impact-game8','genshin-impact'), ('honkai-star-rail-game8','honkai-star-rail');

ALTER TABLE pairs RENAME TO games;
ALTER TABLE games DROP COLUMN source_id;
UPDATE games SET id = (SELECT game_id FROM game_map WHERE old_id = games.id)
WHERE id IN (SELECT old_id FROM game_map);
ALTER TABLE promo_codes RENAME COLUMN pair_id TO game_id;
UPDATE promo_codes SET game_id = (SELECT game_id FROM game_map WHERE old_id = promo_codes.game_id)
WHERE game_id IN (SELECT old_id FROM game_map);
ALTER TABLE subscriptions RENAME COLUMN pair_id TO game_id;
UPDATE subscriptions SET game_id = (SELECT game_id FROM game_map WHERE old_id = subscriptions.game_id)
WHERE game_id IN (SELECT old_id FROM game_map);
ALTER TABLE batches RENAME COLUMN pair_id TO game_id;
UPDATE batches SET game_id = (SELECT game_id FROM game_map WHERE old_id = batches.game_id)
WHERE game_id IN (SELECT old_id FROM game_map);
ALTER TABLE checks RENAME COLUMN pair_id TO game_id;
UPDATE checks SET game_id = (SELECT game_id FROM game_map WHERE old_id = checks.game_id)
WHERE game_id IN (SELECT old_id FROM game_map);
ALTER TABLE delivery_queue RENAME COLUMN pair_id TO game_id;
UPDATE delivery_queue SET game_id = (SELECT game_id FROM game_map WHERE old_id = delivery_queue.game_id)
WHERE game_id IN (SELECT old_id FROM game_map);
DROP TABLE game_map;

ALTER TABLE promo_codes ADD COLUMN sources TEXT NOT NULL DEFAULT '[]' CHECK(json_type(sources) = 'array');
UPDATE promo_codes SET sources = CASE note WHEN 'Источник: Prydwen' THEN '["prydwen"]' ELSE '["petithub"]' END,
    note = NULL WHERE note IN ('Источник: Prydwen', 'Источник: PetitHub');
UPDATE promo_codes SET sources = '["game8"]' WHERE source_date_added IS NOT NULL AND sources = '[]';

CREATE TABLE source_checks (
    game_id TEXT NOT NULL REFERENCES games(id),
    source_id TEXT NOT NULL,
    retry_after_utc INTEGER,
    next_attempt_utc INTEGER,
    PRIMARY KEY(game_id, source_id)
);
INSERT INTO source_checks
SELECT game_id, 'game8', retry_after_utc, NULL FROM checks c
WHERE retry_after_utc IS NOT NULL AND cycle_date = (SELECT MAX(cycle_date) FROM checks WHERE game_id = c.game_id);
INSERT INTO source_checks
SELECT game_id, CASE game_id WHEN 'petit-planet' THEN 'petithub' ELSE 'prydwen' END, fallback_retry_after_utc, NULL
FROM checks c WHERE fallback_retry_after_utc IS NOT NULL AND cycle_date = (SELECT MAX(cycle_date) FROM checks WHERE game_id = c.game_id);

UPDATE checks SET next_attempt_utc = finished_utc
WHERE result = 'retry' AND retry_after_utc = next_attempt_utc;
ALTER TABLE checks DROP COLUMN retry_after_utc;
ALTER TABLE checks DROP COLUMN fallback_retry_after_utc;
ALTER TABLE subscriptions DROP COLUMN format;
