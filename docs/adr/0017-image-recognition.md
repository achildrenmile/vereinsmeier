# ADR 0017: Recognition of images and scans (optional)

Status: accepted (2026-12-13) as working assumptions; the points under "Questions for the club" are open. Requirements: UC-T-05 (with UC-P-02). Scope now: pictures of paper lists and forms in the member takeover. The paper archive (UC-T-06) can call the same service later.

## Context

Photographed paper lists contain personal data of many people. Reading them with an AI service means sending that data to a third country. The use case therefore asks for a function that is off by default, sends only what a person released, shows where it goes, and treats every result as a suggestion. This ADR says how that is built. The real service was never called while building it: all tests run against a fake HTTP server on the local machine, and there was no key.

## Decision

### One gate, called again before every request

`RecognitionGate` is the only place that decides. A request leaves the app only if all of this holds at that moment:

1. the Präsidium switched the function on (`RecognitionSetting`, off by default);
2. the deployment has a key (`Recognition:ApiKey`) and a valid destination (https, or loopback for tests; model name without date suffix);
3. an entry for the service exists under "Dienstleister" (UC-P-02), is complete, not ended, classified as processor, linked to the record of processing, without open "[bitte prüfen …]" marks, **and released by a Präsidium member** (`ExternalServiceGate`);
4. this image is released: by a named person, for the destination (host and model) that person saw, and the stored bytes still have the hash of the release;
5. the daily image limit and the monthly cost limit leave room for the worst case of this request.

The gate takes the lock of the limits first and reads everything afterwards, so a worker that waited for the lock sees a switch, a withdrawal or a deletion made meanwhile; the attempt is noted on the job in the same transaction, with its row version, and a conflict there means nothing is sent. The gate is checked when someone releases, when the worker takes a job, and again before **every** request, retries included. `ClearedImage`, the only thing `ClaudeRecognizer` accepts, can be created only by the gate. Switching off, withdrawing the approval and changing or deleting the entry under "Dienstleister" end all releases in the same transaction, also of a picture between two attempts (its next attempt is refused). Ending releases wins against a worker that takes a picture in the same moment: on a conflict the jobs are read again and the release is ended again, so it never fails. If condition 1 to 3 fail while images wait, the worker puts all of them back to "not released": withdrawing the approval stops the queue at once, and a new approval does not revive old releases.

### What is sent

Only the prepared image of one released job, a fixed system prompt, and one fixed instruction. No names, file names, ids, source names or other context; no tools, no metadata, no thinking. The SDK adds its own `X-Stainless-*` headers (SDK and runtime version, operating system) and the key header; nothing of the club.

The image is made once, at upload: decoded, turned upright, scaled to at most 1568 px on the long edge, flattened onto white and written again as JPEG. That removes EXIF, GPS, thumbnails and comments. The person sees exactly that image and exactly it is sent (its SHA-256 is in the audit log). Accepted are JPEG and PNG by content, and the first page of a PDF if it is a scan (the existing local PDF reader; the PDF text layer is never sent). Pictures above 25 million pixels (a phone photo) are refused before decoding, with a text that names the limit. Decoding happens in a helper process (the API starts itself a second time, like for PDF receipts) with a heap limit, a 30 second limit and no configuration, so a picture that unpacks to gigabytes cannot take the API down.

### Untrusted content

The image is data. The system prompt says so, the model has no tools, and the answer must match a strict schema (`output_config.format`, json_schema). Reading is stricter again: exactly the expected properties, strings only, at most 100 rows, values cut to 200 characters, control and direction characters removed, `<` and `>` dropped. Values are shown as plain text by the web app. Nothing in a result triggers anything. `stop_reason` is checked before the content: `refusal`, `max_tokens` and anything but `end_turn` are failures, not partial results.

### Suggestion, then confirmation

The result is stored on the job (redacted in the audit log). The staging area gets nothing until a person sends the values they confirm in a separate request; these may differ from the suggestion. The same request works without any suggestion: with the function off, after a failure or a refusal, a person types the values from the picture. Failure texts are our own German texts per code; the text of the provider is neither stored, shown nor logged.

A picture shows a part of a list, so confirming it only adds rows to the source. Only a row with exactly the same content counts as already there; an equal name alone may be father and son and becomes a new row, which the duplicate suggestions (UC-T-02) can pick up. No stored row is changed or marked as missing. Of a person who is already finished no content is left to compare, so the same person in a later picture is a new row for a person to decide. Files keep the comparison of ADR 0010.

### Cost and limits

Defaults: 50 images a day, 5 US dollars a month, 4096 output tokens at most. Before each request the worst case (image tokens from its size, 1500 tokens for prompt and schema, the full output) is reserved in `recognition_usage` under an advisory lock; afterwards the real tokens from the answer replace it. A request that could exceed the limit is not sent. The table has no personal data and outlives the takeover, so deleting the batch does not reset the limits. Prices are configuration (`Recognition:InputPricePerMillion`, `OutputPricePerMillion`; default for `claude-haiku-5-5`: 0.10 and 0.50 US dollars per million tokens, as in the SDK reference of 2026-11-03; check them).

### No double sending

A worker takes a job by changing its row; a row version lets exactly one of several workers win. The job is "sending" from then on and records the attempt before the request is made. After a crash the job counts as sent (`Interrupted`) and is not sent again. The only way back to the queue is a new release by a person. The same picture (same hash) under another source is refused once it was sent. Per release there are at most two requests (`Recognition:MaxAttempts`), only after a timeout, a 429 or a 5xx; the SDK's own retries are off, so each attempt passes the gate and the limits.

### Connection

The SDK client gets its own HTTP client that never follows a redirect (a 307 or 308 would carry the picture to another server); any 3xx answer is an error and is not retried. The SDK sends the key as `Authorization: Bearer`, which the API documents for a Developer API key (`x-api-key` is documented as a legacy fallback). The SDK reads `ANTHROPIC_CUSTOM_HEADERS` and would add those headers to every request. So the function does not run, and a release is refused with that reason, as long as the variable is set; the option is read once at start. An answer of another shape (HTML of a proxy, empty, wrong JSON) ends the job as failed; only the exception type is logged.

### Key

`Recognition__ApiKey` is a deployment secret (environment or secret store, never the repo). The API and the pages say only "eingerichtet / nicht eingerichtet". The key is passed explicitly to the SDK client together with the base URL, so no environment variable of the SDK (`ANTHROPIC_*`) can redirect the images or supply another key. Keys are never logged; errors of the SDK are reduced to their status code before logging.

### Audit and retention

Every job is audited like other personal data: who uploaded it, who released it (id, SHA-256, destination, time), model, tokens, status; the result and the image are not in the log. The result is deleted when a person confirms. The same picture is not released or sent while it waits or is on its way under another entry. Images (a table of their own, no files on disk) and results are deleted with the takeover batch: with their source, with "Alles löschen" and at the end of the retention period (ADR 0010). An erasure request for one person does not delete a picture that shows many people; it is deleted with the batch (see questions). The erasure preview lists the pictures and read suggestions as an open point for the Präsidium.

### Library

`Anthropic` 13.20.0 (the official C# SDK; Apache-2.0, compatible with this MIT project) and `SkiaSharp` 4.159.0 with `SkiaSharp.NativeAssets.Linux.NoDependencies` (MIT) for decoding and re-encoding. ImageSharp is not used (split licence, see ADR 0010).

### Model

Default `claude-haiku-5-5` (configuration `Recognition:Model`, no date suffix). Thinking is off and effort is low: the task is transcription. Haiku has no server-side fallback for refusals; a refusal leaves the item for manual entry.

## Privacy texts

The app ships a template for the record of processing (`ai-recognition`, with erasure periods) and a template for the processor entry (recipient, third country, purpose, retention, sources). Everything the club has to verify is marked "[bitte prüfen …]"; an entry with such a mark cannot be released. Sources used (checked 2026-12-13, to be checked again by the club): the Data Processing Addendum is part of the commercial terms and names the EU standard contractual clauses (modules 2 and 3), UK and Swiss addenda (https://www.anthropic.com/legal/data-processing-addendum), sub-processors at https://www.anthropic.com/subprocessors, default deletion of inputs and outputs within 30 days with exceptions and an option for zero data retention (https://privacy.claude.com/en/articles/7996866-how-long-do-you-store-my-organization-s-data). Participation in the EU-US Data Privacy Framework was not found in these pages and is not claimed.

The yearly review (UC-P-06) asks for an assessment of new processing such as AI recognition: a data protection impact assessment and the need for a data protection officer are for the club to assess, with reasons, before the function is switched on. The app only keeps the evidence (entry, release, audit).

## Questions for the club

1. Does the club want the function at all, and on which legal basis (the template says Art. 6(1)(f), to be checked)? Is a data protection impact assessment needed (many people, third country, paper lists of non-members)?
2. Contract with the provider: who concludes it, which account (organisation, country of billing), do the terms of the day match the sources above, is zero data retention wanted?
3. Are the people on the lists informed (privacy information of the takeover, UC-P-05) that their data may go to a provider in the USA?
4. Limits: are 50 images a day and 5 US dollars a month right? Should a usage alert be set at the provider as well (the monthly limit there is the hard stop)?
5. Erasure of one person who is on a picture: the picture stays until the batch is deleted. Acceptable?
6. Should the web server's egress rules allow the provider's address only for the worker? (hardening.md)

## Limits

- Untested against the real service: request and answer shape follow the SDK documentation and a fake server. A first real run needs a key, the entry and a test with an invented picture.
- A PDF page is not rendered; only a scanned PDF whose first page is one picture works.
- Handwriting quality, German special characters and the share of correct rows were not measured.
