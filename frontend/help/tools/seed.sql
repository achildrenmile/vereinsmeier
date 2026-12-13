-- Invented members for the help screenshots (run against a fresh test database, never against real data):
--   docker exec -i <postgres container> psql -U vereinsmeier -d vereinsmeier -v ON_ERROR_STOP=1 < frontend/help/tools/seed.sql
INSERT INTO members (id, number, first_name, last_name, email, type, status, fee_category, praesidium_function, applied_on, entry_date)
VALUES
  (gen_random_uuid(), 1, 'Paula',  'Präsidentin', 'paula@example.org',  'Ordinary', 'Active', 'single',  'Präsident',  '2020-01-01', '2020-01-01'),
  (gen_random_uuid(), 2, 'Karl',   'Kassier',     'karl@example.org',   'Ordinary', 'Active', 'single',  'Kassier',    '2020-01-01', '2020-01-01'),
  (gen_random_uuid(), 3, 'Anna',   'Beispiel',    'anna@example.org',   'Ordinary', 'Active', 'single',  NULL,         '2021-03-15', '2021-03-15'),
  (gen_random_uuid(), 4, 'Bernd',  'Muster',      'bernd@example.org',  'Ordinary', 'Active', 'single',  NULL,         '2022-05-02', '2022-05-02'),
  (gen_random_uuid(), 5, 'Clara',  'Probst',      'clara@example.org',  'Ordinary', 'Active', 'single',  NULL,         '2023-09-20', '2023-09-20');
