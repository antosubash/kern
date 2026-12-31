-- Shared benchmark seed for every Notes implementation (see ../SPEC.md §5).
-- Preconditions: schema migrated, the benchmark user registered through the app's own
-- POST /api/register (so its password hash uses the framework's algorithm), and no notes yet.
-- Result: 50 private notes for the benchmark user (ids 1..50 on a fresh database) followed by
-- 200 seed users × 25 public notes (ids 51..5050), interleaved by author.
\set ON_ERROR_STOP on

BEGIN;

DO $$
BEGIN
    IF NOT EXISTS (SELECT 1 FROM users WHERE email = 'bench@example.com') THEN
        RAISE EXCEPTION 'benchmark user bench@example.com must be registered before seeding';
    END IF;
    IF EXISTS (SELECT 1 FROM notes) THEN
        RAISE EXCEPTION 'notes table must be empty before seeding';
    END IF;
END $$;

INSERT INTO notes (user_id, title, body, visibility, created_at, updated_at)
SELECT u.id,
       'Bench note ' || g,
       repeat('Lorem ipsum dolor sit amet, consectetur adipiscing elit. ', 4),
       'private',
       now(),
       now()
FROM users u
CROSS JOIN generate_series(1, 50) AS g
WHERE u.email = 'bench@example.com'
ORDER BY g;

-- '!' is not a valid hash for any algorithm, so seed users can never log in.
INSERT INTO users (name, email, password, created_at, updated_at)
SELECT 'Seed User ' || g, 'seed' || g || '@example.com', '!', now(), now()
FROM generate_series(1, 200) AS g
ORDER BY g;

INSERT INTO notes (user_id, title, body, visibility, created_at, updated_at)
SELECT u.id,
       'Seed note ' || n || ' by ' || u.name,
       repeat('Sed ut perspiciatis unde omnis iste natus error sit voluptatem. ', 3),
       'public',
       now(),
       now()
FROM users u
CROSS JOIN generate_series(1, 25) AS n
WHERE u.email LIKE 'seed%@example.com'
ORDER BY n, u.id;

COMMIT;

VACUUM ANALYZE users;
VACUUM ANALYZE notes;
