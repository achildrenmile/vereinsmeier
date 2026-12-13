-- Invented data for a help clip, on top of ../../tools/seed.sql (the five members). Never run it against real data.

-- An application that waits for the decision (UC-M-01): "zu entscheiden".
INSERT INTO membership_applications (id, first_name, last_name, email, phone, street, postal_code, city, birth_date, member_type, fee_category,
  status, submitted_at, confirmed_at, paper, membership_fee, course_fee)
VALUES (gen_random_uuid(), 'Dora', 'Probe', 'dora@example.org', '+43 660 0000000', 'Beispielgasse 1', '9020', 'Klagenfurt', '1990-04-12', 'Ordinary', 'single',
  'Applied', now() - interval '3 days', now() - interval '3 days', false, 0, 0);
