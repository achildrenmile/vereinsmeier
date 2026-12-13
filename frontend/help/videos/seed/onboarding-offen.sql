-- Invented data for a help clip: a member who was just admitted and still has the Telegram group on the checklist.
INSERT INTO onboarding_items (id, member_id, kind, created_at) SELECT gen_random_uuid(), id, 'TelegramGroup', now() FROM members WHERE number = 3;
