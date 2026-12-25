-- Invented data that fills the pages for the help screenshots and the recorded answers of the layout test, on top of seed.sql.
-- Only for a fresh local test database (screenshots.mjs --seed); never run it against real data. Dates are relative to today.
UPDATE members SET email = 'praesident@example.org', call_sign = 'OE0XXX', phone = '+43 660 0000000', birth_date = '1980-02-01', street = 'Beispielgasse 1', postal_code = '1010', city = 'Musterstadt' WHERE number = 1;
UPDATE members SET email = 'kassier@example.org' WHERE number = 2;

INSERT INTO membership_applications (id, first_name, last_name, email, phone, street, postal_code, city, birth_date, member_type, fee_category, status, submitted_at, confirmed_at, paper, membership_fee, course_fee)
VALUES ('00000000-0000-4000-8000-000000000101', 'Dora', 'Probe', 'dora@example.org', '+43 660 0000000', 'Beispielgasse 2', '1010', 'Musterstadt', '1990-04-12', 'Ordinary', 'single', 'Applied', now() - interval '3 days', now() - interval '3 days', false, 30, 0),
       ('00000000-0000-4000-8000-000000000102', 'Emil', 'Test', 'emil@example.org', '+43 660 0000000', 'Beispielgasse 3', '1010', 'Musterstadt', '1975-11-30', 'Supporting', 'single', 'Unconfirmed', now() - interval '1 day', NULL, false, 30, 0);
INSERT INTO onboarding_items (id, member_id, kind, created_at) SELECT gen_random_uuid(), id, k, now() - interval '2 days' FROM members, unnest(ARRAY['TelegramGroup', 'CourseTelegram']) k WHERE number = 5;

INSERT INTO fee_claims (id, member_id, year, category, amount, paid_amount, due_date, reference, status, dunning_level, notified_on, notified_by_letter)
SELECT gen_random_uuid(), id, extract(year FROM current_date + interval '3 months')::int, 'single', 30, CASE WHEN number < 3 THEN 30 ELSE 0 END, current_date + 20, 'MV-' || extract(year FROM current_date + interval '3 months')::int || '-000' || number,
  CASE WHEN number < 3 THEN 'Paid' ELSE 'Open' END, 0, current_date - 10, false FROM members;

INSERT INTO cash_accounts (id, name, kind, opening_balance, opening_date, is_main_bank)
VALUES ('00000000-0000-4000-8000-0000000000a1', 'Handkassa', 'Cash', 100, date_trunc('year', current_date)::date, false),
       ('00000000-0000-4000-8000-0000000000a2', 'Vereinskonto', 'Bank', 2500, date_trunc('year', current_date)::date, true);
INSERT INTO receipts (id, sha256, original_file_name, content_type, size, storage_key, source, received_at, status, date, amount, supplier, category, filed_name, confirmed_by, suggested_amount_by_ocr, suggested_date_by_ocr, suggested_supplier_by_ocr, suggested_amount, suggested_date, suggested_supplier)
VALUES ('00000000-0000-4000-8000-0000000000b0', repeat('cd', 32), 'rechnung-klebeband.pdf', 'application/pdf', 1000, 'none', 'Upload', now() - interval '30 days', 'Confirmed', current_date - 30, 8.40, 'Musterbaumarkt', 'Material', 'Musterbaumarkt 8,40', 'kassier', false, false, false, NULL, NULL, NULL),
       ('00000000-0000-4000-8000-0000000000b1', repeat('ab', 32), 'rechnung-schrauben.pdf', 'application/pdf', 1000, 'none', 'Upload', now() - interval '3 days', 'Pending', NULL, NULL, NULL, NULL, NULL, NULL, false, false, false, 12.90, current_date - 3, 'Musterbaumarkt');
INSERT INTO cash_entries (id, account_id, date, amount, category, counterparty, text, receipt_id, status, created_by, approval_round, review_pending)
VALUES ('00000000-0000-4000-8000-0000000000e0', '00000000-0000-4000-8000-0000000000a1', current_date - 30, -8.40, 'Material', 'Musterbaumarkt', 'Klebeband', '00000000-0000-4000-8000-0000000000b0', 'Approved', 'kassier', 0, false),
       ('00000000-0000-4000-8000-0000000000e1', '00000000-0000-4000-8000-0000000000a1', current_date - 3, -12.90, 'Material', 'Musterbaumarkt', 'Schrauben für das Vereinsheim', NULL, 'Approved', 'kassier', 0, false),
       ('00000000-0000-4000-8000-0000000000e2', '00000000-0000-4000-8000-0000000000a2', current_date - 12, 60, 'Mitgliedsbeiträge', 'Paula Präsidentin', 'Beiträge', NULL, 'Approved', 'kassier', 0, false);
INSERT INTO audit_findings (id, cash_entry_id, created_at, created_by, status, text, year)
VALUES (gen_random_uuid(), '00000000-0000-4000-8000-0000000000e1', now() - interval '1 day', 'pruefer', 'Open', 'Bitte den Beleg zu den Schrauben nachreichen.', extract(year FROM current_date)::int - 1);

INSERT INTO meetings (id, body, starts_at, location, agenda, invitation_sent_at, invited_count, invited_member_ids, present_member_ids)
VALUES ('00000000-0000-4000-8000-000000000201', 'Praesidium', date_trunc('day', now()) + interval '14 days 18 hours', 'Vereinsheim', ARRAY['Begrüßung', 'Anschaffung eines Messgeräts', 'Allfälliges'], now() - interval '1 day', 2, (SELECT array_agg(id) FROM members WHERE praesidium_function IS NOT NULL), '{}');
INSERT INTO resolutions (id, body, number, date, kind, title, text, yes, no, abstain, outcome, casting_vote_used, historic, requires_all_praesidium, entered_at, entered_by)
VALUES (gen_random_uuid(), 'Praesidium', 1, current_date - 20, 'Ordinary', 'Anschaffung eines Beamers', 'Der Verein kauft einen Beamer um höchstens 400 Euro.', 3, 0, 0, 'Adopted', false, false, false, now() - interval '20 days', 'praesident');

INSERT INTO office_terms (id, member_id, function, appointment, appointed_on, starts_on, planned_end, recorded_at, recorded_by, recorded_later, ended_when_recorded)
SELECT gen_random_uuid(), id, praesidium_function, 'Elected', current_date - 700, current_date - 700, current_date + 1100, now(), 'praesident', true, false FROM members WHERE praesidium_function IS NOT NULL;
INSERT INTO auditor_terms (id, name, email, appointment, appointed_on, recorded_later, starts_on, planned_end, first_fiscal_year, last_fiscal_year, recorded_at, recorded_by, role_granted_at, role_granted_by)
VALUES (gen_random_uuid(), 'Rita Prüfer', 'pruefer@example.org', 'Elected', current_date - 200, true, current_date - 200, current_date + 530, extract(year FROM current_date)::int - 1, extract(year FROM current_date)::int, now(), 'praesident', now(), 'praesident');

INSERT INTO inventory_items (id, number, name, category, location, condition, value, purchase_date, next_check_due)
VALUES ('00000000-0000-4000-8000-000000000301', 1, 'Beispiel-Beamer', 'Technik', 'Vereinsheim', 'Good', 380, current_date - 300, current_date + 40),
       ('00000000-0000-4000-8000-000000000302', 2, 'Messgerät', 'Werkstatt', 'Vereinsheim, Schrank 2', 'Worn', 120, current_date - 900, NULL);
INSERT INTO loans (id, item_id, member_id, lent_on, due_on) SELECT gen_random_uuid(), '00000000-0000-4000-8000-000000000301', id, current_date - 5, current_date + 9 FROM members WHERE number = 3;

INSERT INTO tasks (id, title, created_on, assigned_on, due_on, status, responsible_id, as_praesidium, revision)
SELECT gen_random_uuid(), t.title, current_date - 5, current_date - 5, current_date + t.days, 'Open', m.id, false, 0
FROM (VALUES ('Saal für die Generalversammlung reservieren', 10, 1), ('Kassabuch für die Prüfung vorbereiten', 25, 1)) AS t(title, days, number) JOIN members m ON m.number = t.number;

INSERT INTO entrusted_entries (id, kind, name, kept_at, holder_ids, deputy_id, important, updated_at, updated_by)
SELECT gen_random_uuid(), k.kind, k.name, k.kept_at, ARRAY[(SELECT id FROM members WHERE number = 1)], m.id, k.important, now(), 'praesident'
FROM (VALUES ('Domain', 'Domain des Vereins', 'Passwortverwaltung des Präsidiums', true), ('Key', 'Schlüssel zum Vereinsheim', 'Schlüsselkasten', false)) AS k(kind, name, kept_at, important) JOIN members m ON m.number = 2;

INSERT INTO archive_batches (id, name, created_at, created_by) VALUES (gen_random_uuid(), 'Ordner Protokolle 2019 bis 2022', now() - interval '2 days', 'praesident');
