-- Invented data for a help clip: a filed receipt (no file behind it) and a cash book line of the same amount that it does not belong to yet.
INSERT INTO cash_accounts (id, name, kind, opening_balance, opening_date, is_main_bank)
VALUES ('00000000-0000-4000-8000-0000000000a1', 'Handkassa', 'Cash', 100, date_trunc('year', current_date)::date, false);
INSERT INTO cash_entries (id, account_id, date, amount, category, counterparty, text, status, created_by, approval_round, review_pending)
VALUES ('00000000-0000-4000-8000-0000000000e1', '00000000-0000-4000-8000-0000000000a1', current_date - 3, -12.90, 'Material', 'Musterbaumarkt', 'Schrauben für das Vereinsheim', 'Approved', 'kassier', 0, false);
INSERT INTO receipts (id, sha256, original_file_name, content_type, size, storage_key, source, received_at, status, date, amount, supplier, category, filed_name, confirmed_by,
                      suggested_amount_by_ocr, suggested_date_by_ocr, suggested_supplier_by_ocr)
VALUES ('00000000-0000-4000-8000-0000000000b1', repeat('ab', 32), 'beleg.pdf', 'application/pdf', 1000, 'none', 'Upload', now() - interval '3 days', 'Confirmed', current_date - 3, 12.90, 'Musterbaumarkt', 'Material',
        'Musterbaumarkt 12,90', 'kassier', false, false, false);
