-- Invented data for a help clip: a receipt of the same supplier that was filed a month ago (no file behind it) and its approved expense line,
-- so the app can suggest the category.
INSERT INTO cash_accounts (id, name, kind, opening_balance, opening_date, is_main_bank)
VALUES ('00000000-0000-4000-8000-0000000000a1', 'Handkassa', 'Cash', 100, date_trunc('year', current_date)::date, false);
INSERT INTO receipts (id, sha256, original_file_name, content_type, size, storage_key, source, received_at, status, date, amount, supplier, category, filed_name, confirmed_by,
                      suggested_amount_by_ocr, suggested_date_by_ocr, suggested_supplier_by_ocr)
VALUES ('00000000-0000-4000-8000-0000000000b0', repeat('cd', 32), 'frueher.pdf', 'application/pdf', 1000, 'none', 'Upload', now() - interval '30 days', 'Confirmed', current_date - 30, 8.40, 'Musterbaumarkt', 'Material',
        'Musterbaumarkt 8,40', 'kassier', false, false, false);
INSERT INTO cash_entries (id, account_id, date, amount, category, counterparty, text, receipt_id, status, created_by, approval_round, review_pending)
VALUES ('00000000-0000-4000-8000-0000000000e0', '00000000-0000-4000-8000-0000000000a1', current_date - 30, -8.40, 'Material', 'Musterbaumarkt', 'Klebeband', '00000000-0000-4000-8000-0000000000b0', 'Approved', 'kassier', 0, false);
