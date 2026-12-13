-- Invented data for a help clip, on top of ../../tools/seed.sql (the five members). Never run it against real data.
-- Times are relative to now, so that "the meeting has started" is true whenever the clip is rendered.

-- A Präsidium meeting that has started and whose members were invited, so that attendance and resolutions can be recorded (UC-G-01).
INSERT INTO meetings (id, body, starts_at, location, agenda, invitation_sent_at, invited_count, invited_member_ids, present_member_ids)
VALUES (gen_random_uuid(), 'Praesidium', now() - interval '2 hours', 'Vereinsheim', ARRAY['Begrüßung', 'Anschaffung eines Messgeräts', 'Allfälliges'],
  now() - interval '10 days', 2, (SELECT array_agg(id) FROM members WHERE praesidium_function IS NOT NULL), '{}');
