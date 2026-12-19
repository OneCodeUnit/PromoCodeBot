CREATE TABLE delivery_chat_state (
    chat_id INTEGER PRIMARY KEY,
    blocked INTEGER NOT NULL DEFAULT 0 CHECK (blocked IN (0, 1)),
    next_send_utc INTEGER NOT NULL
);

CREATE TABLE delivery_plans (
    id INTEGER PRIMARY KEY AUTOINCREMENT,
    subscription_id INTEGER NOT NULL REFERENCES subscriptions (id) ON DELETE CASCADE,
    payload TEXT NOT NULL CHECK (json_valid(payload)),
    next_part INTEGER NOT NULL DEFAULT 0 CHECK (next_part >= 0),
    failures INTEGER NOT NULL DEFAULT 0 CHECK (failures >= 0),
    next_attempt_utc INTEGER NOT NULL
);
CREATE INDEX delivery_plan_due ON delivery_plans (next_attempt_utc, id);
CREATE INDEX delivery_plan_subscription ON delivery_plans (subscription_id);

CREATE TABLE delivery_plan_jobs (
    job_id INTEGER PRIMARY KEY REFERENCES delivery_queue (id) ON DELETE CASCADE,
    plan_id INTEGER NOT NULL REFERENCES delivery_plans (id) ON DELETE CASCADE
);
CREATE INDEX delivery_jobs_by_plan ON delivery_plan_jobs (plan_id);
