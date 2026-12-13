-- Invented data for a help clip: an external auditor (the e-mail address of the test login) with a term for the fiscal years 2025 and 2026.
INSERT INTO auditor_terms (id, name, email, appointment, appointed_on, recorded_later, starts_on, planned_end, first_fiscal_year, last_fiscal_year, recorded_at, recorded_by, role_granted_at, role_granted_by)
VALUES (gen_random_uuid(), 'Rita Prüfer', 'pruefer@example.org', 'Elected', date '2025-05-10', true, date '2025-05-10', date '2027-05-10', 2025, 2026, now(), 'praesident', now(), 'praesident');
INSERT INTO cash_accounts (id, name, kind, opening_balance, opening_date, is_main_bank) VALUES ('00000000-0000-4000-8000-0000000000a1', 'Handkassa', 'Cash', 100, date '2025-01-01', false);
INSERT INTO cash_entries (id, account_id, date, amount, category, counterparty, text, status, created_by, approval_round, review_pending)
VALUES (gen_random_uuid(), '00000000-0000-4000-8000-0000000000a1', date '2025-03-03', -12.90, 'Material', 'Musterbaumarkt', 'Schrauben für das Vereinsheim', 'Approved', 'kassier', 0, false);
