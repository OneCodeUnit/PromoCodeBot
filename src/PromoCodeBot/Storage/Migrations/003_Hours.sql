CREATE TABLE notification_hours (
    chat_id INTEGER PRIMARY KEY,
    local_hour INTEGER NOT NULL CHECK (local_hour BETWEEN 0 AND 23)
);
INSERT INTO notification_hours (chat_id, local_hour)
SELECT chat_id, ((local_time_ticks + 35999999999) / 36000000000) % 24 FROM notification_preferences;
DROP TABLE notification_preferences;

ALTER TABLE delivery_queue ADD COLUMN hourly INTEGER NOT NULL DEFAULT 0 CHECK (hourly IN (0, 1));
ALTER TABLE delivery_queue ADD COLUMN retry_after_utc INTEGER;
UPDATE delivery_queue
SET hourly = kind = 'new' AND subscription_id IN (
        SELECT s.id FROM subscriptions s JOIN notification_hours h ON h.chat_id = s.chat_id),
    retry_after_utc = CASE WHEN next_attempt_utc > available_utc THEN next_attempt_utc ELSE NULL END;
DROP INDEX delivery_due;
ALTER TABLE delivery_queue DROP COLUMN next_attempt_utc;

CREATE INDEX delivery_hourly_due ON delivery_queue (available_utc, id)
    WHERE state = 'pending' AND hourly = 1 AND retry_after_utc IS NULL;
CREATE INDEX delivery_immediate_due ON delivery_queue (COALESCE(retry_after_utc, available_utc), id)
    WHERE state = 'pending' AND (hourly = 0 OR retry_after_utc IS NOT NULL);
