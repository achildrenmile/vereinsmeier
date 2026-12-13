# ADR 0018: Help clips (videos with subtitles)

Status: accepted (2026-12-13). Requirements: UC-H-02 (builds on UC-H-01, ADR in README "In-app help"). Scope now: the machinery and three clips as proof; the other clips exist as drafts and are rendered later.

## Context

UC-H-02 wants one short clip (one to two minutes) per task, produced from a script in the repository, with German subtitles, shown by the app itself without a third-party player. When a page changes, only its clip is replaced. The repository is public and MIT: nothing in it or in the image may have a licence that does not fit, and large binary files do not belong into git.

## Decision

### A script is data, and the subtitle is the step

One file per clip, `frontend/help/videos/<id>.clip.json`: title, the help article it belongs to, the playlist position, the user of the development realm, the start route, files whose change makes the clip stale (`sources`), and the steps. Every step has the German subtitle `say` and optionally one action: `goto`, `click`, `show` (point without clicking), `fill`, `select`, `check`, `upload`. A target is named like a person names it: role and visible name (`{ "role": "button", "name": "Bestätigen und ablegen" }`), a field by its label. There is no selector in CSS or XPath and no code in a script. The subtitle file is generated from the same steps, and the length of a step follows from its text (14 characters a second plus a second, at least 3 s, plus `hold`), so subtitle, action and timeline cannot drift apart. Checks of `npm run check:help`: the script is valid, its `article` is an existing article, sources and uploaded files exist, ids and playlist positions are unique, a clip that is meant to be rendered is 20 to 150 s long (one task). A clip with `"status": "draft"` is checked for its form but not for its length and is not rendered unless asked.

The page `/videos` has an article like every page (`help/videos.md`), so the existing check covers it.

### The renderer

`frontend/help/tools/render-clips.mjs` (Node, no dependencies; reuses the small Chrome DevTools driver of the screenshot tool). It signs in as the user of the script, before the recording starts (the login is never in a clip), opens the start route, and for each step performs the action, draws a dot for the pointer and a frame around the target, and takes pictures of the moments (pointer on the way, click, settled). The video is composed from these pictures with the durations of the steps; it is not a recording in real time. So the result does not depend on how fast the machine is, the same inputs give nearly the same pictures, and ffmpeg runs once, single-threaded, with fixed settings, so the same pictures give the same bytes. Safety: it refuses any address that is not localhost, it needs invented data (`help/tools/seed.sql` for the members, `help/videos/seed/*.sql` per clip, named in the script; `help/videos/reset.sql` empties the test database; the command given with `--reset` runs before each clip with `CLIP_SEEDS` set to that clip's seed files), it waits while the load is high (`--max-load`), and it deletes its work files.

### When a clip is rendered again

`hash = sha256(script, renderer version, encoder settings, content of every input)`, shortened to 32 characters. Inputs: the uploaded files, the `sources` (the files of the pages the clip shows, so a changed page makes exactly the clips that name it stale), the clip's own seed files, and the common ones (empty database, members). The hash is stored in the description of the rendered clip. `render-clips.mjs` renders only clips whose stored hash differs or whose files are missing and does not touch the other files (`--list` and `--check` show the state; `--only id` and `--force` override). `RENDERER_VERSION` in `src/help/clip.ts` is raised by hand when the renderer changes what it draws. A clip is replaced by three renames (video, subtitles, description last), and the description is what the app lists. When a page changes and no script names its file, the person who changes the page adds the file to the `sources` of the clip, or renders with `--only`.

### Container and codec

H.264 (High profile, yuv420p, constant quality, 10 frames a second, no audio track) in an MP4 container with the index at the start (`faststart`); subtitles as a separate WebVTT file, shown by the player (`<track>`), not burned into the picture.

- Plays in Safari on iPhone and macOS, Chrome and Firefox, on every desktop and phone, with hardware decoding. VP9 in WebM or AV1 do not play everywhere on iPhones (older devices have no hardware decoder; WebM support came late), and a help clip that does not start is worse than a larger file.
- Licences: the repository and the image contain no codec software. The browser of the user decodes. H.264 is patent-encumbered like every mainstream codec, but the pools license the makers of encoders and decoders, and internet video that is free for the viewer has been free of royalties; the browsers that play it carry their own licences. A club that wants no exposure at all can encode AV1 instead (one place: the arguments in `render-clips.mjs` and `ENCODING` in `clip.ts`), at the price of the iPhone problem above.
- ffmpeg with libx264 (GPL) and Chromium (BSD-style) are tools of the person who renders. They are not part of the repository, not linked, not in the image and not a dependency of the build or the CI. The video files made with them are not covered by the licence of the encoder; they show invented content of this project (MIT).
- Size: pictures that hardly move encode to a few hundred kilobytes a minute (see the pull request for measured values). Text stays readable at 1280 x 720.
- Subtitles in the file, no audio: nothing to translate, deaf and hard of hearing users and people without sound at a meeting get everything. Narration is a possible later step (a recorded or synthesised track from the same `say` texts; the container and the timeline already allow it) and is not part of this decision.

### Where the files live

Not in git and not in the image by default. The renderer writes `<id>.mp4`, `<id>.vtt` and `<id>.json` into a directory. The API reads the directory named by `Help__VideosPath` (read-only is enough). Without the setting, or with a missing directory, the list is empty and the web app shows no menu entry "Videos", no player in an article and, on the page `/videos`, a sentence that no videos are set up. Options for the operator, all without a change of the code: render on a machine with a browser and ffmpeg and mount the directory (like the branding directory); or take a rendered set from a release (the maintainers can attach a `help-clips-<version>.tar` to a release; the CI does not render, because rendering needs the whole stack and a browser); or bake the directory into a derived image (`COPY help-clips /help-clips`, `Help__VideosPath=/help-clips`). A clip is listed only if all three files exist and the description is valid, so a half-written set never shows an empty player.

### Served by the app

`GET /api/help/videos` (list: id, title, article, playlist, order, duration, size, hash), `GET /api/help/videos/{id}/video` and `/captions`. All three need a signed-in account (like the help), any role; which clip is shown to whom follows the article it belongs to (the web app hides clips of articles a login cannot read; the clips are not secret, they show invented data). The id is checked against `^[a-z0-9][a-z0-9-]{0,59}$` before any path is built. Range requests are supported (`206`, `416`), content types are `video/mp4` and `text/vtt; charset=utf-8`, `nosniff` stays. Caching: `Cache-Control: private, no-cache` and an ETag made of the hash, so the browser keeps the file but asks every time, gets `304` while it is unchanged and the new clip at once after a new rendering; `private` keeps a proxy from storing it for others. Every other answer of the API still carries `no-store`.

A `video` element cannot send the access token. Instead of putting a token into the address (it would end up in logs and in the history), the web app fetches video and subtitles with the token, like every protected file (receipts, PDFs), and plays them from memory (object URLs, `media-src 'self' blob:` in the CSP of the web server; no other source, no third party). A clip is a few megabytes, so waiting for the file is short; the API still answers ranges for tools and resumed downloads. The CSP of the API (`default-src 'none'`) is unchanged.

### The player and the pages

Native controls (keyboard, full screen, speed, captions menu), subtitles switched on, no autoplay, `playsInline` for iPhone, `preload="metadata"`, 16:9 at the full width of the column (usable at 360 px). Below it the text of the clip as a list with the times; a click on a time jumps there. The article page shows the clips of the article above the text; the page `/videos` lists the playlist "Einführung" in the order of the scripts (overview, help, members, admitting a member, receipts, minutes) and all other clips, with a "Weiter" button, but loads a clip only when it is chosen. A failed load shows a sentence and the article stays usable.

## Consequences

- No new package (npm or NuGet), no new service, no migration. Videos cost nothing in git and nothing in the image unless an operator decides so.
- A page that changes silently makes its clip stale only if the clip names the file in `sources`; `render-clips.mjs --check` fails for stale clips and can be run before a release. This is a deliberate trade for not rendering everything on every change.
- Clips show the interface of the day they were rendered; the help text stays the authority.
- Rendering is manual and needs a local stack with invented data. It is not in the CI.

## Open

- Narration, other languages, clips for phone width, a check that finds personal data in the pictures automatically (today: invented seed data and the localhost rule).
- Where the maintainers publish a rendered set (release asset) is decided at the first release that has one.
