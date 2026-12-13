-- Empties the test database of the clips (every table except the migration history). Only for the local test instance
-- with invented data; run by `render-clips.mjs --reset`, see frontend/help/videos/README or the ADR 0018.
DO $$
DECLARE tables text;
BEGIN
  SELECT string_agg(format('%I', tablename), ', ') INTO tables FROM pg_tables WHERE schemaname = 'public' AND tablename <> '__EFMigrationsHistory';
  EXECUTE 'TRUNCATE ' || tables || ' RESTART IDENTITY CASCADE';
END $$;
