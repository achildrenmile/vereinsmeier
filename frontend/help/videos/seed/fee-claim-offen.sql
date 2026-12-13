-- Invented data for a help clip, on top of ../../tools/seed.sql (the five members): one open membership fee of Anna Beispiel, already notified by e-mail.
INSERT INTO fee_claims (id, member_id, year, category, amount, paid_amount, due_date, reference, status, dunning_level, notified_on, notified_by_letter)
SELECT gen_random_uuid(), id, 2027, 'single', 30, 0, current_date + 30, 'MV-2027-0003', 'Open', 0, current_date, false FROM members WHERE number = 3;
