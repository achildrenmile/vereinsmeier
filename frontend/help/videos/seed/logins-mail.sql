-- Invented data for a help clip: the e-mail addresses of the Präsident and the Kassier member equal those of the two test logins,
-- so that a request to link a login finds the member.
UPDATE members SET email = 'praesident@example.org' WHERE number = 1;
UPDATE members SET email = 'kassier@example.org' WHERE number = 2;
