-- Invented data for a help clip: a hand cash account of the club.
INSERT INTO cash_accounts (id, name, kind, opening_balance, opening_date, is_main_bank)
VALUES ('00000000-0000-4000-8000-0000000000a1', 'Handkassa', 'Cash', 100, date_trunc('year', current_date)::date, false);
