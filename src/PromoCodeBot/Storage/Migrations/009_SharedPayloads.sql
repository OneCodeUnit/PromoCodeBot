CREATE TABLE delivery_payloads (
    id INTEGER PRIMARY KEY,
    body TEXT NOT NULL UNIQUE CHECK (json_valid(body))
);
INSERT OR IGNORE INTO delivery_payloads(body) SELECT payload FROM delivery_plans;
ALTER TABLE delivery_plans ADD COLUMN payload_id INTEGER REFERENCES delivery_payloads(id);
UPDATE delivery_plans SET payload_id = (SELECT id FROM delivery_payloads WHERE body = delivery_plans.payload);
ALTER TABLE delivery_plans DROP COLUMN payload;
CREATE INDEX delivery_payload_refs ON delivery_plans(payload_id);
CREATE TRIGGER release_delivery_payload AFTER DELETE ON delivery_plans BEGIN
    DELETE FROM delivery_payloads WHERE id = OLD.payload_id
        AND NOT EXISTS (SELECT 1 FROM delivery_plans WHERE payload_id = OLD.payload_id);
END;
