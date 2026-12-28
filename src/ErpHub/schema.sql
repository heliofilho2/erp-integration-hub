CREATE TABLE IF NOT EXISTS orders (
    id            uuid PRIMARY KEY,
    store         text NOT NULL,
    external_id   text NOT NULL,
    payload       jsonb NOT NULL,
    status        text NOT NULL DEFAULT 'pending' CHECK (status IN ('pending', 'delivered', 'dead')),
    erp_doc_entry integer,
    received_at   timestamptz NOT NULL DEFAULT now(),
    -- This constraint, not the code, is what makes a repeated webhook harmless.
    UNIQUE (store, external_id)
);
CREATE INDEX IF NOT EXISTS orders_by_status ON orders (status, received_at);

CREATE TABLE IF NOT EXISTS outbox (
    id       bigint GENERATED ALWAYS AS IDENTITY PRIMARY KEY,
    order_id uuid NOT NULL REFERENCES orders (id)
);

CREATE TABLE IF NOT EXISTS order_events (
    id       bigint GENERATED ALWAYS AS IDENTITY PRIMARY KEY,
    order_id uuid NOT NULL REFERENCES orders (id),
    at       timestamptz NOT NULL DEFAULT clock_timestamp(),
    kind     text NOT NULL,
    detail   text
);
CREATE INDEX IF NOT EXISTS order_events_by_order ON order_events (order_id, id);
