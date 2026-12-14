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

(Amended 2026-12-14, see the end: the rendered set is now committed and shipped in the API image.) Not in git and not in the image by default. The renderer writes `<id>.mp4`, `<id>.vtt` and `<id>.json` into a directory. The API reads the directory named by `Help__VideosPath` (read-only is enough). Without the setting, or with a missing directory, the list is empty and the web app shows no menu entry "Videos", no player in an article and, on the page `/videos`, a sentence that no videos are set up. Options for the operator, all without a change of the code: render on a machine with a browser and ffmpeg and mount the directory (like the branding directory); or take a rendered set from a release (the maintainers can attach a `help-clips-<version>.tar` to a release; the CI does not render, because rendering needs the whole stack and a browser); or bake the directory into a derived image (`COPY help-clips /help-clips`, `Help__VideosPath=/help-clips`). A clip is listed only if all three files exist and the description is valid, so a half-written set never shows an empty player.

### The picture on a phone

The page is recorded at 1280 x 720 (what a desktop shows), but a phone shows the video about 316 px wide: labels and buttons would be a few pixels high. So the picture follows the step. The renderer captures only a part of the page (`Page.captureScreenshot` with a `clip`, scaled to 1280 x 720), 480 CSS pixels wide by default, so a field label is about as large as on a phone screen. In the few pictures before a click it moves smoothly (ease in and out) from the previous part to the one around the target; after a click, and for steps without a target, it moves back to the whole page, so the result of the click is seen. The pointer rests at the right end of its target so that it does not cover the words. A script may set `zoom` (320 to 1280, the width of the part in CSS pixels) for a page that needs more room. The video stays 1280 x 720, so the player and the files do not change. The renderer version is part of the hash, so all clips were rendered again.

A script may also have `prepare`: steps by other logins before the recording, not shown, for a state that a person would have caused (for example the request that the clip then confirms).

### Served by the app

`GET /api/help/videos` (list: id, title, article, playlist, order, duration, size, hash), `GET /api/help/videos/{id}/video` and `/captions`. All three need a signed-in account (like the help), any role; which clip is shown to whom follows the article it belongs to (the web app hides clips of articles a login cannot read; the clips are not secret, they show invented data). The id is checked against `^[a-z0-9][a-z0-9-]{0,59}$` before any path is built. Range requests are supported (`206`, `416`), content types are `video/mp4` and `text/vtt; charset=utf-8`, `nosniff` stays. Caching: `Cache-Control: private, no-cache` and an ETag made of the hash, so the browser keeps the file but asks every time, gets `304` while it is unchanged and the new clip at once after a new rendering; `private` keeps a proxy from storing it for others. Every other answer of the API still carries `no-store`.

A `video` element cannot send the access token. Instead of putting a token into the address (it would end up in logs and in the history), the web app fetches video and subtitles with the token, like every protected file (receipts, PDFs), and plays them from memory (object URLs, `media-src 'self' blob:` in the CSP of the web server; no other source, no third party). A clip is a few megabytes, so waiting for the file is short; the API still answers ranges for tools and resumed downloads. The CSP of the API (`default-src 'none'`) is unchanged.

### The player and the pages

Native controls (keyboard, full screen, speed, captions menu), subtitles switched on, no autoplay, `playsInline` for iPhone, `preload="metadata"`, 16:9 at the full width of the column (usable at 360 px). Below it the text of the clip as a list with the times; a click on a time jumps there. The article page shows the clips of the article above the text; the page `/videos` lists the playlist "Einführung" in the order of the scripts (overview, help, members, admitting a member, receipts, minutes) and all other clips, with a "Weiter" button, but loads a clip only when it is chosen. A failed load shows a sentence and the article stays usable.

## Consequences

- No new package (npm or NuGet), no new service, no migration. (Amended: the videos now cost about 19 MB in git and in the image, see below.)
- A page that changes silently makes its clip stale only if the clip names the file in `sources`; `render-clips.mjs --check` fails for stale clips and can be run before a release. This is a deliberate trade for not rendering everything on every change.
- Clips show the interface of the day they were rendered; the help text stays the authority.
- Rendering is manual and needs a local stack with invented data. It is not in the CI.

## Open

- Narration, other languages, a check that finds personal data in the pictures automatically (today: invented seed data and the localhost rule).
- Where the maintainers publish a rendered set is decided at the first release that has one. Proposal (nothing is published by this change):
  1. **A release archive built by a workflow.** A manual workflow (`workflow_dispatch`, not on every push) starts the dev stack with invented data on a runner, renders all clips, writes `SHA256SUMS` and attaches `help-clips-<version>.tar` (with the `.mp4`, `.vtt` and `.json` of every clip) to the release. It needs no secret and no club data. The tar is also uploaded as an artifact so that it can be looked at before the release is published.
  2. **On the installation** the operator unpacks the tar into a directory of its own, checks `sha256sum -c SHA256SUMS`, and mounts it read-only (`./help-clips:/help-clips:ro`, `Help__VideosPath=/help-clips`), like the branding directory. An update is: unpack a newer tar next to it, check, swap the directory. The API reads the files per request, so no restart is needed.
  3. **Why not an image with the videos.** A separate OCI data image (`FROM scratch`, `COPY help-clips /help-clips`) would also work and pulls with the same tooling as the app, but it adds a second image to build, sign and keep in step with the app version, for files that are 15 to 25 MB in total and change rarely. It is the better choice only for installations that cannot unpack a file but can pull an image; it can be built from the same tar later without changing anything else.
  4. **Safety.** The set is data only: no executable content, no script, and the API serves nothing but `^[a-z0-9-]+\.(mp4|vtt|json)$` of the listed clips with `nosniff`. A set never contains personal data because the clips are rendered from invented data on the localhost-only renderer; the checksums show that the files are those that were built.

## Amendment 2026-12-14: the rendered clips are committed and shipped in the image

Reverses "Not in git and not in the image". Reason: a normal installation should show the videos without a separate volume, an unpacked archive or a derived image; the help is for people who are not operators. The maintainer decided so.

- The 26 rendered clips (`.mp4`, `.vtt`, `.json`, plus `SHA256SUMS`) live in `help-clips/` at the repository root, in plain git (no LFS), `*.mp4` marked as binary in `.gitattributes`. They were looked at frame by frame before the first commit: only invented data (the dev club, `example.org`, the well-known sample IBAN).
- The `Dockerfile` copies the directory to `/opt/vereinsmeier/help-clips` and sets `Help__VideosPath` to it. The path is deliberately not `/help-clips`: an installation that already mounts its own set (or an empty volume) there is not changed by the image. An operator overrides the setting or mounts a directory over the image path as before; the files are world-readable, so the non-root user of the image can read them. The build invocation is unchanged (context: the repository root).
- `npm run check:help` (CI, job "frontend") checks the shipped set: every clip script has mp4, vtt and json, the checksums of `SHA256SUMS` match, the ids and articles match the scripts and the help articles, and nothing else is in the directory. A stale clip is not an error there (`render-clips.mjs --list` shows it).
- Trade-off: the repository grows by about 19 MB now, and every clip that is rendered again adds its new file to the history for good (git keeps the old one). So render again only clips that are stale (the renderer already does this by hash) and commit them together with the page change that made them stale, not on every change. A cleaner history or LFS would have to be decided separately.
- The options for an operator in "Where the files live" (own directory, release archive) stay possible; the remaining "Open" point about publishing a set is only needed for a set that differs from the one in the image.
