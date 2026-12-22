# syntax=docker/dockerfile:1
# Tesseract OCR (Apache-2.0) with German and English language data for receipt recognition, and poppler's pdftoppm and pdfinfo
# (GPL, separate programs that are only executed) to draw the picture copy when pages are cut out of a stored scan of the paper archive.
# The runtime image is chiseled (no shell, no apt), so the binary, its data and the shared libraries
# it needs are collected here and copied over. Libraries the runtime image already has are skipped.
# Must match the Ubuntu release of the runtime image (noble = 24.04): the libraries are copied over.
FROM ubuntu:24.04@sha256:168a88cc61bdd95c8f871e3903d4e0a525e340c2b28a70dadd6d1503ecc7c391 AS ocr
COPY --from=mcr.microsoft.com/dotnet/aspnet:10.0-noble-chiseled-extra@sha256:ec3eec864c197dc642d95cb0c5439cf4c8b8b2d12a1de3d93438580f3dace63e /usr/lib/ /runtime/usr/lib/
RUN apt-get update \
 && apt-get install -y --no-install-recommends tesseract-ocr tesseract-ocr-deu tesseract-ocr-eng poppler-utils fonts-dejavu-core \
 && mkdir -p /out/usr/bin /out/usr/share/tesseract-ocr /out/etc /out/usr/share/fonts \
 && cp /usr/bin/tesseract /usr/bin/pdftoppm /usr/bin/pdfinfo /usr/bin/prlimit /out/usr/bin/ \
 && cp -r /etc/fonts /out/etc/ && cp -r /usr/share/fonts/. /out/usr/share/fonts/ \
 && cp -r /usr/share/tesseract-ocr/. /out/usr/share/tesseract-ocr/ \
 && rm -f /out/usr/share/tesseract-ocr/*/tessdata/osd.traineddata \
 && ldd /usr/bin/tesseract /usr/bin/pdftoppm /usr/bin/pdfinfo /usr/bin/prlimit | awk '/=> \// { print $3 }' | sort -u | while read -r lib; do \
      dir="$(dirname "$(readlink -f "$lib")")"; name="$(basename "$lib")"; \
      if [ -e "/runtime$dir/$name" ]; then continue; fi; \
      mkdir -p "/out$dir" && cp -L "$lib" "/out$dir/$name"; \
    done \
 && rm -rf /var/lib/apt/lists/*

FROM mcr.microsoft.com/dotnet/sdk:10.0@sha256:aff8e56307cc2389d1b07d60a2d9512402361d445be6e24630e1edf89ae50bcd AS build
WORKDIR /src
COPY global.json Directory.Build.props Vereinsmeier.slnx ./
COPY src/ src/
RUN dotnet publish src/Vereinsmeier.Api/Vereinsmeier.Api.csproj -c Release -o /app

FROM mcr.microsoft.com/dotnet/aspnet:10.0-noble-chiseled-extra@sha256:d423e62cc92855b5bfcd0ddde7d03d11731d5e689ec82f7e93a1756302a400a8
WORKDIR /app
COPY --from=ocr /out/ /
# The rendered help clips (ADR 0018). Not /help-clips: an installation that mounts its own set there keeps working, and an operator
# can still point Help__VideosPath at any directory of their own. Git stores the files as 0644, so the non-root user below can read them.
COPY help-clips/ /opt/vereinsmeier/help-clips/
COPY --from=build /app .
# OCR writes its temporary image to TMPDIR; with a read-only root file system mount a writable /tmp (emptyDir).
ENV ASPNETCORE_URLS=http://+:8080 \
    DOTNET_CLI_TELEMETRY_OPTOUT=1 \
    TESSDATA_PREFIX=/usr/share/tesseract-ocr/5/tessdata \
    Receipts__Ocr__Enabled=true \
    Help__VideosPath=/opt/vereinsmeier/help-clips
EXPOSE 8080
USER 1654
ENTRYPOINT ["dotnet", "Vereinsmeier.Api.dll"]
